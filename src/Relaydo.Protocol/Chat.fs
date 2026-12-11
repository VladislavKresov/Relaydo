namespace Relaydo.Protocol

open System
open NetSync.Serialization

/// One chat message as sent by RPC "chat.send". The id makes redelivery after a reconnect idempotent.
type ChatPayload =
    { Id: Guid
      SentAt: DateTimeOffset
      Text: string }

module ChatPayload =
    [<Literal>]
    let private Version = 1uy

    [<Literal>]
    let MaxTextLength = 16000

    [<Literal>]
    let SendMethod = "chat.send"

    let encode (m: ChatPayload) : byte[] =
        if m.Text.Length > MaxTextLength then invalidArg (nameof m) $"Message longer than {MaxTextLength} characters"
        let w = NetWriter(64 + m.Text.Length * 3)
        w.WriteByte Version |> ignore
        w.WriteGuid m.Id |> ignore
        w.WriteInt64(m.SentAt.ToUnixTimeMilliseconds()) |> ignore
        Codec.writeUtf8 w m.Text
        w.ToArray()

    let decode (data: ReadOnlyMemory<byte>) : Result<ChatPayload, string> =
        Codec.tryRead data (fun r ->
            let version = r.ReadByte()
            if version <> Version then Codec.violation $"Unsupported chat version {version}"
            let id = r.ReadGuid()
            let ms = r.ReadInt64()
            if ms < 0L || ms > 253402300799999L then Codec.violation "Timestamp out of range"
            let text = Codec.readString r MaxTextLength
            { Id = id
              SentAt = DateTimeOffset.FromUnixTimeMilliseconds ms
              Text = text })
