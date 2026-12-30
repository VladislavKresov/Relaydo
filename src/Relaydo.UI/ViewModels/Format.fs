namespace Relaydo.ViewModels

open Relaydo
open System
open System.IO
open Avalonia.Media.Imaging
open QRCoder

/// Formatting helpers shared by the view models.
module Format =
    let culture () =
        Globalization.CultureInfo.GetCultureInfo(if Locale.Language = "ru" then "ru-RU" else "en-US")

    let milliseconds (elapsed: TimeSpan) =
        elapsed.TotalMilliseconds.ToString("0.0", culture ()) + Locale.Text(" мс", " ms")

    let fileCount count =
        let ru =
            match count % 100, count % 10 with
            | n, _ when n >= 11 && n <= 14 -> "файлов"
            | _, 1 -> "файл"
            | _, (2 | 3 | 4) -> "файла"
            | _ -> "файлов"
        let en = if count = 1 then "file" else "files"
        $"{count} " + Locale.Text(ru, en)

    let transferTitle (info: Relaydo.Core.TransferInfo) =
        // A single directory gets a synthetic suffix from TransferService.
        let suffix = $" ({info.FileCount} файлов)"
        if info.FileCount > 1 && info.Title.EndsWith(suffix, StringComparison.Ordinal) then
            info.Title.Substring(0, info.Title.Length - suffix.Length) + $" ({fileCount info.FileCount})"
        else info.Title

    /// "SHA256:aa:bb:cc:dd:…" → "AA:BB:CC:DD": short enough to compare by eye on two screens.
    let shortId (deviceId: string) =
        let hex = deviceId.Replace("SHA256:", "")
        let parts = hex.Split(':')
        String.Join(":", parts |> Array.truncate 4).ToUpperInvariant()

    /// "123456" → "123 456".
    let code (code: string) =
        if code.Length = 6 then code.Substring(0, 3) + " " + code.Substring(3) else code

    let ago (time: DateTimeOffset) =
        let d = DateTimeOffset.Now - time
        if d < TimeSpan.FromMinutes 1.0 then (Locale.Text("только что", "just now"))
        elif d < TimeSpan.FromHours 1.0 then (Locale.Text($"{int d.TotalMinutes} мин назад", $"{int d.TotalMinutes} min ago"))
        elif d < TimeSpan.FromDays 1.0 then (Locale.Text($"{int d.TotalHours} ч назад", $"{int d.TotalHours} h ago"))
        else time.LocalDateTime.ToString("d MMM yyyy", culture ())

    let remaining (until: DateTimeOffset) =
        let d = until - DateTimeOffset.Now
        if d <= TimeSpan.Zero then (Locale.Text("истёк", "expired")) else $"{int d.TotalMinutes}:{d.Seconds:D2}"

    /// Formats 1536 bytes as 1.5 KB using the localized unit.
    let bytes (n: int64) =
        let units = if Locale.Language = "ru" then [| "Б"; "КБ"; "МБ"; "ГБ"; "ТБ" |] else [| "B"; "KB"; "MB"; "GB"; "TB" |]
        let mutable value = float n
        let mutable i = 0
        while value >= 1024.0 && i < units.Length - 1 do
            value <- value / 1024.0
            i <- i + 1
        let number = if i = 0 then string n else value.ToString("F1", culture ())
        $"{number} {units[i]}"

    /// QR code image of a text (black on white, quiet zone included).
    let qr (text: string) : Bitmap =
        use generator = new QRCodeGenerator()
        use data = generator.CreateQrCode(text, QRCodeGenerator.ECCLevel.M)
        use pngWriter = new PngByteQRCode(data)
        let png = pngWriter.GetGraphic(8)
        use stream = new MemoryStream(png)
        new Bitmap(stream)
