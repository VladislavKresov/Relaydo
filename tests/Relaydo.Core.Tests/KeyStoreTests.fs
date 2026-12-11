module Relaydo.Core.Tests.KeyStoreTests

open System
open System.IO
open Xunit
open Relaydo.Core
open Relaydo.Platform
open Relaydo.Platform.Desktop.Windows
open Relaydo.Platform.Desktop.MacOS

/// The contract every IKeyStore must satisfy.
let private exerciseContract (store: IKeyStore) =
    let key = $"test-{Guid.NewGuid():N}"
    try
        Assert.Null(store.Load key)
        store.Save(key, [| 1uy; 2uy; 3uy |])
        Assert.Equal<byte[]>([| 1uy; 2uy; 3uy |], store.Load key |> nonNull)
        store.Save(key, [| 9uy |]) // replace
        Assert.Equal<byte[]>([| 9uy |], store.Load key |> nonNull)
        store.Delete key
        Assert.Null(store.Load key)
        store.Delete key // deleting an absent key is fine
        Assert.Throws<ArgumentException>(fun () -> store.Save("../escape", [| 0uy |])) |> ignore
    finally
        store.Delete key

[<Fact>]
let ``file key store satisfies the contract`` () =
    use dir = new TestDirectory()
    exerciseContract (FileKeyStore(dir.Path))

[<Fact>]
let ``file key store files are owner-only on Unix`` () =
    if not (OperatingSystem.IsWindows()) then
        use dir = new TestDirectory()
        let keys = Path.Combine(dir.Path, "keys")
        (FileKeyStore(keys) :> IKeyStore).Save("k", [| 1uy |])
        let mode = File.GetUnixFileMode(Path.Combine(keys, "k.key"))
        Assert.Equal(UnixFileMode.UserRead ||| UnixFileMode.UserWrite, mode)

[<Fact>]
let ``DPAPI key store satisfies the contract and encrypts on disk`` () =
    if OperatingSystem.IsWindows() then
        use dir = new TestDirectory()
        let store = DpapiKeyStore(dir.Path)
        exerciseContract store
        let secret = Text.Encoding.ASCII.GetBytes "plain-secret-value"
        (store :> IKeyStore).Save("k", secret)
        let onDisk = File.ReadAllBytes(Path.Combine(dir.Path, "k.dpapi"))
        Assert.True(onDisk.AsSpan().IndexOf(secret.AsSpan()) < 0, "secret must not be stored in plain text")

/// Touches the real login keychain, so it runs only where asked (CI on macOS sets RELAYDO_TEST_KEYCHAIN=1).
[<Fact>]
let ``macOS keychain key store satisfies the contract`` () =
    if OperatingSystem.IsMacOS() && Environment.GetEnvironmentVariable "RELAYDO_TEST_KEYCHAIN" = "1" then
        exerciseContract (KeychainKeyStore())
