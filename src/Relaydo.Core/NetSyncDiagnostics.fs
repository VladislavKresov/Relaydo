namespace Relaydo.Core

open System
open System.Diagnostics
open System.Reflection
open System.Threading
open System.Threading.Tasks
open NetSync
open NetSync.Peers
open NetSync.Diagnostics

/// Result of the loopback self-test.
type NetSyncSelfTestResult =
    { /// Time from ConnectAsync to both echoes received.
      Total: TimeSpan
      /// Round trip of the TCP-channel echo after the connection opened.
      TcpRoundTrip: TimeSpan
      /// Round trip of the reliable-UDP-channel echo after the connection opened.
      UdpRoundTrip: TimeSpan
      /// True when UDP was unavailable and the UDP channel rode TCP.
      Degraded: bool }

/// Checks that NetSync works on the current platform: an encrypted, identity-pinned connection
/// over loopback with one TCP channel and one reliable UDP channel.
/// Note: NetServer binds to all interfaces, so on desktops the OS firewall may ask once.
module NetSyncDiagnostics =

    /// NetSync package/assembly version, e.g. "2.0.0-rc.6+19be9c3…".
    let version =
        let asm = typeof<NetServer>.Assembly
        match asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>() with
        | null -> string (asm.GetName().Version)
        | attr -> attr.InformationalVersion

    let private config (logger: INetLogger) =
        let c = NetConfig(EventDelivery = EventDelivery.Immediate, AppId = "relaydo.selftest", AppProtocolVersion = 1us, Logger = logger)
        c.Channels[0uy] <- ChannelConfig(TransportType.Tcp, encryption = true)
        c.Channels[1uy] <- ChannelConfig(TransportType.Udp, ReliabilityMode.ReliableOrdered, encryption = true)
        c

    let runLoopbackAsync (identity: DeviceIdentity) (logger: INetLogger) (ct: CancellationToken) : Task<NetSyncSelfTestResult> =
        task {
            let serverConfig = config logger
            serverConfig.Encryption <- EncryptionConfig(Mode = KeyExchangeMode.Ecdh, ServerIdentity = identity.NetIdentity)

            let clientConfig = config logger
            clientConfig.Encryption <- EncryptionConfig(Mode = KeyExchangeMode.Ecdh)
            clientConfig.Encryption.TrustedServerKeys.Add identity.PublicKey

            use server = new NetServer(serverConfig)
            server.add_DataReceived (fun connection channel data -> connection.SendAsync(channel, data).AsTask() |> ignore)
            let! port = server.StartAsync(0, ct)

            use client = new NetClient(clientConfig)
            let echoes = Collections.Concurrent.ConcurrentDictionary<byte, TaskCompletionSource<byte[]>>()
            let echoOf channel = echoes.GetOrAdd(channel, fun _ -> TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously))
            client.add_DataReceived (fun channel data -> (echoOf channel).TrySetResult(Array.copy data) |> ignore)

            use timeout = CancellationTokenSource.CreateLinkedTokenSource ct
            timeout.CancelAfter(TimeSpan.FromSeconds 15.0)

            let total = Stopwatch.StartNew()
            do! client.ConnectAsync("127.0.0.1", port, timeout.Token)

            let roundTrip (channel: byte) =
                task {
                    let payload = Text.Encoding.UTF8.GetBytes($"relaydo-selftest-{channel}")
                    let sw = Stopwatch.StartNew()
                    do! client.SendAsync(channel, ReadOnlyMemory payload, timeout.Token)
                    let! reply = (echoOf channel).Task.WaitAsync(timeout.Token)
                    if reply <> payload then failwith $"Channel {channel}: echo differs from what was sent"
                    return sw.Elapsed
                }

            let! tcp = roundTrip 0uy
            let! udp = roundTrip 1uy
            total.Stop()
            let degraded = client.IsDegraded
            client.Disconnect()
            do! server.StopAsync()

            return
                { Total = total.Elapsed
                  TcpRoundTrip = tcp
                  UdpRoundTrip = udp
                  Degraded = degraded }
        }
