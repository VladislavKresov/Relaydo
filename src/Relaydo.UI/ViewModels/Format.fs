namespace Relaydo.ViewModels

open System
open System.IO
open Avalonia.Media.Imaging
open QRCoder

/// Formatting helpers shared by the view models.
module Format =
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
        if d < TimeSpan.FromMinutes 1.0 then "только что"
        elif d < TimeSpan.FromHours 1.0 then $"{int d.TotalMinutes} мин назад"
        elif d < TimeSpan.FromDays 1.0 then $"{int d.TotalHours} ч назад"
        else time.LocalDateTime.ToString("d MMM yyyy")

    let remaining (until: DateTimeOffset) =
        let d = until - DateTimeOffset.Now
        if d <= TimeSpan.Zero then "истёк" else $"{int d.TotalMinutes}:{d.Seconds:D2}"

    /// Formats 1536 bytes as 1.5 KB using the localized unit.
    let bytes (n: int64) =
        let units = [| "Б"; "КБ"; "МБ"; "ГБ"; "ТБ" |]
        let mutable value = float n
        let mutable i = 0
        while value >= 1024.0 && i < units.Length - 1 do
            value <- value / 1024.0
            i <- i + 1
        if i = 0 then $"{n} Б" else $"{value:F1} {units[i]}"

    /// QR code image of a text (black on white, quiet zone included).
    let qr (text: string) : Bitmap =
        use generator = new QRCodeGenerator()
        use data = generator.CreateQrCode(text, QRCodeGenerator.ECCLevel.M)
        use pngWriter = new PngByteQRCode(data)
        let png = pngWriter.GetGraphic(8)
        use stream = new MemoryStream(png)
        new Bitmap(stream)
