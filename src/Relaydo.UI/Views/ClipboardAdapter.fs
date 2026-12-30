namespace Relaydo.Views

open Relaydo
open System
open System.Collections.Generic
open System.IO
open System.Threading
open System.Threading.Tasks
open Avalonia.Controls
open Avalonia.Input
open Avalonia.Input.Platform
open Avalonia.Media.Imaging
open Avalonia.Platform.Storage
open Avalonia.Threading
open Relaydo.Core
open Relaydo.Protocol
open Relaydo.ViewModels

type internal ClipboardAdapter
    (top: TopLevel, cache: string, readClipboard: unit -> Task<IAsyncDataTransfer | null>, writeClipboard: IAsyncDataTransfer -> Task) =
    let html = DataFormat.CreateBytesPlatformFormat("HTML Format")
    let richText = DataFormat.CreateBytesPlatformFormat("Rich Text Format")
    let filesCache = ClipboardFileCache cache
    let operations = new SemaphoreSlim(1)

    let readImage (data: IAsyncDataTransfer) : Task<Bitmap option> =
        task {
            if not (OperatingSystem.IsWindows()) then
                let! image = data.TryGetBitmapAsync()
                return Option.ofObj image
            else
                let formats =
                    [ "PNG", ClipboardImages.loadPng
                      "image/png", ClipboardImages.loadPng
                      "CF_DIBV5", ClipboardImages.loadDib
                      "CF_DIB", ClipboardImages.loadDib ]
                let mutable bitmap = None
                let mutable lastError = None
                for name, decode in formats do
                    if bitmap.IsNone then
                        let format = DataFormat.CreateBytesPlatformFormat name
                        try
                            let! input = data.TryGetValueAsync(format)
                            bitmap <- input |> Option.ofObj |> Option.map decode
                        with
                        | :? ArgumentException | :? IOException | :? InvalidOperationException as ex -> lastError <- Some ex
                match bitmap with
                | Some image -> return Some image
                | None ->
                    let! image = data.TryGetBitmapAsync()
                    match Option.ofObj image with
                    | Some image -> return Some image
                    | None ->
                        match lastError with
                        | Some error -> return raise error
                        | None -> return None
        }

    let readFiles (maximum: int) (paths: string list) =
        let parts = ResizeArray<ClipboardPart>()
        let mutable available = maximum
        let reserved = HashSet<string>(StringComparer.OrdinalIgnoreCase)
        let rec read (path: string) relative =
            if parts.Count = ClipboardSnapshot.MaxParts then invalidOp (Locale.Text("Слишком много объектов в буфере обмена", "Too many items on the clipboard."))
            let attributes = File.GetAttributes path
            if attributes.HasFlag(FileAttributes.ReparsePoint) then
                invalidOp (Locale.Text("Буфер содержит ссылку на файл или папку. Скопируйте сам объект.", "The clipboard contains a link to a file or folder. Copy the file or folder itself."))
            if attributes.HasFlag(FileAttributes.Directory) then
                parts.Add { Kind = ClipboardKind.Folder; Path = relative; Bytes = [||] }
                for entry in Directory.EnumerateFileSystemEntries path do
                    read entry (relative + "/" + (Path.GetFileName entry |> nonNull))
            else
                use file = File.OpenRead path
                if file.Length > int64 available then invalidOp (Locale.Text("Снимок буфера обмена превышает 32 МиБ", "The clipboard snapshot exceeds 32 MiB."))
                let bytes = Array.zeroCreate<byte> (int file.Length)
                file.ReadExactly bytes
                available <- available - bytes.Length
                parts.Add { Kind = ClipboardKind.File; Path = relative; Bytes = bytes }
        for path in paths do
            let name = Path.GetFileName(Path.TrimEndingDirectorySeparator path)
            if String.IsNullOrEmpty name then invalidOp (Locale.Text("Корень диска нельзя скопировать через буфер", "A drive root cannot be copied to the clipboard."))
            let unique = SafePath.uniqueName cache (SafePath.sanitizeName (nonNull name)) reserved.Contains
            reserved.Add unique |> ignore
            read path unique
        List.ofSeq parts

    let materialize parts =
        let paths = Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase)
        let targets =
            parts |> List.choose (fun part ->
                match part.Kind with
                | ClipboardKind.File | ClipboardKind.Folder ->
                    match SafePath.validateRelative part.Path with
                    | Ok (first :: rest) when paths.TryAdd(part.Path, part.Kind = ClipboardKind.Folder) -> Some(part, first, rest)
                    | _ -> raise (InvalidDataException (Locale.Text("Недопустимый путь в буфере обмена", "Invalid clipboard path.")))
                | _ -> None)
        let roots = targets |> List.map (fun (_, first, _) -> first) |> List.distinct
        if roots.IsEmpty then []
        else
            for root in roots do
                if not (paths.ContainsKey root) then raise (InvalidDataException (Locale.Text("В снимке отсутствует верхняя папка", "The clipboard snapshot is missing its top-level folder.")))
            Directory.CreateDirectory cache |> ignore
            if not (OperatingSystem.IsWindows()) then
                for previous in Directory.EnumerateDirectories cache do
                    let info = DirectoryInfo previous
                    if not (info.Attributes.HasFlag(FileAttributes.ReparsePoint)) && info.CreationTimeUtc < DateTime.UtcNow.AddDays(-7.) then
                        try info.Delete(true) with :? IOException | :? UnauthorizedAccessException -> ()
            let dir = Path.Combine(cache, Guid.NewGuid().ToString("N"))
            Directory.CreateDirectory dir |> ignore
            try
                for part, first, rest in targets do
                    let path = List.fold (fun path name -> Path.Combine(path, name)) dir (first :: rest)
                    if part.Kind = ClipboardKind.Folder then Directory.CreateDirectory path |> ignore
                    else
                        Directory.CreateDirectory(Path.GetDirectoryName path |> nonNull) |> ignore
                        use file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None)
                        file.Write part.Bytes
                roots |> List.map (fun root -> Path.Combine(dir, root), paths[root])
            with _ ->
                try Directory.Delete(dir, true) with :? IOException | :? UnauthorizedAccessException -> ()
                reraise ()

    let readFormats () =
        task {
            let! data = readClipboard ()
            match data with
            | null -> return [], []
            | value ->
                use data = value
                if data.Formats |> Seq.exists (fun f -> f.Identifier = "ExcludeClipboardContentFromMonitorProcessing") then
                    invalidOp (Locale.Text("Приложение-источник запретило обмен этим содержимым", "The source app does not allow sharing this content."))
                let parts = ResizeArray<ClipboardPart>()
                let add kind bytes = parts.Add { Kind = kind; Path = ""; Bytes = bytes }
                let! text = data.TryGetTextAsync()
                match text with
                | NonNull text -> add ClipboardKind.Text (ClipboardSnapshot.Utf8.GetBytes text)
                | _ -> ()
                let! markup = data.TryGetValueAsync(html)
                match markup with
                | NonNull bytes -> add ClipboardKind.Html bytes
                | _ -> ()
                let! rtf = data.TryGetValueAsync(richText)
                match rtf with
                | NonNull bytes -> add ClipboardKind.RichText bytes
                | _ -> ()
                let! image = readImage data
                match image with
                | Some image ->
                    if int64 image.PixelSize.Width * int64 image.PixelSize.Height > 16000000L then
                        invalidOp (Locale.Text("Изображение в буфере обмена превышает 16 мегапикселей", "The clipboard image exceeds 16 megapixels."))
                    use png = new MemoryStream()
                    image.Save(png, PngBitmapEncoderOptions.Default)
                    add ClipboardKind.Png (png.ToArray())
                | None -> ()
                let! files = data.TryGetFilesAsync()
                let paths =
                    match files with
                    | null -> []
                    | items ->
                        items |> Seq.map (fun item ->
                            item.TryGetLocalPath() |> Option.ofObj
                            |> Option.defaultWith (fun () -> invalidOp (Locale.Text("Файл буфера обмена пока недоступен на диске", "The clipboard file is not available on disk yet.")))) |> List.ofSeq
                if parts.Count = 0 && paths.IsEmpty && data.Formats.Count > 0 then
                    invalidOp (Locale.Text("Формат содержимого буфера обмена не поддерживается", "Unsupported clipboard format."))
                return List.ofSeq parts, paths
        }

    let observeFilePaths () =
        task {
            try
                let! data = readClipboard ()
                match data with
                | null -> return Some []
                | value ->
                    use data = value
                    if not (data.Formats |> Seq.contains DataFormat.File) then return Some []
                    else
                        let! files = data.TryGetFilesAsync()
                        match files with
                        | null -> return None
                        | items ->
                            let paths =
                                items
                                |> Array.choose (fun item ->
                                    item.TryGetLocalPath()
                                    |> Option.ofObj
                                    |> Option.filter Path.IsPathFullyQualified)
                            return if paths.Length = items.Length && paths.Length > 0 then Some (List.ofArray paths) else None
            with _ -> return None
        }

    member _.PruneAsync() =
        task {
            if operations.Wait(0) then
                try
                    if Directory.Exists cache then
                        let! paths = observeFilePaths ()
                        try
                            do! Task.Run(fun () -> filesCache.Prune(paths, Environment.TickCount64))
                        with :? ArgumentException | :? IOException | :? UnauthorizedAccessException -> ()
                finally
                    operations.Release() |> ignore
        }

    interface IClipboardAdapter with
        member _.ReadAsync() =
            task {
                do! operations.WaitAsync()
                try
                    let! parts, paths =
                        Dispatcher.UIThread.InvokeAsync<ClipboardPart list * string list>(Func<Task<ClipboardPart list * string list>>(readFormats))
                    let budget = ClipboardSnapshot.MaxBytes - (parts |> List.sumBy (fun part -> part.Bytes.Length))
                    if budget < 0 then invalidOp (Locale.Text("Снимок буфера обмена превышает 32 МиБ", "The clipboard snapshot exceeds 32 MiB."))
                    let! files = Task.Run(fun () -> readFiles budget paths)
                    return parts @ files
                finally
                    operations.Release() |> ignore
            }

        member _.WriteAsync(parts) =
            task {
                do! operations.WaitAsync()
                try
                    let! files = Task.Run(fun () -> materialize parts)
                    do! Dispatcher.UIThread.InvokeAsync(Func<Task>(fun () ->
                        task {
                            let data = new DataTransfer()
                            let content = DataTransferItem()
                            for part in parts do
                                match part.Kind with
                                | ClipboardKind.Text -> content.SetText(ClipboardSnapshot.Utf8.GetString part.Bytes)
                                | ClipboardKind.Html -> content.Set(html, part.Bytes)
                                | ClipboardKind.RichText -> content.Set(richText, part.Bytes)
                                | ClipboardKind.Png -> content.SetBitmap(ClipboardImages.loadPng part.Bytes)
                                | _ -> ()
                            if OperatingSystem.IsWindows() && not files.IsEmpty then
                                let copyEffect = DataFormat.CreateBytesPlatformFormat("Preferred DropEffect")
                                content.Set(copyEffect, [| 1uy; 0uy; 0uy; 0uy |])
                            if content.Formats.Count > 0 then data.Add content
                            for path, isFolder in files do
                                let! item =
                                    task {
                                        if isFolder then
                                            let! folder = top.StorageProvider.TryGetFolderFromPathAsync(path)
                                            return folder :> IStorageItem | null
                                        else
                                            let! file = top.StorageProvider.TryGetFileFromPathAsync(path)
                                            return file :> IStorageItem | null
                                    }
                                match item with
                                | null -> raise (IOException (Locale.Text("Не удалось подготовить локальный файл для буфера", "Could not prepare the local file for the clipboard.")))
                                | item -> data.Add(DataTransferItem.CreateFile item)
                            do! writeClipboard data
                        }))
                finally
                    operations.Release() |> ignore
            }
