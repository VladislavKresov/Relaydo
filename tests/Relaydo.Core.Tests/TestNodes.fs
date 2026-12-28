module Relaydo.Core.Tests.TestNodes

open System
open System.Diagnostics
open System.IO
open System.Net
open System.Net.Sockets
open System.Threading.Tasks
open Microsoft.Extensions.Logging.Abstractions
open Xunit
open NetSync.Transports.Simulation
open Microsoft.Extensions.Logging
open Relaydo.Core

/// Silent by default; set RELAYDO_TEST_LOG to a directory to get debug logs of every test node there.
let testLoggerFactory: ILoggerFactory =
    match Environment.GetEnvironmentVariable "RELAYDO_TEST_LOG" with
    | null
    | "" -> NullLoggerFactory.Instance
    | dir ->
        LoggerFactory.Create(fun b ->
            b.SetMinimumLevel LogLevel.Debug |> ignore
            b.AddProvider(new FileLoggerProvider(dir, LogLevel.Debug, 1)) |> ignore)

/// A node with its own data directory. Disposing the node keeps the directory, so a new TestNode
/// on the same directory is the same device restarting.
type TestNode(dir: string, name: string, ?port: int, ?simulation: NetworkSimulation) =
    let store = FileKeyStore(Path.Combine(dir, "keys"))
    let identity = DeviceIdentity.LoadOrCreate store
    let peers = PeerStore(Path.Combine(dir, "peers.json"), store)
    let options =
        NodeOptions(
            ListenPort = defaultArg port 0,
            EnableDiscovery = false,
            ReconnectInterval = TimeSpan.FromMilliseconds 200.0,
            MaxReconnectDelay = TimeSpan.FromSeconds 1.0,
            ConnectTimeout = TimeSpan.FromSeconds 3.0,
            RpcTimeout = TimeSpan.FromSeconds 5.0,
            AdvertisedAddresses = Some [ IPAddress.Loopback ]
        )
    do
        match simulation with
        | Some sim -> options.Simulation <- sim
        | None -> ()
    let mutable displayName = name
    let node = new Node(identity, (fun () -> displayName), "Test", peers, testLoggerFactory, options)

    do node.EnableRelay()

    member _.Node = node
    member _.Rename(value) =
        displayName <- value
        node.RefreshDeviceName()
    member _.Id = identity.DeviceId
    member _.Dir = dir
    member _.EndPoint = IPEndPoint(IPAddress.Loopback, node.ListenPort)
    member _.StartAsync() = node.StartAsync()

    interface IAsyncDisposable with
        member _.DisposeAsync() = node.DisposeAsync()

let waitUntil (what: string) (timeout: TimeSpan) (condition: unit -> bool) =
    task {
        let timer = Stopwatch.StartNew()
        let mutable satisfied = condition ()
        while not satisfied && timer.Elapsed < timeout do
            do! Task.Delay 50
            satisfied <- condition ()
        Assert.True(satisfied, $"Timed out waiting for: {what}")
    }

let started (node: TestNode) =
    task {
        do! node.StartAsync()
        return node
    }

let pairByCode (a: TestNode) (b: TestNode) =
    task {
        let offer = a.Node.OpenPairingOffer()
        let! record = b.Node.PairWithCodeAsync(a.EndPoint, offer.Code)
        do! waitUntil "both online" (TimeSpan.FromSeconds 5.0) (fun () ->
            a.Node.Status b.Id = Online && b.Node.Status a.Id = Online)
        return record
    }

let freePort () =
    let l = new TcpListener(IPAddress.Loopback, 0)
    l.Start()
    let port = (l.LocalEndpoint :?> IPEndPoint).Port
    l.Stop()
    port


/// A node with chat, shared folders and transfers, like the app wires them. Received files go to Dir/Downloads.
type TestApp(dir: string, name: string, ?simulation: NetworkSimulation, ?enableSharedFolders: bool) =
    let node = new TestNode(dir, name, ?simulation = simulation)
    let chat = ChatService(node.Node, Path.Combine(dir, "chat"), testLoggerFactory)
    let folders = SharedFolderStore(Path.Combine(dir, "shared-folders.json"))
    let receive = Path.Combine(dir, "Downloads")
    let activeFolders = if defaultArg enableSharedFolders true then Some folders else None
    let transfers = TransferService(node.Node, activeFolders, dir, (fun () -> receive), testLoggerFactory)

    member _.TestNode = node
    member _.Node = node.Node
    member _.Id = node.Id
    member _.Dir = dir
    member _.EndPoint = node.EndPoint
    member _.Chat = chat
    member _.Folders = folders
    member _.Transfers = transfers
    member _.ReceiveDirectory = receive
    member _.StartAsync() = node.StartAsync()

    /// Like the app on exit: transfers close their files, then the node goes.
    interface IAsyncDisposable with
        member _.DisposeAsync() =
            ValueTask(
                task {
                    do! transfers.StopAsync()
                    do! (node :> IAsyncDisposable).DisposeAsync()
                }
            )

let startedApp (app: TestApp) =
    task {
        do! app.StartAsync()
        return app
    }

let pairApps (a: TestApp) (b: TestApp) = pairByCode a.TestNode b.TestNode
