namespace Relaydo.Protocol

open System
open System.Text

module ClipboardText =
    [<Literal>]
    let Capability = "clipboard-text/1"

    [<Literal>]
    let PushMethod = "clipboard.push-text"

    [<Literal>]
    let MaxUtf8Bytes = 256 * 1024

    let private version = 1uy
    let private utf8 = UTF8Encoding(false, true)

    let encode (text: string) =
        if text.Length = 0 then invalidArg (nameof text) "В буфере обмена нет текста"
        if text.Contains '\u0000' then invalidArg (nameof text) "Текст содержит нулевой символ"
        let length = utf8.GetByteCount text
        if length > MaxUtf8Bytes then invalidArg (nameof text) "Текст в буфере обмена превышает 256 КиБ в UTF-8"
        let payload = Array.zeroCreate<byte> (length + 1)
        payload[0] <- version
        utf8.GetBytes(text.AsSpan(), payload.AsSpan(1)) |> ignore
        payload

    let decode (payload: ReadOnlyMemory<byte>) =
        if payload.Length < 2 || payload.Length > MaxUtf8Bytes + 1 then
            Error "Недопустимый размер текста буфера обмена"
        elif payload.Span[0] <> version then
            Error "Неизвестная версия формата буфера обмена"
        else
            try
                let text = utf8.GetString(payload.Span.Slice 1)
                if text.Contains '\u0000' then Error "Текст содержит нулевой символ"
                else Ok text
            with :? DecoderFallbackException ->
                Error "Текст буфера обмена содержит недопустимый UTF-8"
