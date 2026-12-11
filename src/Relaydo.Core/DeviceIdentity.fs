namespace Relaydo.Core

open System
open NetSync
open Relaydo.Platform

/// The device's long-term X25519 key pair. Its fingerprint is the DeviceId other devices pin when pairing.
[<Sealed>]
type DeviceIdentity private (identity: NetIdentity, created: bool) =
    /// Key name in the platform key store.
    static member StorageKey = "device-identity"

    /// The NetSync identity used as ServerIdentity of this device's NetServer.
    member _.NetIdentity = identity
    member _.PublicKey = identity.PublicKey
    /// NetSync fingerprint "SHA256:xx:xx:…" (16 bytes); stable for the life of the installation.
    member _.DeviceId = identity.Fingerprint
    /// True when the key pair was generated during this start (first run, or the store was wiped).
    member _.WasCreated = created

    /// Loads the identity from the key store, generating and saving a new one when there is none
    /// or the stored value is unreadable.
    static member LoadOrCreate(store: IKeyStore) : DeviceIdentity =
        let fromStore =
            match KeyStore.tryLoad store DeviceIdentity.StorageKey with
            | Some bytes ->
                try
                    try
                        if bytes.Length = NetIdentity.PrivateKeySize then Some(NetIdentity.FromPrivateKey bytes) else None
                    with _ -> None
                finally
                    Array.Clear bytes // FromPrivateKey keeps its own copy
            | None -> None

        match fromStore with
        | Some identity -> new DeviceIdentity(identity, false)
        | None ->
            let identity = NetIdentity.Generate()
            let privateKey = identity.ExportPrivateKey()
            try store.Save(DeviceIdentity.StorageKey, privateKey)
            finally Array.Clear privateKey
            new DeviceIdentity(identity, true)

    interface IDisposable with
        member _.Dispose() = identity.Dispose()
