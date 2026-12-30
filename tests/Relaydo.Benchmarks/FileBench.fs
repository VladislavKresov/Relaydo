module FileBench
open System
open System.Diagnostics
open System.IO
open System.Security.Cryptography
open System.Threading.Tasks
open Relaydo.Core
open Relaydo.Core.Tests
open Relaydo.Core.Tests.TestNodes

let sha path =
    use f = File.OpenRead path
    Convert.ToHexString(SHA256.HashData f)

let run () =
    task {
        use da = new TestDirectory()
        use db = new TestDirectory()
        use! a = startedApp (new TestApp(da.Path,"FileBench1"))
        use! b = startedApp (new TestApp(db.Path,"FileBench2"))
        let! _ = pairApps a b
        let sent = TaskCompletionSource<TransferInfo>(TaskCreationOptions.RunContinuationsAsynchronously)
        let mutable ongoing = sent
        a.Transfers.Finished.Add(fun info -> ongoing.TrySetResult info |> ignore)
        let measure name count size =
            task {
                let folder = Directory.CreateDirectory(da.File name)
                let buffer = Array.zeroCreate<byte> size
                let rand = Random(size)
                for i = 1 to count do
                    rand.NextBytes(buffer)
                    File.WriteAllBytes(Path.Combine(folder.FullName,$"{i}.bin"),buffer)
                ongoing <- TaskCompletionSource<TransferInfo>(TaskCreationOptions.RunContinuationsAsynchronously)
                GC.Collect()
                let before = GC.GetTotalAllocatedBytes(true)
                let timer = Stopwatch.StartNew()
                let! id = a.Transfers.SendAsync(b.Id,[folder.FullName])
                let! info = ongoing.Task.WaitAsync(TimeSpan.FromSeconds 120.)
                timer.Stop()
                let alloc = GC.GetTotalAllocatedBytes(true) - before
                if info.Id <> id || info.State <> Completed then failwith $"Failed: {info.State}"
                for file in Directory.EnumerateFiles folder.FullName do
                    if sha file <> sha (Path.Combine(b.ReceiveDirectory,name, nonNull(Path.GetFileName file))) then failwith "file differs"
                printfn "%s = %d ms, %.1f MiB/s, %.1f MiB managed" name timer.ElapsedMilliseconds (float info.TotalBytes / 1048576. / timer.Elapsed.TotalSeconds) (float alloc / 1048576.)
            }
        do! measure "warmup" 3 65537
        for n=1 to 3 do
            do! measure $"small{n}" 350 2048
            do! measure $"large{n}" 1 (64 * 1024 * 1024 + 97)
    }
