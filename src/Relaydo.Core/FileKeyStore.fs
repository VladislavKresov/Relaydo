namespace Relaydo.Core

open System
open System.IO
open Relaydo.Platform

/// Secrets as plain files with owner-only permissions on Unix.
/// NOT protected by the OS: used only as a fallback (Linux without a Secret Service, headless boxes) and in tests.
[<Sealed>]
type FileKeyStore(directory: string) =
    let gate = obj ()

    let pathOf (key: string) =
        if String.IsNullOrWhiteSpace key || key |> Seq.exists (fun c -> not (Char.IsAsciiLetterOrDigit c || c = '-' || c = '_' || c = '.')) then
            invalidArg (nameof key) $"Invalid key name: '{key}'"
        Path.Combine(directory, key + ".key")

    let ensureDirectory () =
        let info = Directory.CreateDirectory directory
        if not (OperatingSystem.IsWindows()) then
            info.UnixFileMode <- UnixFileMode.UserRead ||| UnixFileMode.UserWrite ||| UnixFileMode.UserExecute

    member _.Directory = directory

    interface IKeyStore with
        member _.Name = "File (unprotected)"
        member _.IsProtected = false

        member _.Load key =
            let path = pathOf key
            lock gate (fun () -> if File.Exists path then (File.ReadAllBytes path: byte[] | null) else null)

        member _.Save(key, value) =
            let path = pathOf key
            lock gate (fun () ->
                ensureDirectory ()
                let tmp = path + ".tmp"
                if OperatingSystem.IsWindows() then
                    File.WriteAllBytes(tmp, value)
                else
                    // Create with 0600 from the start: the secret is never readable by others, even briefly.
                    let options =
                        FileStreamOptions(
                            Mode = FileMode.Create,
                            Access = FileAccess.Write,
                            UnixCreateMode = (UnixFileMode.UserRead ||| UnixFileMode.UserWrite)
                        )
                    use stream = new FileStream(tmp, options)
                    stream.Write(value, 0, value.Length)
                File.Move(tmp, path, true))

        member _.Delete key =
            let path = pathOf key
            lock gate (fun () -> if File.Exists path then File.Delete path)
