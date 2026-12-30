namespace Relaydo.Protocol

open System
open NetSync.Serialization

/// How a connecting device proves it may connect.
type PeerAuth =
    /// Already paired: the secret token both sides got at pairing.
    | Token of byte[]
    /// Pairing by the short code shown on the other device.
    | PairingCode of string
    /// Pairing by the QR link (the client also pinned the server key from the link).
    | PairingSecret of byte[]

/// NetSync connect data, sent encrypted under the session keys (the server is already authenticated
/// when the client pins its key).
type ConnectHello =
    { PublicKey: byte[]
      DeviceName: string
      Platform: string
      Auth: PeerAuth }

/// Sent by both sides as the first message of every session.
type PeerInfo =
    { PublicKey: byte[]
      DeviceName: string
      TechnicalName: string
      Platform: string
      AppVersion: string
      /// Port this device's server listens on (0 when it doesn't listen).
      ListenPort: int
      /// This device's own addresses ("ip"), so the peer can reach it later on another network.
      Addresses: string list
      /// Feature flags such as "rpc/1"; unknown ones are ignored.
      Capabilities: string list }

type RpcStatus =
    | Ok = 0uy
    | Failed = 1uy
    | UnknownMethod = 2uy
    | Forbidden = 3uy

type RpcRequest =
    { Id: uint32
      Method: string
      Payload: byte[] }

type RpcResponse =
    { Id: uint32
      Status: RpcStatus
      Payload: byte[]
      Error: string }

/// Messages of the control channel. Wire format: [id: var-uint][body]; unknown ids are skipped.
type Message =
    | Info of PeerInfo
    /// Server to client after a successful pairing: the token for later connections.
    | PairingAccepted of token: byte[]
    /// The sender removed the pairing; the receiver should forget it too.
    | Unpaired of reason: string
    | Request of RpcRequest
    | Response of RpcResponse

type DecodeResult =
    | Decoded of Message
    | UnknownMessage of id: uint32
    | Malformed of reason: string

module ConnectHello =
    [<Literal>]
    let private Version = 1uy

    let encode (hello: ConnectHello) : byte[] =
        let w = NetWriter(128)
        w.WriteByte Version |> ignore
        Codec.writeKey w hello.PublicKey
        Codec.writeString w Wire.MaxNameLength hello.DeviceName
        Codec.writeString w 32 hello.Platform
        match hello.Auth with
        | Token token ->
            w.WriteByte 1uy |> ignore
            Codec.writeSecret w token
        | PairingCode code ->
            w.WriteByte 2uy |> ignore
            Codec.writeString w 16 code
        | PairingSecret secret ->
            w.WriteByte 3uy |> ignore
            Codec.writeSecret w secret
        w.ToArray()

    let decode (data: ReadOnlyMemory<byte>) : Result<ConnectHello, string> =
        Codec.tryRead data (fun r ->
            let version = r.ReadByte()
            if version <> Version then Codec.violation $"Unsupported hello version {version}"
            let key = Codec.readKey r
            let name = Codec.readString r Wire.MaxNameLength
            let platform = Codec.readString r 32
            let auth =
                match r.ReadByte() with
                | 1uy -> Token(Codec.readSecret r)
                | 2uy -> PairingCode(Codec.readString r 16)
                | 3uy -> PairingSecret(Codec.readSecret r)
                | other -> Codec.violation $"Unknown auth kind {other}"
            { PublicKey = key
              DeviceName = name
              Platform = platform
              Auth = auth })

