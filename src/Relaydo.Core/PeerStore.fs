namespace Relaydo.Core

open System
open System.IO
open System.Net
open System.Text.Json
open System.Text.Json.Nodes
open NetSync
open Relaydo.Platform

/// What a paired device may do on this device. Checked on this side for every incoming request.
[<Flags>]
type Permission =
    | None = 0
    /// Send messages to this device.
    | Messages = 1
    /// Push files to this device (each transfer may still ask for confirmation).
    | ReceiveFiles = 2
    /// List and download files from shared folders.
    | BrowseFiles = 4
    /// Upload, rename and delete inside shared folders.
    | WriteFiles = 8
    /// Reserved for the legacy clipboard push permission.
    | Clipboard = 16
    /// Run actions exposed on this device.
    | Commands = 32
    /// Use this device as the intermediate node (A → this → C).
    | Relay = 64
    /// See this device's screen.
    | RemoteView = 128
    /// Control this device's mouse and keyboard.
    | RemoteControl = 256
    /// Advertise this peer to devices allowed to use the local node as a relay.
    | ShareViaRelay = 512
    /// Read a snapshot of this device's system clipboard on request.
    | ReadClipboard = 1024
    | RemoteAudio = 2048
    /// These three preferences can only be chosen by the local owner.
    | AlwaysView = 4096
    | AlwaysControl = 8192
    | AlwaysAudio = 16384

module Permission =
    /// Granted to a newly paired device.
    let defaults = Permission.Messages ||| Permission.ReceiveFiles

    let has (required: Permission) (granted: Permission) = granted &&& required = required

    let desktop = Permission.RemoteView ||| Permission.RemoteControl ||| Permission.RemoteAudio
    let always = Permission.AlwaysView ||| Permission.AlwaysControl ||| Permission.AlwaysAudio

    let normalize flags =
        let dropUnless required dependent value =
            if has required value then value else value &&& ~~~dependent
        flags
        |> dropUnless Permission.RemoteView (Permission.RemoteControl ||| Permission.RemoteAudio ||| always)
        |> dropUnless Permission.AlwaysView (Permission.AlwaysControl ||| Permission.AlwaysAudio)
        |> dropUnless Permission.RemoteControl Permission.AlwaysControl
        |> dropUnless Permission.RemoteAudio Permission.AlwaysAudio

    let remember requested =
        Permission.AlwaysView |||
        (if has Permission.RemoteControl requested then Permission.AlwaysControl else Permission.None) |||
        (if has Permission.RemoteAudio requested then Permission.AlwaysAudio else Permission.None)

/// A paired device as remembered by this device. The pairing token is kept separately in the key store.
type PeerRecord =
    { DeviceId: string
      PublicKey: byte[]
      Name: string
      TechnicalName: string
      Platform: string
      PairedAt: DateTimeOffset
      LastSeen: DateTimeOffset option
      /// Endpoints where the device was reachable, most recent first.
      EndPoints: IPEndPoint list
      /// What the device may do here.
      Permissions: Permission
      ExtensionGrants: Set<string>
      /// The device removed the pairing on its side (it refused our token).
      RevokedByPeer: bool }

module PeerRecord =
    [<Literal>]
    let MaxEndPoints = 8

    /// Moves the endpoints to the front, keeping the list short and free of duplicates.
    let rememberEndPoints (endpoints: IPEndPoint seq) (record: PeerRecord) =
        let merged =
            Seq.append endpoints record.EndPoints
            |> Seq.distinctBy string
            |> Seq.truncate MaxEndPoints
            |> List.ofSeq
        { record with EndPoints = merged }

