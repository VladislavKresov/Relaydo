namespace Relaydo.Core

open System
open System.Collections.Generic
open System.IO

/// Reclaims completed clipboard copies after they stop being referenced.
type ClipboardFileCache(directory: string) =
    // A paste may still be reading these files after the clipboard changes.
    let grace = TimeSpan.FromMinutes 5.
    let root = Path.GetFullPath directory
    let mutable unused = Dictionary<Guid, int64>()

    member _.Prune(clipboardPaths: string list option, now: int64) =
        let previous = unused
        let next = Dictionary<Guid, int64>()
        unused <- next
        match clipboardPaths with
        | Some paths when Directory.Exists root && not (File.GetAttributes(root).HasFlag(FileAttributes.ReparsePoint)) ->
            let pinned = HashSet<Guid>()
            let mutable includesRoot = false
            for path in paths do
                let relative = Path.GetRelativePath(root, path)
                if relative = "." then includesRoot <- true
                let first = relative.Split([| Path.DirectorySeparatorChar; Path.AltDirectorySeparatorChar |], 2)[0]
                match Guid.TryParseExact(first, "N") with
                | true, id -> pinned.Add id |> ignore
                | _ -> ()
            if not includesRoot then
                for entry in Directory.EnumerateDirectories root do
                    match Guid.TryParseExact(Path.GetFileName entry, "N") with
                    | true, id when not (pinned.Contains id) ->
                        let since =
                            match previous.TryGetValue id with
                            | true, since -> since
                            | _ -> now
                        try
                            let info = DirectoryInfo entry
                            if not (info.Attributes.HasFlag(FileAttributes.ReparsePoint)) then
                                if now - since >= int64 grace.TotalMilliseconds then info.Delete(true)
                                else next[id] <- since
                        with :? IOException | :? UnauthorizedAccessException ->
                            next[id] <- since
                    | _ -> ()
        | _ -> ()
