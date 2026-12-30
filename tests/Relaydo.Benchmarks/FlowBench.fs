module FlowBench
open System
open System.Collections.Concurrent
open System.Diagnostics
open System.Threading
open System.Threading.Tasks
open System.Buffers.Binary
open Relaydo.Core
open Relaydo.Protocol
open Relaydo.Core.Tests
open Relaydo.Core.Tests.TestNodes

let run () =
    task {
        use da = new TestDirectory()
        use db = new TestDirectory()
        use dc = new TestDirectory()
        use dr = new TestDirectory()
        use host = new TestNode(da.Path,"Host")
        use direct = new TestNode(db.Path,"Direct")
        use via = new TestNode(dc.Path,"Via")
        use relay = new TestNode(dr.Path,"Relay")
        let sharing = RemoteDesktopService(host.Node)
        let viewers = [| RemoteDesktopService(direct.Node); RemoteDesktopService(via.Node) |]
        // Synthetic Annex B header plus a sequence counter, not real screen data.
        // This measures RPC transport separately from capture, decoding and UI.
        let payload = Array.zeroCreate<byte> (28*1024)
        Random(931).NextBytes payload
        for i=0 to payload.Length-1 do if payload[i]=0uy then payload[i] <- 61uy
        let header = [|0uy;0uy;0uy;1uy;103uy;8uy;0uy;0uy;1uy;104uy;9uy;0uy;0uy;1uy;101uy;7uy|]
        Array.Copy(header,payload,header.Length)
        let stamps = ConcurrentDictionary<int,int64>()
        let mutable opened,closed,captured = 0,0,0
        let noJpeg () : byte[] = failwith "Unexpected JPEG"
        sharing.SetFullHD((fun () ->
            Interlocked.Increment(&opened) |> ignore
            { new IDesktopEncoder with
                member _.Width = 1920
                member _.Height = 1080
                member _.Capture() =
                    let serial = Interlocked.Increment(&captured)
                    stamps[serial] <- Stopwatch.GetTimestamp()
                    BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(16),serial)
                    payload
                member _.Dispose() = Interlocked.Increment(&closed) |> ignore }), noJpeg)
        sharing.EnableSharing((fun s -> if not (s.Approve()) then failwith "approval"), noJpeg)
        for viewer in viewers do
            viewer.SetDecoder(fun w h ->
                let buffer = Array.zeroCreate<byte> (w*h*4)
                {new IDesktopDecoder with
                    member _.Decode bytes =
                        if bytes.Length <> payload.Length then failwith "Invalid frame"
                        Array.Copy(bytes,16,buffer,0,4)
                        buffer
                    member _.Dispose() = () })
        do! host.StartAsync()
        do! direct.StartAsync()
        do! via.StartAsync()
        do! relay.StartAsync()
        let! _ = pairByCode host direct
        let! _ = pairByCode relay host
        let! _ = pairByCode relay via
        relay.Node.SetPermissions(via.Id, Permission.defaults ||| Permission.Relay)
        let link = (host.Node.OpenPairingOffer()).Link |> PairingLink.tryParse |> Result.defaultWith failwith
        let! _ = via.Node.PairWithLinkAsync(PairingLink.toUri { link with EndPoints = [relay.EndPoint] })
        for viewer in [|direct;via|] do
            host.Node.SetPermissions(viewer.Id, Permission.defaults ||| Permission.RemoteView)
            let session = (viewer.Node.TryGetSession host.Id).Value
            printfn "relayed=%b capabilities=%A" session.IsRelayed (session.PeerInfo.Value.Capabilities |> List.filter(fun f->f.StartsWith("desktop")))
        if not (via.Node.TryGetSession host.Id).Value.IsRelayed then failwith "Not relayed"
        let results = Array.init 2 (fun _ -> ResizeArray<int*int64>())
        let ready = Array.init 2 (fun _ -> TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously))
        use cancel = new CancellationTokenSource(TimeSpan.FromSeconds 12.)
        let watch idx (viewer: RemoteDesktopService) =
            let show (frame: DesktopFrame) =
                if not frame.Video || frame.Width <> 1920 then failwith "Invalid video"
                let serial = BinaryPrimitives.ReadInt32LittleEndian(frame.Bytes.AsSpan())
                results[idx].Add(serial,Stopwatch.GetTimestamp())
                ready[idx].TrySetResult() |> ignore
                Task.CompletedTask
            task {
                try do! viewer.ConnectAsync(host.Id,false,true,ignore,show,cancel.Token)
                with :? OperationCanceledException when cancel.IsCancellationRequested -> ()
            }
        let running = viewers |> Array.mapi watch
        let started = Task.WhenAll(ready |> Array.map _.Task)
        let! _ = Task.WhenAny(Array.append (running |> Array.map (fun v -> v :> Task)) [|started|])
        if not started.IsCompletedSuccessfully then
            for t in running do
                if t.IsCompleted then do! t
            failwith "Stopped before both ready"
        do! Task.Delay 700
        let first = Stopwatch.GetTimestamp()
        do! Task.Delay 2600
        let ending = Stopwatch.GetTimestamp()
        let seconds = float (ending-first)/float Stopwatch.Frequency
        cancel.Cancel()
        do! (Task.WhenAll(running |> Array.map (fun v -> v :> Task)))
        let window t = t >= first && t < ending
        let numbers = results |> Array.map(fun r -> r |> Seq.filter(snd >> window) |> Array.ofSeq)
        for i=0 to 1 do
            let frames = numbers[i]
            if frames.Length = 0 then failwith "No frames received"
            let delays = frames |> Array.map(fun (id,t) -> 1000.*float (t-stamps[id])/float Stopwatch.Frequency) |> Array.sort
            let skips = frames |> Array.pairwise |> Array.sumBy(fun ((a,_),(b,_)) -> if b <= a then failwith "stale frame" else b-a-1)
            printfn "viewer%d frames=%d fps=%.2f skips=%d p50=%.3f ms p95=%.3f ms max=%.3f ms rate=%.3f Mbit/s" i frames.Length (float frames.Length / seconds) skips delays[delays.Length/2] delays[delays.Length*95/100] (Array.last delays) (float frames.Length * float payload.Length * 8. / seconds / 1e6)
        let ids i = numbers[i] |> Seq.map fst |> Set.ofSeq
        let production = stamps.Values |> Seq.filter window |> Seq.length
        do! sharing.StopAsync()
        for v in viewers do do! v.StopAsync()
        do! waitUntil "encoder disposed" (TimeSpan.FromSeconds 2.) (fun () -> opened = closed)
        printfn "duration=%.3f s opens=%d closes=%d captured=%d shared=%d stillRelayed=%b" seconds opened closed production (Set.intersect (ids 0) (ids 1)).Count (via.Node.TryGetSession host.Id).Value.IsRelayed
        if (Set.intersect (ids 0) (ids 1)).IsEmpty then failwith "No shared frames"
        if not (via.Node.TryGetSession host.Id).Value.IsRelayed then failwith "Relay disconnected"
        if opened <> 1 then failwith "unexpected number of encoders"
    }
