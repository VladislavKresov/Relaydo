namespace Relaydo.ViewModels

open System
open System.Buffers.Binary
open System.IO
open Avalonia.Media.Imaging

module internal ClipboardImages =
    let private checkSize width height =
        if width <= 0L || height <= 0L || width > 16000000L / height then
            raise (InvalidDataException "Изображение в буфере обмена превышает допустимый размер")

    let loadPng (bytes: byte[]) =
        let png = ReadOnlySpan bytes
        let header = [| 137uy; 80uy; 78uy; 71uy; 13uy; 10uy; 26uy; 10uy |]
        if png.Length < 24 || not (png.Slice(0, 8).SequenceEqual(ReadOnlySpan header)) then
            raise (InvalidDataException "Некорректное изображение в буфере")
        checkSize (int64 (BinaryPrimitives.ReadUInt32BigEndian(png.Slice(16, 4))))
                  (int64 (BinaryPrimitives.ReadUInt32BigEndian(png.Slice(20, 4))))
        use stream = new MemoryStream(bytes, writable = false)
        new Bitmap(stream)

    /// Windows DIB clipboard formats omit the fourteen-byte BMP file header.
    let loadDib (bytes: byte[]) =
        let read32 offset = BinaryPrimitives.ReadInt32LittleEndian(ReadOnlySpan(bytes, offset, 4))
        let read16 offset = int (BinaryPrimitives.ReadUInt16LittleEndian(ReadOnlySpan(bytes, offset, 2)))
        if bytes.Length < 40 then raise (InvalidDataException "Повреждённое изображение Windows")
        let header = read32 0
        let width, height = int64 (read32 4), abs (int64 (read32 8))
        checkSize width height
        let bits, compression, palette = read16 14, read32 16, read32 32
        if header < 40 || header > bytes.Length || read16 12 <> 1
           || not (List.contains bits [ 1; 4; 8; 16; 24; 32 ])
           || (compression <> 0 && (compression <> 3 || (bits <> 16 && bits <> 32))) || palette < 0 then
            raise (InvalidDataException "Формат изображения Windows не поддерживается")
        let masks = if header = 40 && compression = 3 then 12L else 0L
        let colors = if palette = 0 && bits <= 8 then 1 <<< bits else palette
        let offset = int64 header + masks + 4L * int64 colors
        let stride = ((width * int64 bits + 31L) / 32L) * 4L
        if offset + stride * height > int64 bytes.Length then
            raise (InvalidDataException "Повреждённое изображение Windows")
        use stream = new MemoryStream(bytes.Length + 14)
        use writer = new BinaryWriter(stream)
        writer.Write(0x4D42us)
        writer.Write(bytes.Length + 14)
        writer.Write(0)
        writer.Write(int offset + 14)
        writer.Write(bytes)
        stream.Position <- 0L
        new Bitmap(stream)
