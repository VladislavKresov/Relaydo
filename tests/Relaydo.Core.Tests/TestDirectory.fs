namespace Relaydo.Core.Tests

open System
open System.IO

/// A fresh temporary directory, deleted on Dispose.
type TestDirectory() =
    let path = Path.Combine(Path.GetTempPath(), "relaydo-tests", Guid.NewGuid().ToString("N"))
    do Directory.CreateDirectory path |> ignore

    member _.Path = path
    member _.File(name: string) = Path.Combine(path, name)

    interface IDisposable with
        member _.Dispose() =
            try Directory.Delete(path, true) with _ -> ()
