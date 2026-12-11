namespace Relaydo.Protocol

open System
open System.IO
open NetSync.Serialization

/// Constants shared by every Relaydo peer.
module Wire =
    /// NetConfig.AppId: NetSync refuses peers of another application.
    [<Literal>]
    let AppId = "relaydo"

    /// NetConfig.AppProtocolVersion: bumped only for incompatible changes. Compatible additions go
    /// through capabilities and new message ids (unknown ids are ignored).
    [<Literal>]
    let ProtocolVersion = 1us

    /// Size of a device public key (X25519).
    [<Literal>]
    let PublicKeySize = 32

    /// Size of the per-pair token and of the QR pairing secret.
    [<Literal>]
    let SecretSize = 32

    [<Literal>]
    let MaxNameLength = 64

    [<Literal>]
    let MaxAddresses = 16

/// NetSync channel ids. Client and server must declare the same table, so every channel exists from v1.
module Channels =
    /// TCP, high priority: pairing, RPC, messages, clipboard.
    [<Literal>]
    let Control = 0uy

    /// Reliable-ordered UDP, low priority (LEDBAT): file transfers.
    [<Literal>]
    let Bulk = 1uy

    /// Unreliable-fragmented UDP: remote desktop frames (later).
    [<Literal>]
    let Frames = 2uy

    /// Reliable-ordered UDP, high priority: keys and clicks (later).
    [<Literal>]
    let Input = 3uy

    /// Unreliable-sequenced UDP, high priority: pointer moves (later).
    [<Literal>]
    let Pointer = 4uy

/// Raised by readers on structurally valid but unacceptable input (too long, wrong size, bad value).
exception ProtocolViolation of string

/// Bounded readers and writers over NetSync's NetReader/NetWriter. Every length coming from the network is checked.
module internal Codec =
    let violation msg = raise (ProtocolViolation msg)

    let writeKey (w: NetWriter) (key: byte[]) =
        if key.Length <> Wire.PublicKeySize then invalidArg (nameof key) "Public key must be 32 bytes"
        w.WriteRaw(ReadOnlySpan key) |> ignore

    let readKey (r: NetReader) = r.ReadRaw Wire.PublicKeySize

    let writeSecret (w: NetWriter) (secret: byte[]) =
        if secret.Length <> Wire.SecretSize then invalidArg (nameof secret) "Secret must be 32 bytes"
        w.WriteRaw(ReadOnlySpan secret) |> ignore

    let readSecret (r: NetReader) = r.ReadRaw Wire.SecretSize

    let readString (r: NetReader) (maxLength: int) =
        let s = r.ReadString()
        if s.Length > maxLength then violation $"String longer than {maxLength}"
        s

    /// Same wire format as NetWriter.WriteString (var-uint byte count + UTF-8). NetWriter.WriteString in
    /// NetSync 2.0.0-rc.6 throws when the string makes the buffer grow (it encodes into the old buffer),
    /// so strings go through WriteBytes until that is fixed in NetSync (docs/PLAN.md, NetSync backlog).
    let writeUtf8 (w: NetWriter) (s: string) =
        w.WriteBytes(ReadOnlySpan(Text.Encoding.UTF8.GetBytes s)) |> ignore

    let writeString (w: NetWriter) (maxLength: int) (s: string) =
        let s = if s.Length > maxLength then s.Substring(0, maxLength) else s
        writeUtf8 w s

    let readBytes (r: NetReader) (maxLength: int) =
        let b = r.ReadBytes()
        if b.Length > maxLength then violation $"Byte field longer than {maxLength}"
        b

    let writeList (w: NetWriter) (maxCount: int) (write: NetWriter -> 'T -> unit) (items: 'T list) =
        let items = List.truncate maxCount items
        w.WriteVarUInt(uint32 items.Length) |> ignore
        for item in items do
            write w item

    let readList (r: NetReader) (maxCount: int) (read: NetReader -> 'T) =
        let count = r.ReadVarUInt()
        if count > uint32 maxCount then violation $"List longer than {maxCount}"
        List.init (int count) (fun _ -> read r)

    /// Runs a reader; truncated or hostile input becomes Error instead of an exception.
    let tryRead (data: ReadOnlyMemory<byte>) (read: NetReader -> 'T) : Result<'T, string> =
        try
            let r = NetReader(data)
            Ok(read r)
        with
        | :? EndOfStreamException -> Error "truncated"
        | ProtocolViolation msg -> Error msg
        | :? ArgumentException as ex -> Error ex.Message
