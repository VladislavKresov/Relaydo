module Relaydo.Core.Tests.ProtocolTests

open System
open System.Net
open Xunit
open NetSync.Serialization
open NetSync
open Relaydo.Protocol

let private key () = NetIdentity.Generate().PublicKey
let private secret () = Security.Cryptography.RandomNumberGenerator.GetBytes Wire.SecretSize

let private roundTrip message =
    match Message.decode (ReadOnlyMemory(Message.encode message)) with
    | Decoded decoded -> decoded
    | other -> failwith $"Expected Decoded, got {other}"

[<Fact>]
let ``every message survives encode and decode`` () =
    let info =
        Info
            { PublicKey = key ()
              DeviceName = "Ноутбук"
              Platform = "Windows"
              AppVersion = "0.1.0"
              ListenPort = 47800
              Addresses = [ "192.168.1.5"; "fd00::1" ]
              TechnicalName = "DESKTOP-01"
              Capabilities = [ "rpc/1" ] }
    let messages =
        [ info
          PairingAccepted(secret ())
          Unpaired "removed"
          Request { Id = 7u; Method = "sys.ping"; Payload = [| 1uy; 2uy |] }
          Response
              { Id = 7u
                Status = RpcStatus.Forbidden
                Payload = [||]
                Error = "нет" } ]
    for m in messages do
        Assert.Equal(m, roundTrip m)

[<Fact>]
let ``RPC borrowed buffers preserve v1 bytes and never escape decoding`` () =
    let payload = [|1uy; 2uy; 3uy|]
    let id = 128u
    let calls =
        [ Request { Id = id; Method = "x"; Payload = payload },
          [|10uy; 128uy; 1uy; 1uy; 120uy; 3uy; 1uy; 2uy; 3uy|]
          Response { Id = id; Status = RpcStatus.Ok; Payload = payload; Error = "" },
          [|11uy; 128uy; 1uy; 0uy; 3uy; 1uy; 2uy; 3uy; 0uy|] ]
    for message, wire in calls do
        let encoded = Message.encodeMemory message
        Assert.Equal<byte[]>(wire, encoded.ToArray())
        // NetSync may hand out a slice and immediately reuse it on return.
        let pooled = Array.create (wire.Length + 16) 255uy
        encoded.CopyTo(pooled.AsMemory(7))
        let decoded = Message.decode (ReadOnlyMemory(pooled, 7, wire.Length))
        Array.Clear pooled
        Assert.Equal(Decoded message, decoded)

[<Fact>]
let ``RPC length limit is inclusive and oversized data fails in either direction`` () =
    let payload = Array.create Message.MaxRpcPayload 42uy
    let response bytes = Response { Id = UInt32.MaxValue; Status = RpcStatus.Ok; Payload = bytes; Error = "" }
    let encoded = Message.encodeMemory (response payload)
    match Message.decode encoded with
    | Decoded (Response result) -> Assert.True(result.Payload.AsSpan().SequenceEqual(payload))
    | _ -> failwith "Maximum response was rejected"
    let tooLarge = Array.zeroCreate<byte> (Message.MaxRpcPayload + 1)
    Assert.Throws<ArgumentException>(fun () -> Message.encodeMemory (response tooLarge) |> ignore) |> ignore
    let w = NetWriter(tooLarge.Length + 16)
    w.WriteVarUInt(11u).WriteVarUInt(1u).WriteByte(0uy).WriteBytes(tooLarge).WriteString("") |> ignore
    match Message.decode w.WrittenMemory with
    | Malformed _ -> ()
    | _ -> failwith "Oversized RPC was accepted"

[<Fact>]
let ``unknown message ids are reported, not failed`` () =
    let w = NetSync.Serialization.NetWriter()
    w.WriteVarUInt(999u).WriteString("future") |> ignore
    match Message.decode w.WrittenMemory with
    | UnknownMessage 999u -> ()
    | other -> failwith $"Unexpected {other}"

