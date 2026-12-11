module Relaydo.Core.Tests.NetSyncTests

open System
open System.Threading
open Xunit
open NetSync.Diagnostics
open Relaydo.Core

[<Fact>]
let ``loopback self-test passes over TCP and reliable UDP with a pinned identity`` () =
    task {
        use dir = new TestDirectory()
        use identity = DeviceIdentity.LoadOrCreate(FileKeyStore(dir.Path))
        let! result = NetSyncDiagnostics.runLoopbackAsync identity NullNetLogger.Instance CancellationToken.None
        Assert.False(result.Degraded, "UDP should work on loopback")
        Assert.True(result.Total < TimeSpan.FromSeconds 15.0)
    }

[<Fact>]
let ``NetSync version is reported`` () =
    Assert.False(String.IsNullOrWhiteSpace NetSyncDiagnostics.version)
