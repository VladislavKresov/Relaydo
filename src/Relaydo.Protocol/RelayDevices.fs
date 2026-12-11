namespace Relaydo.Protocol

open System
open NetSync.Serialization

type RelayDevice =
    { PublicKey: byte[]
      Name: string
      Platform: string }

module RelayDevices =
    let private readDevice (r: NetReader) : RelayDevice =
        { PublicKey = Codec.readKey r
          Name = Codec.readString r Wire.MaxNameLength
          Platform = Codec.readString r Wire.MaxNameLength }

    let private writeDevice (w: NetWriter) (device: RelayDevice) =
        Codec.writeKey w device.PublicKey
        Codec.writeString w Wire.MaxNameLength device.Name
        Codec.writeString w Wire.MaxNameLength device.Platform

    let encode (devices: RelayDevice list) =
        let w = NetWriter(256)
        w.WriteByte 1uy |> ignore
        Codec.writeList w 128 writeDevice devices
        w.ToArray()

    let decode (payload: ReadOnlyMemory<byte>) =
        Codec.tryRead payload (fun r ->
            if r.ReadByte() <> 1uy then Codec.violation "Unsupported relay directory version"
            Codec.readList r 128 readDevice)