[<Fact>]
let ``truncated and hostile input is malformed`` () =
    let encoded = Message.encode (Unpaired "a reason that is long enough")
    for length in 0 .. encoded.Length - 1 do
        match Message.decode (ReadOnlyMemory(encoded, 0, length)) with
        | Malformed _ -> ()
        | Decoded _ when length = 0 -> failwith "empty input decoded"
        | other when length > 0 -> failwith $"Prefix of {length} bytes gave {other}"
        | _ -> ()
    // A string length claiming more than the bytes present.
    let w = NetSync.Serialization.NetWriter()
    w.WriteVarUInt(3u).WriteVarUInt(1_000_000u) |> ignore
    match Message.decode w.WrittenMemory with
    | Malformed _ -> ()
    | other -> failwith $"Unexpected {other}"

[<Fact>]
let ``random garbage never throws`` () =
    let rng = Random(42)
    for _ in 1..2000 do
        let bytes = Array.zeroCreate<byte> (rng.Next(0, 64))
        rng.NextBytes bytes
        Message.decode (ReadOnlyMemory bytes) |> ignore
        ConnectHello.decode (ReadOnlyMemory bytes) |> ignore
        DiscoveryAnnouncement.decode (ReadOnlyMemory bytes) |> ignore

[<Fact>]
let ``connect hello round trip for every auth kind`` () =
    for auth in [ Token(secret ()); PairingCode "123456"; PairingSecret(secret ()) ] do
        let hello =
            { PublicKey = key ()
              DeviceName = "Телефон"
              Platform = "Android"
              Auth = auth }
        Assert.Equal(Ok hello, ConnectHello.decode (ReadOnlyMemory(ConnectHello.encode hello)))

[<Fact>]
let ``long names are cut when writing`` () =
    let hello =
        { PublicKey = key ()
          DeviceName = String('x', 500)
          Platform = "Linux"
          Auth = PairingCode "1" }
    match ConnectHello.decode (ReadOnlyMemory(ConnectHello.encode hello)) with
    | Ok decoded -> Assert.Equal(Wire.MaxNameLength, decoded.DeviceName.Length)
    | Error e -> failwith e

[<Fact>]
let ``discovery announcement round trip`` () =
    let a =
        { PublicKey = key ()
          DeviceName = "ПК"
          Platform = "Linux"
          PairingOpen = true }
    Assert.Equal(Ok a, DiscoveryAnnouncement.decode (ReadOnlyMemory(DiscoveryAnnouncement.encode a)))

[<Fact>]
let ``pairing link round trip with IPv4 and IPv6`` () =
    let link =
        { PublicKey = key ()
          Secret = secret ()
          DeviceName = "Мой ПК & co"
          EndPoints = [ IPEndPoint(IPAddress.Parse "192.168.1.10", 47800); IPEndPoint(IPAddress.Parse "fd00::5", 47800) ] }
    let uri = PairingLink.toUri link
    Assert.StartsWith("relaydo://pair?", uri)
    Assert.Equal(Ok link, PairingLink.tryParse uri)

[<Fact>]
let ``bad pairing links are refused`` () =
    for text in [ ""; "hello"; "https://example.com/pair"; "relaydo://pair?v=1"; "relaydo://pair?v=2&k=a&s=b&a=1.2.3.4:5" ] do
        match PairingLink.tryParse text with
        | Error _ -> ()
        | Ok _ -> failwith $"Accepted '{text}'"

[<Fact>]
let ``chat payload round trip`` () =
    let m =
        { Id = Guid.NewGuid()
          SentAt = DateTimeOffset.FromUnixTimeMilliseconds 1_700_000_000_123L
          Text = "Привет 👋" }
    Assert.Equal(Ok m, ChatPayload.decode (ReadOnlyMemory(ChatPayload.encode m)))

