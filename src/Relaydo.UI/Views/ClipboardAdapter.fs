namespace Relaydo.Views

open System
open System.Collections.Generic
open System.IO
open System.Threading.Tasks
open Avalonia.Controls
open Avalonia.Input
open Avalonia.Input.Platform
open Avalonia.Media.Imaging
open Avalonia.Platform.Storage
open Avalonia.Threading
open Relaydo.Core
open Relaydo.Protocol

type internal ClipboardAdapter(top: TopLevel, cache: string) =
    let html = DataFormat.CreateBytesPlatformFormat("HTML Format")
    let richText = DataFormat.CreateBytesPlatformFormat("Rich Text Format")

    let clipboard () =
        top.Clipboard |> Option.ofObj
        |> Option.defaultWith (fun () -> invalidOp "Системный буфер обмена недоступен")

    let loadPng (bytes: byte[]) =
        let png = ReadOnlySpan bytes
        let header = [| 137uy; 80uy; 78uy; 71uy; 13uy; 10uy; 26uy; 10uy |]
        if png.Length < 24 || not (png.Slice(0, 8).SequenceEqual(ReadOnlySpan header)) then
            raise (InvalidDataException "Некорректное изображение в буфере")
        let width = Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(png.Slice(16, 4))
        let height = Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(png.Slice(20, 4))
        if width = 0u || height = 0u || uint64 width * uint64 height > 16000000UL then
            raise (InvalidDataException "Недопустимый размер изображения в буфере")
        use stream = new MemoryStream(bytes, writable = false)
        new Bitmap(stream)

    let readFiles (maximum: int) (paths: string list) =
        let parts = ResizeArray<ClipboardPart>()
        let mutable available = maximum
        let reserved = HashSet<string>(StringComparer.OrdinalIgnoreCase)
        let rec read (path: string) relative =
            if parts.Count = ClipboardSnapshot.MaxParts then invalidOp "Слишком много объектов в буфере обмена"
            let attributes = File.GetAttributes path
            if attributes.HasFlag(FileAttributes.ReparsePoint) then
                invalidOp "Буфер содержит ссылку на файл или папку. Скопируйте сам объект."
            if attributes.HasFlag(FileAttributes.Directory) then
                parts.Add { Kind = ClipboardKind.Folder; Path = relative; Bytes = [||] }
                for entry in Directory.EnumerateFileSystemEntries path do
                    read entry (relative + "/" + (Path.GetFileName entry |> nonNull))
            else
                use file = File.OpenRead path
                if file.Length > int64 available then invalidOp "Снимок буфера обмена превышает 32 МиБ"
                let bytes = Array.zeroCreate<byte> (int file.Length)
                file.ReadExactly bytes
                available <- available - bytes.Length
                parts.Add { Kind = ClipboardKind.File; Path = relative; Bytes = bytes }
        for path in paths do
            let name = Path.GetFileName(Path.TrimEndingDirectorySeparator path)
            if String.IsNullOrEmpty name then invalidOp "Корень диска нельзя скопировать через буфер"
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
                    | _ -> raise (InvalidDataException "Недопустимый путь в буфере обмена")
                | _ -> None)
        let roots = targets |> List.map (fun (_, first, _) -> first) |> List.distinct
        if roots.IsEmpty then []
        else
            for root in roots do
                if not (paths.ContainsKey root) then raise (InvalidDataException "В снимке отсутствует верхняя папка")
            Directory.CreateDirectory cache |> ignore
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
            let! data = (clipboard ()).TryGetDataAsync()
            match data with
            | null -> return [], []
            | value ->
                use data = value
                if data.Formats |> Seq.exists (fun f -> f.Identifier = "ExcludeClipboardContentFromMonitorProcessing") then
                    invalidOp "Приложение-источник запретило обмен этим содержимым"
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
                let! image = data.TryGetBitmapAsync()
                match image with
                | NonNull image ->
                    if int64 image.PixelSize.Width * int64 image.PixelSize.Height > 16000000L then
                        invalidOp "Изображение в буфере обмена превышает 16 мегапикселей"
                    use png = new MemoryStream()
                    image.Save(png, PngBitmapEncoderOptions.Default)
                    add ClipboardKind.Png (png.ToArray())
                | _ -> ()
                let! files = data.TryGetFilesAsync()
                let paths =
                    match files with
                    | null -> []
                    | items ->
                        items |> Seq.map (fun item ->
                            item.TryGetLocalPath() |> Option.ofObj
                            |> Option.defaultWith (fun () -> invalidOp "Файл буфера обмена пока недоступен на диске")) |> List.ofSeq
                if parts.Count = 0 && paths.IsEmpty && data.Formats.Count > 0 then
                    invalidOp "Формат содержимого буфера обмена не поддерживается"
                return List.ofSeq parts, paths
        }

    interface IClipboardAdapter with
        member _.ReadAsync() =
            task {
                let! parts, paths =
                    Dispatcher.UIThread.InvokeAsync<ClipboardPart list * string list>(Func<Task<ClipboardPart list * string list>>(readFormats))
                let budget = ClipboardSnapshot.MaxBytes - (parts |> List.sumBy (fun part -> part.Bytes.Length))
                if budget < 0 then invalidOp "Снимок буфера обмена превышает 32 МиБ"
                let! files = Task.Run(fun () -> readFiles budget paths)
                return parts @ files
            }

        member _.WriteAsync(parts) =
            task {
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
                            | ClipboardKind.Png -> content.SetBitmap(loadPng part.Bytes)
                            | _ -> ()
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
                            | null -> raise (IOException "Не удалось подготовить локальный файл для буфера")
                            | item -> data.Add(DataTransferItem.CreateFile item)
                        do! (clipboard ()).SetDataAsync(data)
                    }))
            }
