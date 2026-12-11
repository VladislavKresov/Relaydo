namespace Relaydo.Protocol

open System
open NetSync.Serialization

/// What a device announces in its LAN discovery datagrams (NetSync LanServerBroadcaster payload, ≤ 1 KB).
type DiscoveryAnnouncement =
    { PublicKey: byte[]
      DeviceName: string
      Platform: string
      /// True while the device shows a pairing code.
      PairingOpen: bool }

module DiscoveryAnnouncement =
    [<Literal>]
    let private Version = 1uy

    let encode (a: DiscoveryAnnouncement) : byte[] =
        let w = NetWriter(96)
        w.WriteByte Version |> ignore
        Codec.writeKey w a.PublicKey
        Codec.writeString w Wire.MaxNameLength a.DeviceName
        Codec.writeString w 32 a.Platform
        w.WriteByte(if a.PairingOpen then 1uy else 0uy) |> ignore
        w.ToArray()

    let decode (data: ReadOnlyMemory<byte>) : Result<DiscoveryAnnouncement, string> =
        Codec.tryRead data (fun r ->
            let version = r.ReadByte()
            // A newer version may append fields; it must keep this prefix.
            if version < Version then Codec.violation $"Unsupported announcement version {version}"
            let key = Codec.readKey r
            let name = Codec.readString r Wire.MaxNameLength
            let platform = Codec.readString r 32
            let flags = r.ReadByte()
            { PublicKey = key
              DeviceName = name
              Platform = platform
              PairingOpen = flags &&& 1uy <> 0uy })