[<Fact>]
let ``transfer messages round trip`` () =
    let offer =
        { TransferId = Guid.NewGuid()
          Target = Shared("abc", "docs/2024")
          Entries = [ { Path = "a/b.txt"; Size = 10L }; { Path = "пусто.txt"; Size = 0L } ] }
    Assert.Equal(Ok offer, Files.decodeOffer (ReadOnlyMemory(Files.encodeOffer offer)))
    for target in [ Inbox; Requested(Array.init 16 byte) ] do
        let o = { offer with Target = target }
        Assert.Equal(Ok o, Files.decodeOffer (ReadOnlyMemory(Files.encodeOffer o)))
    let reply = { Accepted = true; Reason = ""; Offsets = [ 5L; ResumeOffset.Done ] }
    Assert.Equal(Ok reply, Files.decodeReply (ReadOnlyMemory(Files.encodeReply reply)))
    let finish = { Results = [ FileResult.Ok; FileResult.HashMismatch ] }
    Assert.Equal(Ok finish, Files.decodeFinish (ReadOnlyMemory(Files.encodeFinish finish)))
    let listing =
        { Entries = [ { Name = "x"; IsDirectory = true; Size = 0L; Modified = DateTimeOffset.FromUnixTimeMilliseconds 1000L } ]
          Truncated = true }
    Assert.Equal(Ok listing, Files.decodeList (ReadOnlyMemory(Files.encodeList listing)))
    let download = { RootId = "r"; Paths = [ "a"; "b/c" ]; Token = Array.zeroCreate 16 }
    Assert.Equal(Ok download, Files.decodeDownload (ReadOnlyMemory(Files.encodeDownload download)))

[<Fact>]
let ``bulk frames round trip`` () =
    let id = Guid.NewGuid()
    let data = Array.init 1000 byte
    match Files.decodeFrame (ReadOnlyMemory(Files.encodeChunk id 7 123456789L (ReadOnlySpan data))) with
    | Ok(Chunk(i, index, offset, body)) ->
        Assert.Equal(id, i)
        Assert.Equal(7, index)
        Assert.Equal(123456789L, offset)
        Assert.Equal<byte[]>(data, body.ToArray())
    | other -> failwith $"Unexpected {other}"
    let hash = Array.init 32 byte
    match Files.decodeFrame (ReadOnlyMemory(Files.encodeFileEnd id 2 hash)) with
    | Ok(FileEnd(i, 2, h)) when i = id -> Assert.Equal<byte[]>(hash, h)
    | other -> failwith $"Unexpected {other}"

[<Fact>]
let ``oversized and negative values are refused`` () =
    let w = NetWriter(64)
    w.WriteByte(1uy).WriteGuid(Guid.NewGuid()).WriteVarUInt(0u).WriteInt64(-5L) |> ignore
    Assert.True(Result.isError (Files.decodeFrame w.WrittenMemory))
    let big = Array.zeroCreate<byte> (Files.ChunkSize + 1)
    Assert.True(Result.isError (Files.decodeFrame (ReadOnlyMemory(Files.encodeChunk (Guid.NewGuid()) 0 0L (ReadOnlySpan big)))))

[<Fact>]
let ``random garbage never throws in file and chat codecs`` () =
    let rng = Random(7)
    for _ in 1..3000 do
        let bytes = Array.zeroCreate<byte> (rng.Next(0, 96))
        rng.NextBytes bytes
        if bytes.Length > 0 && rng.Next 2 = 0 then bytes[0] <- 1uy // get past the version byte more often
        let m = ReadOnlyMemory bytes
        ChatPayload.decode m |> ignore
        Files.decodeOffer m |> ignore
        Files.decodeReply m |> ignore
        Files.decodeFinish m |> ignore
        Files.decodeFrame m |> ignore
        Files.decodeRoots m |> ignore
        Files.decodeListRequest m |> ignore
        Files.decodeList m |> ignore
        Files.decodeDownload m |> ignore
        Files.decodeTransferId m |> ignore

[<Fact>]
let ``strings that make the writer grow are encoded`` () =
    // Regression: NetWriter.WriteString (NetSync 2.0.0-rc.6) throws when the buffer has to grow.
    let reply = { Accepted = false; Reason = String('ж', 400); Offsets = [] }
    Assert.Equal(Ok reply, Files.decodeReply (ReadOnlyMemory(Files.encodeReply reply)))
    let m = { Id = Guid.NewGuid(); SentAt = DateTimeOffset.FromUnixTimeMilliseconds 0L; Text = String('ё', ChatPayload.MaxTextLength) }
    Assert.Equal(Ok m, ChatPayload.decode (ReadOnlyMemory(ChatPayload.encode m)))
    let offer =
        { TransferId = Guid.NewGuid()
          Target = Inbox
          Entries = [ for i in 1..50 -> { Path = $"папка/{String('ф', 200)}/{i}.txt"; Size = int64 i } ] }
    Assert.Equal(Ok offer, Files.decodeOffer (ReadOnlyMemory(Files.encodeOffer offer)))