module Message =
    [<Literal>]
    let private IdInfo = 1u

    [<Literal>]
    let private IdPairingAccepted = 2u

    [<Literal>]
    let private IdUnpaired = 3u

    [<Literal>]
    let private IdRequest = 10u

    [<Literal>]
    let private IdResponse = 11u

    /// Upper bound of an RPC payload on the control channel; bulk data goes through streams.
    [<Literal>]
    let MaxRpcPayload = 1024 * 1024

    let private initialCapacity message =
        // Avoid growing the buffer again just to append the response error field.
        // A maximum of 12 header bytes plus 3 UTF-8 bytes per UTF-16 code unit.
        let rpc (payload: byte[]) (field: string) limit =
            if payload.Length > MaxRpcPayload then invalidArg (nameof message) "RPC payload too large"
            12 + payload.Length + 3 * min limit field.Length
        match message with
        | Request req -> rpc req.Payload req.Method 128
        | Response resp -> rpc resp.Payload resp.Error 500
        | _ -> 128

    /// The writer is private to this message. Its buffer stays valid throughout SendAsync.
    let encodeMemory (message: Message) : ReadOnlyMemory<byte> =
        let w = NetWriter(initialCapacity message)
        match message with
        | Info info ->
            w.WriteVarUInt IdInfo |> ignore
            Codec.writeKey w info.PublicKey
            Codec.writeString w Wire.MaxNameLength info.DeviceName
            Codec.writeString w 32 info.Platform
            Codec.writeString w 64 info.AppVersion
            w.WriteVarUInt(uint32 info.ListenPort) |> ignore
            Codec.writeList w Wire.MaxAddresses (fun w a -> Codec.writeString w 64 a) info.Addresses
            Codec.writeList w 64 (fun w c -> Codec.writeString w 64 c) info.Capabilities
            // Optional tail: v1 readers stop after capabilities. Never included in LAN beacons.
            Codec.writeString w Wire.MaxNameLength info.TechnicalName
        | PairingAccepted token ->
            w.WriteVarUInt IdPairingAccepted |> ignore
            Codec.writeSecret w token
        | Unpaired reason ->
            w.WriteVarUInt IdUnpaired |> ignore
            Codec.writeString w 200 reason
        | Request req ->
            w.WriteVarUInt IdRequest |> ignore
            w.WriteVarUInt req.Id |> ignore
            Codec.writeString w 128 req.Method
            w.WriteBytes(ReadOnlySpan req.Payload) |> ignore
        | Response resp ->
            w.WriteVarUInt IdResponse |> ignore
            w.WriteVarUInt resp.Id |> ignore
            w.WriteByte(byte resp.Status) |> ignore
            w.WriteBytes(ReadOnlySpan resp.Payload) |> ignore
            Codec.writeString w 500 resp.Error
        w.WrittenMemory

    let encode (message: Message) : byte[] = (encodeMemory message).ToArray()

    // Incoming memory may be pooled. Validate the length before allocating an owned
    // payload that can outlive the callback for an asynchronous RPC.
    let private readPayload (reader: NetReader) =
        let bytes = reader.ReadBytesMemory()
        if bytes.Length > MaxRpcPayload then Codec.violation $"Byte field longer than {MaxRpcPayload}"
        bytes.ToArray()

    let decode (data: ReadOnlyMemory<byte>) : DecodeResult =
        let result =
            Codec.tryRead data (fun r ->
                match r.ReadVarUInt() with
                | IdInfo ->
                    let key = Codec.readKey r
                    let name = Codec.readString r Wire.MaxNameLength
                    let platform = Codec.readString r 32
                    let version = Codec.readString r 64
                    let port = r.ReadVarUInt()
                    if port > 65535u then Codec.violation "Port out of range"
                    let addresses = Codec.readList r Wire.MaxAddresses (fun r -> Codec.readString r 64)
                    let caps = Codec.readList r 64 (fun r -> Codec.readString r 64)
                    let technical = if r.Remaining > 0 then Codec.readString r Wire.MaxNameLength else name
                    Decoded(
                        Info
                            { PublicKey = key
                              DeviceName = name
                              TechnicalName = technical
                              Platform = platform
                              AppVersion = version
                              ListenPort = int port
                              Addresses = addresses
                              Capabilities = caps }
                    )
                | IdPairingAccepted -> Decoded(PairingAccepted(Codec.readSecret r))
                | IdUnpaired -> Decoded(Unpaired(Codec.readString r 200))
                | IdRequest ->
                    let id = r.ReadVarUInt()
                    let methodName = Codec.readString r 128
                    let payload = readPayload r
                    Decoded(Request { Id = id; Method = methodName; Payload = payload })
                | IdResponse ->
                    let id = r.ReadVarUInt()
                    let status: RpcStatus = LanguagePrimitives.EnumOfValue(r.ReadByte())
                    let payload = readPayload r
                    let error = Codec.readString r 500
                    Decoded(
                        Response
                            { Id = id
                              Status = status
                              Payload = payload
                              Error = error }
                    )
                | unknown -> UnknownMessage unknown)
        match result with
        | Result.Ok decoded -> decoded
        | Result.Error reason -> Malformed reason
