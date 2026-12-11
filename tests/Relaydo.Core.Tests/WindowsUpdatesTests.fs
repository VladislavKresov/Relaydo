module Relaydo.Core.Tests.WindowsUpdatesTests

open System
open System.IO
open System.IO.Compression
open System.Net
open System.Net.Http
open System.Security.Cryptography
open System.Threading
open System.Threading.Tasks
open Relaydo.Platform.Desktop.Windows
open Xunit

let private version = Version(0, 1, 0)
let private assetName = "Relaydo-0.1.0-win-x64.zip"
let private downloadUrl = $"https://github.com/VladislavKresov/Relaydo/releases/download/v0.1.0/{assetName}"

let private package () =
    use memory = new MemoryStream()
    do
        use zip = new ZipArchive(memory, ZipArchiveMode.Create, true)
        use writer = new StreamWriter(zip.CreateEntry("Relaydo.exe").Open())
        writer.Write("new executable")
    memory.ToArray()

let private client bytes digest url =
    new HttpClient(
        { new HttpMessageHandler() with
            override _.SendAsync(request, _) =
                let response = new HttpResponseMessage(HttpStatusCode.OK)
                response.Content <-
                    if string request.RequestUri = "https://api.github.com/repos/VladislavKresov/Relaydo/releases/latest" then
                        new StringContent(
                            $$"""{"tag_name":"v0.1.0","assets":[{"name":"{{assetName}}","size":{{Array.length bytes}},"digest":"sha256:{{digest}}","browser_download_url":"{{url}}"}]}""")
                        :> HttpContent
                    elif string request.RequestUri = downloadUrl then
                        new ByteArrayContent(bytes)
                    else
                        failwith "Unexpected update request."
                Task.FromResult(response) })

[<Fact>]
let ``a verified update replaces the application`` () =
    task {
        let bytes = package ()
        let digest = Convert.ToHexString(SHA256.HashData(bytes))
        use http = client bytes digest downloadUrl
        let updater = WindowsUpdates(http, Version(0, 0, 9))
        use directory = new TestDirectory()
        let executable = Path.Combine(directory.Path, "Relaydo.exe")
        File.WriteAllText(executable, "old executable")
        let! result = updater.CheckAsync(CancellationToken.None)
        let update = Option.ofObj result |> Option.get
        do! updater.InstallAsync(update, executable, CancellationToken.None)
        Assert.Equal("new executable", File.ReadAllText(executable))
        Assert.Single(Directory.GetFiles(directory.Path)) |> ignore
    }

[<Fact>]
let ``a digest mismatch preserves the installed application`` () =
    task {
        use http = client (package ()) (String('0', 64)) downloadUrl
        let updater = WindowsUpdates(http, Version(0, 0, 9))
        use directory = new TestDirectory()
        let executable = Path.Combine(directory.Path, "Relaydo.exe")
        File.WriteAllText(executable, "old executable")
        let! result = updater.CheckAsync(CancellationToken.None)
        let update = Option.ofObj result |> Option.get
        let! _ = Assert.ThrowsAsync<InvalidDataException>(fun () ->
            updater.InstallAsync(update, executable, CancellationToken.None))
        Assert.Equal("old executable", File.ReadAllText(executable))
        Assert.Single(Directory.GetFiles(directory.Path)) |> ignore
    }

[<Fact>]
let ``the same or an older release is not offered`` () =
    task {
        use http = client (package ()) (String('0', 64)) downloadUrl
        let! same = WindowsUpdates(http, version).CheckAsync(CancellationToken.None)
        let! older = WindowsUpdates(http, Version(0, 2, 0)).CheckAsync(CancellationToken.None)
        Assert.Null(same)
        Assert.Null(older)
    }

[<Fact>]
let ``an asset hosted outside the repository is rejected`` () =
    task {
        use http = client (package ()) (String('0', 64)) "https://example.com/Relaydo.zip"
        let! _ = Assert.ThrowsAsync<InvalidDataException>(fun () ->
            WindowsUpdates(http, Version(0, 0, 9)).CheckAsync(CancellationToken.None) :> Task)
        ()
    }
