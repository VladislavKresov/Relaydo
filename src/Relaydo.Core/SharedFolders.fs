namespace Relaydo.Core

open System
open System.IO
open System.Security.Cryptography
open System.Text.Json.Nodes
open Relaydo.Protocol

[<RequireQualifiedAccess>]
type FolderAccess =
    | DevicePermissions
    | AllPaired
    | SelectedDevices of Set<string>

/// A local folder with its own audience of paired devices.
type SharedFolder =
    { Id: string
      Name: string
      Path: string
      Access: FolderAccess
      /// Devices with WriteFiles may upload into it.
      Writable: bool }

module FolderAccess =
    let private allowed (legacyPermission: Permission) (peer: PeerRecord) (folder: SharedFolder) =
        not peer.RevokedByPeer
        && match folder.Access with
           | FolderAccess.DevicePermissions -> Permission.has legacyPermission peer.Permissions
           | FolderAccess.AllPaired -> true
           | FolderAccess.SelectedDevices devices -> devices.Contains peer.DeviceId

    let canRead peer folder = allowed Permission.BrowseFiles peer folder

    let canWrite (peer: PeerRecord) (folder: SharedFolder) =
        folder.Writable
        && Permission.has Permission.WriteFiles peer.Permissions
        && allowed Permission.WriteFiles peer folder

/// Shared folders in "shared-folders.json". Thread-safe.
[<Sealed>]
type SharedFolderStore(path: string) =
    let gate = obj ()
    let changed = Event<unit>()

    let load () =
        match Json.tryLoad path with
        | Some root ->
            Json.array root "folders"
            |> List.choose (fun o ->
                match Json.str o "id", Json.str o "name", Json.str o "path" with
                | Some id, Some name, Some p ->
                    Some
                        { Id = id
                          Name = name
                          Path = p
                          Writable = Json.bool o "writable" |> Option.defaultValue false
                          Access =
                            match Json.str o "access" with
                            | Some "all" -> FolderAccess.AllPaired
                            | None | Some "permissions" -> FolderAccess.DevicePermissions
                            | _ ->
                                match o["devices"] with
                                | :? JsonArray as array ->
                                    array
                                    |> Seq.choose (fun value ->
                                        match value with
                                        | :? JsonValue as v ->
                                            match v.TryGetValue<string>() with
                                            | true, NonNull id -> Some id
                                            | _ -> None
                                        | _ -> None)
                                    |> Set.ofSeq |> FolderAccess.SelectedDevices
                                | _ -> FolderAccess.SelectedDevices Set.empty }
                | _ -> None)
        | None -> []

    let mutable folders = load ()

    let save () =
        let root = JsonObject()
        root["version"] <- JsonValue.Create 1
        root["folders"] <-
            Json.ofObjects (
                folders
                |> List.map (fun f ->
                    let o = JsonObject()
                    o["id"] <- JsonValue.Create f.Id
                    o["name"] <- JsonValue.Create f.Name
                    o["path"] <- JsonValue.Create f.Path
                    o["writable"] <- JsonValue.Create f.Writable
                    match f.Access with
                    | FolderAccess.DevicePermissions -> o["access"] <- JsonValue.Create "permissions"
                    | FolderAccess.AllPaired -> o["access"] <- JsonValue.Create "all"
                    | FolderAccess.SelectedDevices devices ->
                        o["access"] <- JsonValue.Create "selected"
                        let array = JsonArray()
                        for device in devices do array.Add(JsonValue.Create device)
                        o["devices"] <- array
                    o)
            )
        Json.save path root

    let mutate f =
        lock gate (fun () ->
            let previous = folders
            folders <- f folders
            try save ()
            with _ ->
                folders <- previous
                reraise ())
        changed.Trigger()

    [<CLIEvent>]
    member _.Changed = changed.Publish

    member _.All = lock gate (fun () -> folders)

    member _.TryFind(id: string) =
        lock gate (fun () -> folders |> List.tryFind (fun f -> f.Id = id))

    /// Shares a folder; the name shown to other devices defaults to the folder's own name.
    member _.Add(folderPath: string, ?name: string, ?writable: bool, ?access: FolderAccess) : SharedFolder =
        let full = Path.GetFullPath folderPath
        if not (Directory.Exists full) then invalidArg (nameof folderPath) $"Папка не найдена: {full}"
        let shownName =
            match name with
            | Some n when not (String.IsNullOrWhiteSpace n) -> n.Trim()
            | _ ->
                match Path.GetFileName(Path.TrimEndingDirectorySeparator full) with
                | null
                | "" -> full
                | n -> n
        let folder =
            { Id = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes 6)
              Name = (if shownName.Length > 128 then shownName.Substring(0, 128) else shownName)
              Path = full
              Access = defaultArg access (FolderAccess.SelectedDevices Set.empty)
              Writable = defaultArg writable false }
        mutate (fun all -> all @ [ folder ])
        folder

    member _.Remove(id: string) = mutate (List.filter (fun f -> f.Id <> id))

    member _.SetWritable(id: string, writable: bool) =
        mutate (List.map (fun f -> if f.Id = id then { f with Writable = writable } else f))

    member _.SetAccess(id: string, access: FolderAccess) =
        mutate (List.map (fun f -> if f.Id = id then { f with Access = access } else f))