/// Paired devices in "peers.json" plus their tokens in the platform key store.
/// Thread-safe; Changed fires after every modification (on the modifying thread).
[<Sealed>]
type PeerStore(path: string, keyStore: IKeyStore) =
    let gate = obj ()
    let changed = Event<unit>()

    /// Key-store name of a peer's token: "peer-" + 32 hex chars of the public key hash.
    static let tokenKey (publicKey: byte[]) =
        let hash = Security.Cryptography.SHA256.HashData publicKey
        "peer-" + Convert.ToHexStringLower(hash, 0, 16)

    static let toJson (r: PeerRecord) =
        let o = JsonObject()
        o["deviceId"] <- JsonValue.Create r.DeviceId
        o["publicKey"] <- JsonValue.Create(Convert.ToBase64String r.PublicKey)
        o["name"] <- JsonValue.Create r.Name
        o["technicalName"] <- JsonValue.Create r.TechnicalName
        o["platform"] <- JsonValue.Create r.Platform
        o["pairedAt"] <- JsonValue.Create(r.PairedAt.ToString "O")
        match r.LastSeen with
        | Some t -> o["lastSeen"] <- JsonValue.Create(t.ToString "O")
        | None -> ()
        let eps = JsonArray()
        for ep in r.EndPoints do
            eps.Add(JsonValue.Create(string ep))
        o["endPoints"] <- eps
        o["permissions"] <- JsonValue.Create(int r.Permissions)
        let grants = JsonArray()
        for grant in r.ExtensionGrants do grants.Add(JsonValue.Create grant)
        o["extensionGrants"] <- grants
        o["revokedByPeer"] <- JsonValue.Create r.RevokedByPeer
        o

    static let str (o: JsonObject) (name: string) =
        match o[name] with
        | :? JsonValue as v ->
            match v.TryGetValue<string>() with
            | true, NonNull s -> Some s
            | _ -> None
        | _ -> None

    static let fromJson (o: JsonObject) : PeerRecord option =
        try
            match str o "publicKey", str o "name" with
            | Some key, Some name ->
                let publicKey = Convert.FromBase64String key
                if publicKey.Length <> 32 then
                    None
                else
                    let endPoints =
                        match o["endPoints"] with
                        | :? JsonArray as arr ->
                            arr
                            |> Seq.choose (fun n ->
                                match n with
                                | :? JsonValue as v ->
                                    match v.TryGetValue<string>() with
                                    | true, NonNull s ->
                                        match IPEndPoint.TryParse s with
                                        | true, NonNull ep -> Some ep
                                        | _ -> None
                                    | _ -> None
                                | _ -> None)
                            |> List.ofSeq
                        | _ -> []
                    let perms =
                        match o["permissions"] with
                        | :? JsonValue as v ->
                            match v.TryGetValue<int>() with
                            | true, i -> enum<Permission> i
                            | _ -> Permission.defaults
                        | _ -> Permission.defaults
                    let revoked =
                        match o["revokedByPeer"] with
                        | :? JsonValue as v ->
                            match v.TryGetValue<bool>() with
                            | true, b -> b
                            | _ -> false
                        | _ -> false
                    Some
                        { DeviceId = NetIdentity.GetFingerprint publicKey // derived, never trusted from the file
                          PublicKey = publicKey
                          Name = name
                          TechnicalName = str o "technicalName" |> Option.defaultValue name
                          Platform = str o "platform" |> Option.defaultValue ""
                          PairedAt =
                            str o "pairedAt"
                            |> Option.bind (fun s ->
                                match DateTimeOffset.TryParse s with
                                | true, t -> Some t
                                | _ -> None)
                            |> Option.defaultValue DateTimeOffset.UnixEpoch
                          LastSeen =
                            str o "lastSeen"
                            |> Option.bind (fun s ->
                                match DateTimeOffset.TryParse s with
                                | true, t -> Some t
                                | _ -> None)
                          EndPoints = endPoints
                          Permissions = perms
                          ExtensionGrants = Json.strings o "extensionGrants" |> Set.ofList
                          RevokedByPeer = revoked }
            | _ -> None
        with :? FormatException ->
            None

    let load () =
        try
            if File.Exists path then
                match JsonNode.Parse(File.ReadAllText path) with
                | :? JsonObject as root ->
                    match root["peers"] with
                    | :? JsonArray as arr ->
                        arr
                        |> Seq.choose (fun n ->
                            match n with
                            | :? JsonObject as o -> fromJson o
                            | _ -> None)
                        |> Seq.map (fun r -> r.DeviceId, r)
                        |> Map.ofSeq
                    | _ -> Map.empty
                | _ -> Map.empty
            else
                Map.empty
        with :? JsonException ->
            try File.Move(path, path + ".corrupt", true) with _ -> ()
            Map.empty

    let mutable peers: Map<string, PeerRecord> = load ()

    let save () =
        let root = JsonObject()
        let arr = JsonArray()
        for r in peers.Values do
            arr.Add(toJson r)
        root["version"] <- JsonValue.Create 1
        root["peers"] <- arr
        Directory.CreateDirectory(Path.GetDirectoryName path |> nonNull) |> ignore
        let tmp = path + ".tmp"
        File.WriteAllText(tmp, root.ToJsonString(JsonSerializerOptions(WriteIndented = true)))
        File.Move(tmp, path, true)

    let mutate (f: Map<string, PeerRecord> -> Map<string, PeerRecord>) =
        lock gate (fun () ->
            peers <- f peers
            save ())
        changed.Trigger()

    /// Fires after any change.
    [<CLIEvent>]
    member _.Changed = changed.Publish

    member _.All: PeerRecord list =
        lock gate (fun () -> peers.Values |> Seq.sortBy (fun r -> r.Name) |> List.ofSeq)

    member _.TryFind(deviceId: string) = lock gate (fun () -> Map.tryFind deviceId peers)

    member this.TryFindByKey(publicKey: byte[]) =
        this.TryFind(NetIdentity.GetFingerprint publicKey)

    /// Adds or replaces the record and stores the token.
    member _.Save(record: PeerRecord, token: byte[]) =
        keyStore.Save(tokenKey record.PublicKey, token)
        mutate (Map.add record.DeviceId record)

    /// Updates the record if it still exists. Returns the new record.
    member _.Update(deviceId: string, f: PeerRecord -> PeerRecord) : PeerRecord option =
        let mutable result = None
        let changedAny =
            lock gate (fun () ->
                match Map.tryFind deviceId peers with
                | Some r ->
                    let updated = f r
                    result <- Some updated
                    if updated <> r then
                        let previous = peers
                        peers <- Map.add deviceId updated peers
                        try save ()
                        with _ ->
                            peers <- previous
                            reraise ()
                        true
                    else
                        false
                | None -> false)
        if changedAny then changed.Trigger()
        result

    member _.Remove(deviceId: string) =
        match lock gate (fun () -> Map.tryFind deviceId peers) with
        | Some r ->
            keyStore.Delete(tokenKey r.PublicKey)
            mutate (Map.remove deviceId)
        | None -> ()

    /// The pairing token, or None when it is missing (store wiped): the device must pair again.
    member _.TryGetToken(record: PeerRecord) =
        KeyStore.tryLoad keyStore (tokenKey record.PublicKey)
