using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Android.Content;
using Android.Graphics;
using Android.Provider;
using Avalonia.Threading;
using Microsoft.FSharp.Collections;
using Microsoft.FSharp.Core;
using Relaydo.Core;
using Relaydo.Protocol;
using FileProvider = AndroidX.Core.Content.FileProvider;
using Path = System.IO.Path;

namespace Relaydo.Android;

internal sealed class AndroidClipboard : IClipboardAdapter
{
    private const string Authority = "com.relaydo.app.clipboard";
    private readonly Context context;
    private readonly ContentResolver resolver;
    private readonly string cache;
    private readonly ClipboardFileCache copies;
    private string? pinnedBatch;
    private readonly SemaphoreSlim operations = new(1);

    internal AndroidClipboard(Context context)
    {
        this.context = context;
        resolver = context.ContentResolver!;
        cache = Path.Combine(context.CacheDir!.AbsolutePath, "clipboard-files");
        copies = new ClipboardFileCache(cache);
        PruneExpired();
    }

    private ClipboardManager Manager => MainActivity.IsFocused
        ? (ClipboardManager)context.GetSystemService(Context.ClipboardService)!
        : throw new InvalidOperationException("Откройте Relaydo на телефоне и повторите запрос.");

    private static void CheckSensitive(ClipData clip)
    {
        if (clip.Description?.Extras?.GetBoolean("android.content.extra.IS_SENSITIVE", false) == true)
            throw new InvalidOperationException("Приложение пометило содержимое буфера как конфиденциальное.");
    }

    public async Task<FSharpList<ClipboardPart>> ReadAsync()
    {
        await operations.WaitAsync();
        try
        {
            var clip = await Dispatcher.UIThread.InvokeAsync(() => Manager.PrimaryClip);
            if (clip == null) return FSharpList<ClipboardPart>.Empty;
            CheckSensitive(clip);
            return await Task.Run(() => ReadItems(clip));
        }
        finally { operations.Release(); }
    }

    private FSharpList<ClipboardPart> ReadItems(ClipData clip)
    {
        if (clip.ItemCount > ClipboardSnapshot.MaxParts)
            throw new InvalidOperationException("Слишком много объектов в буфере обмена.");
        var parts = new List<ClipboardPart>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var text = new List<string>();
        var remaining = ClipboardSnapshot.MaxBytes;
        for (int i = 0; i < clip.ItemCount; i++)
        {
            var item = clip.GetItemAt(i)!;
            if (item.Text is { Length: > 0 } value) text.Add(value);
            if (item.Uri is not { } uri) continue;
            if (uri.Scheme != "content" || (uri.Authority != Authority &&
                context.CheckUriPermission(uri, global::Android.OS.Process.MyPid(), global::Android.OS.Process.MyUid(),
                    ActivityFlags.GrantReadUriPermission) != global::Android.Content.PM.Permission.Granted))
                throw new InvalidOperationException("Android не предоставил доступ к файлу в буфере.");

            using var input = resolver.OpenInputStream(uri) ?? throw new IOException("Не удалось открыть документ.");
            using var stream = new MemoryStream();
            var buffer = new byte[65536];
            int read;
            while ((read = input.Read(buffer)) > 0)
            {
                if (stream.Length + read > remaining) throw new IOException("Буфер обмена превышает 32 МиБ.");
                stream.Write(buffer, 0, read);
            }
            byte[] data = stream.ToArray();
            if (clip.ItemCount == 1 && resolver.GetType(uri)?.StartsWith("image/", StringComparison.Ordinal) == true)
            {
                using var bounds = new BitmapFactory.Options { InJustDecodeBounds = true };
                BitmapFactory.DecodeByteArray(data, 0, data.Length, bounds);
                if (bounds.OutWidth <= 0 || bounds.OutHeight <= 0 || (long)bounds.OutWidth * bounds.OutHeight > 16000000)
                    throw new IOException("Недопустимый размер изображения.");
                if (bounds.OutMimeType != "image/png")
                {
                    using var image = BitmapFactory.DecodeByteArray(data, 0, data.Length) ?? throw new IOException("Не удалось открыть изображение.");
                    using var png = new MemoryStream();
                    if (!image.Compress(Bitmap.CompressFormat.Png!, 100, png)) throw new IOException("Ошибка преобразования в PNG.");
                    data = png.ToArray();
                }
                parts.Add(new ClipboardPart(ClipboardKind.Png, "", data));
            }
            else
            {
                using var cursor = resolver.Query(uri, new[] { IOpenableColumns.DisplayName! }, null, null, null);
                string name = SafePath.sanitizeName(cursor?.MoveToFirst() == true ? cursor.GetString(0) ?? "file" : "file");
                if (!names.Add(name)) throw new IOException("В буфере несколько файлов с одним именем.");
                parts.Add(new ClipboardPart(ClipboardKind.File, name, data));
            }
            remaining -= data.Length;
        }
        if (text.Count != 0)
            parts.Add(new ClipboardPart(ClipboardKind.Text, "", ClipboardSnapshot.Utf8.GetBytes(string.Join("\n", text))));
        if (parts.Count == 0) throw new InvalidOperationException("Формат буфера не поддерживается.");
        return ListModule.OfSeq(parts);
    }

