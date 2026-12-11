namespace Relaydo.Core

open System
open System.IO
open System.Text

/// Path rules for everything that comes from another device: names in incoming transfers and paths in
/// shared-folder requests. The rules are the same on every OS, because files travel between all of them.
module SafePath =
    /// Characters not allowed in a file name on at least one supported OS.
    let private invalidChars = set [ '<'; '>'; ':'; '"'; '/'; '\\'; '|'; '?'; '*' ]

    let private isInvalidChar (c: char) = c < ' ' || invalidChars.Contains c

    let private reservedNames =
        set
            [ yield "CON"
              yield "PRN"
              yield "AUX"
              yield "NUL"
              yield "CONIN$"
              yield "CONOUT$"
              for i in 0..9 do
                  yield $"COM{i}"
                  yield $"LPT{i}"
              for s in [ "¹"; "²"; "³" ] do
                  yield "COM" + s
                  yield "LPT" + s ]

    /// Windows device names (CON, NUL, COM1, …), also with an extension ("nul.txt").
    let isReservedName (name: string) =
        let stem =
            match name.IndexOf '.' with
            | -1 -> name
            | i -> name.Substring(0, i)
        reservedNames.Contains(stem.TrimEnd(' ').ToUpperInvariant())

    /// Longest name in UTF-8 bytes (ext4, APFS and NTFS all allow 255).
    [<Literal>]
    let MaxNameBytes = 255

    let private truncateUtf8 (name: string) =
        if Encoding.UTF8.GetByteCount name <= MaxNameBytes then
            name
        else
            let ext = Path.GetExtension name |> nonNull
            let ext = if ext.Length > 16 then "" else ext
            let mutable stem = name.Substring(0, name.Length - ext.Length)
            while stem.Length > 1 && Encoding.UTF8.GetByteCount(stem + ext) > MaxNameBytes do
                stem <- stem.Substring(0, stem.Length - 1)
                if Char.IsHighSurrogate stem[stem.Length - 1] then stem <- stem.Substring(0, stem.Length - 1)
            stem + ext

    /// Why a name is unacceptable as is, or None.
    let checkName (name: string) : string option =
        if String.IsNullOrEmpty name then Some "пустое имя"
        elif name = "." || name = ".." then Some "имя «.» или «..»"
        elif name |> Seq.exists isInvalidChar then Some $"недопустимый символ в имени «{name}»"
        elif name.EndsWith '.' || name.EndsWith ' ' then Some $"имя «{name}» оканчивается точкой или пробелом"
        elif isReservedName name then Some $"зарезервированное имя «{name}»"
        elif Encoding.UTF8.GetByteCount name > MaxNameBytes then Some "слишком длинное имя"
        else None

    /// Makes any name safe to create: replaces bad characters, renames device names, trims, shortens.
    let sanitizeName (name: string) : string =
        let replaced = String(name.ToCharArray() |> Array.map (fun c -> if isInvalidChar c then '_' else c))
        let trimmed = replaced.TrimEnd('.', ' ')
        let named =
            if trimmed.Length = 0 || trimmed = "." || trimmed = ".." then "_"
            elif isReservedName trimmed then "_" + trimmed
            else trimmed
        truncateUtf8 named

    /// Splits a relative path from another device into safe components, renaming what cannot be created.
    /// "." segments and empty segments disappear, ".." becomes "_". Fails only when nothing is left.
    let sanitizeRelative (path: string) : Result<string list, string> =
        let parts =
            path.Split([| '/'; '\\' |], StringSplitOptions.RemoveEmptyEntries)
            |> Array.filter (fun p -> p <> ".")
            |> Array.map (fun p -> if p = ".." then "_" else sanitizeName p)
            |> List.ofArray
        if parts.IsEmpty then Error $"пустой путь «{path}»" else Ok parts

    /// Strict check of a path inside a shared folder: '/'-separated, no empty, "." or ".." segments,
    /// no character or name that some OS refuses. "" is the folder itself.
    let validateRelative (path: string) : Result<string list, string> =
        if path = "" then
            Ok []
        elif path.Length > 4096 then
            Error "слишком длинный путь"
        else
            let parts = path.Split('/') |> List.ofArray
            match parts |> List.tryPick checkName with
            | Some problem -> Error problem
            | None -> Ok parts

    let private comparison =
        if OperatingSystem.IsLinux() || OperatingSystem.IsAndroid() then StringComparison.Ordinal
        else StringComparison.OrdinalIgnoreCase

    let private withSeparator (p: string) =
        if Path.EndsInDirectorySeparator p then p else p + string Path.DirectorySeparatorChar

    /// True when fullPath is the root itself or lies under it (both must be full paths).
    let isUnder (root: string) (fullPath: string) =
        let root = Path.TrimEndingDirectorySeparator root
        let full = Path.TrimEndingDirectorySeparator fullPath
        String.Equals(root, full, comparison) || full.StartsWith(withSeparator root, comparison)

    let private linkTarget (path: string) : string option =
        let info: FileSystemInfo =
            if Directory.Exists path then DirectoryInfo path else FileInfo path
        if info.Exists && not (isNull info.LinkTarget) then
            match info.ResolveLinkTarget true with
            | null -> Some "" // broken link
            | target -> Some(Path.GetFullPath target.FullName)
        else
            None

    /// The places a path may lead to while staying inside root: the root itself and, when the root is a link, its target.
    let private rootForms (root: string) =
        let full = Path.GetFullPath root
        match linkTarget full with
        | Some target when target <> "" -> [ full; target ]
        | _ -> [ full ]

    /// True when no existing component between root and fullPath is a link leading outside root.
    let private linksStayInside (root: string) (components: string list) =
        let roots = rootForms root
        let rec walk (current: string) (rest: string list) =
            match rest with
            | [] -> true
            | name :: tail ->
                let next = Path.Combine(current, name)
                match linkTarget next with
                | Some target when target = "" || not (roots |> List.exists (fun r -> isUnder r target)) -> false
                | _ -> walk next tail
        walk (Path.GetFullPath root) components

    /// Joins checked components to the root and makes sure the result cannot escape it,
    /// neither lexically nor through symbolic links or junctions on the way.
    let resolveUnder (root: string) (components: string list) : Result<string, string> =
        let rootFull = Path.GetFullPath root
        let full = Path.GetFullPath(Path.Combine(rootFull :: components |> Array.ofList))
        if not (isUnder rootFull full) then Error "путь выходит за пределы папки"
        elif not (linksStayInside rootFull components) then Error "ссылка ведёт за пределы папки"
        else Ok full

    /// True when the entry is a link whose target stays inside root (or is not a link at all).
    let entryStaysInside (root: string) (path: string) =
        match linkTarget path with
        | None -> true
        | Some "" -> false
        | Some target -> rootForms root |> List.exists (fun r -> isUnder r target)

    /// "name.ext", then "name (1).ext", "name (2).ext", … — the first that exists neither as file nor directory
    /// and is not taken by the predicate.
    let uniqueName (directory: string) (name: string) (taken: string -> bool) : string =
        let isFree (n: string) =
            let p = Path.Combine(directory, n)
            not (File.Exists p) && not (Directory.Exists p) && not (taken n)
        if isFree name then
            name
        else
            let ext = Path.GetExtension name |> nonNull
            let stem = name.Substring(0, name.Length - ext.Length)
            let mutable i = 1
            while not (isFree $"{stem} ({i}){ext}") do
                i <- i + 1
            $"{stem} ({i}){ext}"