/// Reading shared folders on behalf of another device. Every path is checked with SafePath.
module SharedFolderAccess =
    /// The full path of a directory or file inside the folder, or why it is refused.
    let resolve (folder: SharedFolder) (relative: string) : Result<string, string> =
        if not (Directory.Exists folder.Path) then
            Error "Папка недоступна"
        else
            SafePath.validateRelative relative |> Result.bind (SafePath.resolveUnder folder.Path)

    let private info (folder: SharedFolder) (entry: FileSystemInfo) : DirEntry option =
        if not (SafePath.entryStaysInside folder.Path entry.FullName) then
            None // a link leading out of the shared folder is not shown at all
        else
            match entry with
            | :? DirectoryInfo as d ->
                Some
                    { Name = d.Name
                      IsDirectory = true
                      Size = 0L
                      Modified = DateTimeOffset(d.LastWriteTimeUtc) }
            | :? FileInfo as f ->
                let size =
                    if isNull f.LinkTarget then f.Length
                    else
                        match f.ResolveLinkTarget true with
                        | :? FileInfo as t -> t.Length
                        | _ -> 0L
                Some
                    { Name = f.Name
                      IsDirectory = false
                      Size = size
                      Modified = DateTimeOffset(f.LastWriteTimeUtc) }
            | _ -> None

    /// Lists one directory: folders first, then files, by name. Names that are unsafe on some OS are kept
    /// out, since the other device could not ask for them anyway.
    let list (folder: SharedFolder) (relative: string) : Result<ListReply, string> =
        resolve folder relative
        |> Result.bind (fun full ->
            if not (Directory.Exists full) then
                Error "Папка не найдена"
            else
                try
                    let entries =
                        DirectoryInfo(full).EnumerateFileSystemInfos()
                        |> Seq.filter (fun e -> (SafePath.checkName e.Name).IsNone)
                        |> Seq.choose (info folder)
                        |> Seq.truncate (Files.MaxListEntries + 1)
                        |> List.ofSeq
                    let truncated = entries.Length > Files.MaxListEntries
                    let entries =
                        entries
                        |> List.truncate Files.MaxListEntries
                        |> List.sortBy (fun e -> (not e.IsDirectory), e.Name.ToLowerInvariant())
                    Ok { Entries = entries; Truncated = truncated }
                with
                | :? UnauthorizedAccessException -> Error "Нет доступа к папке"
                | :? IOException as ex -> Error ex.Message)

    /// A file to send: where it is on disk and its path inside the transfer.
    type Source = { FullPath: string; EntryPath: string; Size: int64 }

    /// Expands files and directories into a flat file list. Directory links are not followed (no cycles),
    /// file links only when they stay inside the folder. Entry paths start at each requested item's name.
    let collect (folder: SharedFolder) (relatives: string list) : Result<Source list, string> =
        let rec walk (dir: DirectoryInfo) (prefix: string) (acc: ResizeArray<Source>) =
            for e in dir.EnumerateFileSystemInfos() do
                if acc.Count > Files.MaxEntries then invalidOp $"Больше {Files.MaxEntries} файлов"
                if (SafePath.checkName e.Name).IsNone then
                    match e with
                    | :? DirectoryInfo as d when isNull d.LinkTarget -> walk d (prefix + d.Name + "/") acc
                    | :? FileInfo as f when SafePath.entryStaysInside folder.Path f.FullName ->
                        let size =
                            if isNull f.LinkTarget then f.Length
                            else
                                match f.ResolveLinkTarget true with
                                | :? FileInfo as t -> t.Length
                                | _ -> -1L
                        if size >= 0L then acc.Add { FullPath = f.FullName; EntryPath = prefix + f.Name; Size = size }
                    | _ -> ()
        try
            let acc = ResizeArray<Source>()
            let mutable error = None
            for rel in relatives do
                if error.IsNone then
                    match resolve folder rel with
                    | Error e -> error <- Some e
                    | Ok full when File.Exists full ->
                        let f = FileInfo full
                        acc.Add { FullPath = full; EntryPath = f.Name; Size = f.Length }
                    | Ok full when Directory.Exists full ->
                        let d = DirectoryInfo full
                        let name = if rel = "" then folder.Name else d.Name
                        walk d (SafePath.sanitizeName name + "/") acc
                    | Ok _ -> error <- Some $"Не найдено: {rel}"
            match error with
            | Some e -> Error e
            | None when acc.Count = 0 -> Error "Нет файлов для отправки"
            | None -> Ok(List.ofSeq acc)
        with
        | :? InvalidOperationException as ex -> Error ex.Message
        | :? UnauthorizedAccessException -> Error "Нет доступа к файлу"
        | :? IOException as ex -> Error ex.Message
