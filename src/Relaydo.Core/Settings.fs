namespace Relaydo.Core

open System
open System.IO
open System.Text.Json
open System.Text.Json.Nodes

/// Well-known settings keys.
module SettingKeys =
    [<Literal>]
    let DeviceName = "device.name"

    [<Literal>]
    let ListenPort = "network.listenPort"

    [<Literal>]
    let StartWithWindows = "desktop.startWithWindows"

    [<Literal>]
    let CloseToTray = "desktop.closeToTray"

    [<Literal>]
    let IncludePrereleases = "desktop.includePrereleases"

    [<Literal>]
    let AndroidPrereleases = "android.includePrereleases"

    /// Folder for received files; empty: PlatformServices.DownloadsDirectory.
    [<Literal>]
    let ReceiveDirectory = "files.receiveDirectory"

/// Flat key/value settings persisted as one JSON file.
/// Uses JsonNode only (no reflection-based serialization), so it is safe under trimming and AOT.
/// Writes go to a temporary file first and then replace the old one, so a crash never leaves half a file.
[<Sealed>]
type SettingsStore(path: string) =
    let gate = obj ()

    let load () =
        try
            if File.Exists path then
                match JsonNode.Parse(File.ReadAllText path) with
                | :? JsonObject as o -> o
                | _ -> JsonObject()
            else
                JsonObject()
        with :? JsonException ->
            // A corrupt file must not stop the app; keep it for diagnostics and start fresh.
            try File.Move(path, path + ".corrupt", true) with _ -> ()
            JsonObject()

    let root = load ()

    let save () =
        Directory.CreateDirectory(Path.GetDirectoryName(path) |> nonNull) |> ignore
        let tmp = path + ".tmp"
        File.WriteAllText(tmp, root.ToJsonString(JsonSerializerOptions(WriteIndented = true)))
        File.Move(tmp, path, true)

    member _.Path = path

    member _.TryGetString(key: string) : string option =
        lock gate (fun () ->
            match root[key] with
            | :? JsonValue as v ->
                match v.TryGetValue<string>() with
                | true, NonNull s -> Some s
                | _ -> None
            | _ -> None)

    member this.GetString(key: string, fallback: string) =
        this.TryGetString key |> Option.defaultValue fallback

    member _.GetInt(key: string, fallback: int) =
        lock gate (fun () ->
            match root[key] with
            | :? JsonValue as v ->
                match v.TryGetValue<int>() with
                | true, i -> i
                | _ -> fallback
            | _ -> fallback)

    member _.GetBool(key: string, fallback: bool) =
        lock gate (fun () ->
            match root[key] with
            | :? JsonValue as v ->
                match v.TryGetValue<bool>() with
                | true, b -> b
                | _ -> fallback
            | _ -> fallback)

    member _.SetString(key: string, value: string) =
        lock gate (fun () ->
            root[key] <- JsonValue.Create(value)
            save ())

    member _.SetInt(key: string, value: int) =
        lock gate (fun () ->
            root[key] <- JsonValue.Create(value)
            save ())

    member _.SetBool(key: string, value: bool) =
        lock gate (fun () ->
            root[key] <- JsonValue.Create(value)
            save ())

    member _.Remove(key: string) =
        lock gate (fun () ->
            if root.Remove key then save ())