    private ClipData Prepare(FSharpList<ClipboardPart> parts, string batch)
    {
        ClipData? clip = null;
        void AddFile(string name, Action<Stream> write)
        {
            Directory.CreateDirectory(batch);
            var path = Path.Combine(batch, SafePath.sanitizeName(name));
            using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None)) write(output);
            var uri = FileProvider.GetUriForFile(context, Authority, new Java.IO.File(path));
            if (clip == null) clip = ClipData.NewUri(resolver, "Relaydo", uri);
            else clip.AddItem(resolver, new ClipData.Item(uri));
        }

        var files = parts.Where(p => p.Kind is ClipboardKind.File or ClipboardKind.Folder).ToList();
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in files)
        {
            if (!SafePath.validateRelative(part.Path).IsOk || !paths.Add(part.Path))
                throw new InvalidDataException("Недопустимый путь в буфере.");
        }
        if (files.Any(p => p.Kind == ClipboardKind.Folder || p.Path.Contains('/')))
        {
            AddFile("Relaydo.zip", output =>
            {
                using var zip = new ZipArchive(output, ZipArchiveMode.Create, true);
                foreach (var part in files)
                {
                    var entry = zip.CreateEntry(part.Path + (part.Kind == ClipboardKind.Folder ? "/" : ""));
                    using var sink = entry.Open();
                    sink.Write(part.Bytes);
                }
            });
        }
        else
        {
            foreach (var file in files) AddFile(file.Path, output => output.Write(file.Bytes));
        }
        if (parts.FirstOrDefault(p => p.Kind == ClipboardKind.Png) is { } png)
            AddFile("Relaydo.png", output => output.Write(png.Bytes));
        if (parts.FirstOrDefault(p => p.Kind == ClipboardKind.Text) is { } text)
        {
            if (text.Bytes.Length > 256 * 1024) throw new IOException("Текст слишком велик для системного буфера Android.");
            var value = ClipboardSnapshot.Utf8.GetString(text.Bytes);
            if (clip == null) clip = ClipData.NewPlainText("Relaydo", value);
            else clip.AddItem(new ClipData.Item(value));
        }
        return clip ?? throw new InvalidOperationException("Android не поддерживает этот формат буфера.");
    }

    public async Task WriteAsync(FSharpList<ClipboardPart> parts)
    {
        await operations.WaitAsync();
        string batch = Path.Combine(cache, Guid.NewGuid().ToString("N"));
        try
        {
            var data = await Task.Run(() => Prepare(parts, batch));
            await Dispatcher.UIThread.InvokeAsync(() => { Manager.PrimaryClip = data; });
            pinnedBatch = Directory.Exists(batch) ? batch : null;
            if (Directory.Exists(cache))
            {
                PruneReplaced();
                _ = PruneAfterPasteAsync();
            }
        }
        catch
        {
            try { if (Directory.Exists(batch)) Directory.Delete(batch, true); } catch (IOException) { }
            throw;
        }
        finally { operations.Release(); }
    }

    // Do not poll the system clipboard. Android may revoke a clip while the app is in the background.
    private void PruneReplaced()
    {
        var paths = pinnedBatch == null ? FSharpList<string>.Empty : ListModule.OfSeq(new[] { pinnedBatch });
        try { copies.Prune(FSharpOption<FSharpList<string>>.Some(paths), Environment.TickCount64); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private async Task PruneAfterPasteAsync()
    {
        await Task.Delay(TimeSpan.FromMinutes(5) + TimeSpan.FromSeconds(1)).ConfigureAwait(false);
        await operations.WaitAsync().ConfigureAwait(false);
        try { PruneReplaced(); }
        finally { operations.Release(); }
    }

    private void PruneExpired()
    {
        try
        {
            if (!Directory.Exists(cache)) return;
            foreach (var batch in new DirectoryInfo(cache).EnumerateDirectories())
                if (Guid.TryParseExact(batch.Name, "N", out _) && batch.LastWriteTimeUtc < DateTime.UtcNow.AddDays(-1))
                    batch.Delete(true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
