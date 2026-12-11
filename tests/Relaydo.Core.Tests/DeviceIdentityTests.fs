module Relaydo.Core.Tests.DeviceIdentityTests

open Xunit
open Relaydo.Core
open Relaydo.Platform

[<Fact>]
let ``identity is generated once and then reloaded`` () =
    use dir = new TestDirectory()
    let store = FileKeyStore(dir.Path)
    use first = DeviceIdentity.LoadOrCreate store
    use second = DeviceIdentity.LoadOrCreate store
    Assert.True(first.WasCreated)
    Assert.False(second.WasCreated)
    Assert.Equal(first.DeviceId, second.DeviceId)
    Assert.StartsWith("SHA256:", first.DeviceId)

[<Fact>]
let ``an unreadable stored key is replaced`` () =
    use dir = new TestDirectory()
    let store = FileKeyStore(dir.Path) :> IKeyStore
    store.Save(DeviceIdentity.StorageKey, [| 1uy; 2uy |]) // wrong length
    use identity = DeviceIdentity.LoadOrCreate store
    Assert.True(identity.WasCreated)
    Assert.Equal(32, (store.Load DeviceIdentity.StorageKey |> nonNull).Length)

[<Fact>]
let ``different stores give different devices`` () =
    use a = new TestDirectory()
    use b = new TestDirectory()
    use ia = DeviceIdentity.LoadOrCreate(FileKeyStore(a.Path))
    use ib = DeviceIdentity.LoadOrCreate(FileKeyStore(b.Path))
    Assert.NotEqual<string>(ia.DeviceId, ib.DeviceId)
