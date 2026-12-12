namespace Relaydo.Protocol

open System
open System.IO
open System.Text

type ClipboardKind =
    | Text = 1uy
    | Html = 2uy
    | RichText = 3uy
    | Png = 4uy
    | File = 5uy
    | Folder = 6uy

type ClipboardPart =
    { Kind: ClipboardKind
      Path: string
      Bytes: byte[] }

module ClipboardSnapshot =
    [<Literal>]
    let Capability = "clipboard-snapshot/1"

    [<Literal>]
    let OpenMethod = "clipboard.read"

    [<Literal>]
    let ChunkMethod = "clipboard.read-chunk"

    [<Literal>]
    let MaxBytes = 32 * 1024 * 1024

    [<Literal>]
    let ChunkBytes = 128 * 1024

    [<Literal>]
    let MaxParts = 512

    let Utf8 = UTF8Encoding(false, true)

    let encode (parts: ClipboardPart list) =
        if parts.Length > MaxParts then invalidArg (nameof parts) "Слишком много объектов в буфере обмена"
        use stream = new MemoryStream()
        use writer = new BinaryWriter(stream, Utf8)
        writer.Write(1uy)
        writer.Write(parts.Length)
        for part in parts do
            let path = Utf8.GetBytes part.Path
            if path.Length > 4096 || stream.Length + 9L + int64 path.Length + int64 part.Bytes.Length > int64 MaxBytes then
                invalidArg (nameof parts) "Снимок буфера обмена превышает 32 МиБ"
            writer.Write(byte part.Kind)
            writer.Write(path.Length)
            writer.Write(path)
            writer.Write(part.Bytes.Length)
            writer.Write(part.Bytes)
        stream.ToArray()

    let decode (data: byte[]) =
        if data.Length > MaxBytes then raise (InvalidDataException "Снимок буфера обмена превышает 32 МиБ")
        use stream = new MemoryStream(data, writable = false)
        use reader = new BinaryReader(stream, Utf8)
        let readBytes limit =
            let length = reader.ReadInt32()
            if length < 0 || length > limit || int64 length > stream.Length - stream.Position then
                raise (InvalidDataException "Повреждённый снимок буфера обмена")
            reader.ReadBytes length
        if reader.ReadByte() <> 1uy then raise (InvalidDataException "Неизвестная версия снимка буфера обмена")
        let count = reader.ReadInt32()
        if count < 0 || count > MaxParts then raise (InvalidDataException "Недопустимое количество объектов в буфере")
        let parts =
            List.init count (fun _ ->
                let kind = reader.ReadByte()
                if kind < 1uy || kind > 6uy then raise (InvalidDataException "Неизвестный формат буфера обмена")
                let path = Utf8.GetString(readBytes 4096)
                let bytes = readBytes MaxBytes
                let kind = LanguagePrimitives.EnumOfValue<byte, ClipboardKind> kind
                if (kind = ClipboardKind.File || kind = ClipboardKind.Folder) <> (path <> "")
                   || (kind = ClipboardKind.Folder && bytes.Length <> 0) then
                    raise (InvalidDataException "Повреждённый объект буфера обмена")
                { Kind = kind; Path = path; Bytes = bytes })
        if stream.Position <> stream.Length then raise (InvalidDataException "Лишние данные в снимке буфера обмена")
        parts
