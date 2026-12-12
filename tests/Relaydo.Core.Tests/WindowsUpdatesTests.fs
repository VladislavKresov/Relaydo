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

[<Fact>]
let ``the opt-in channel picks the newest compatible published version by precedence`` () =
    task {
        let asset tag draft prerelease =
            let name = $"Relaydo-{tag}-win-x64.zip"
            let download = $"https://github.com/VladislavKresov/Relaydo/releases/download/v{tag}/{name}"
            let digest = String('a', 64)
            $$"""{"tag_name":"v{{tag}}","draft":{{draft}},"prerelease":{{prerelease}},"assets":[{"name":"{{name}}","size":1000,"digest":"sha256:{{digest}}","browser_download_url":"{{download}}"}]}"""
        let stable = asset "0.2.0" "false" "false"
        let releases =
            [ asset "0.3.0-rc.2" "false" "true"
              asset "0.3.0-rc.10" "false" "true"
              asset "0.3.0-beta.30" "false" "true"
              asset "0.4.0-rc.1" "true" "true"
              stable ]
        use http = new HttpClient(
            { new HttpMessageHandler() with
                override _.SendAsync(request, _) =
                    let url = string request.RequestUri
                    let body =
                        if url.EndsWith("/releases/latest") then stable
                        elif url.EndsWith("/releases?per_page=100&page=1") then "[" + String.concat "," releases + "]"
                        else failwith "Unexpected release endpoint."
                    Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK, Content = new StringContent(body))) })
        let updater = WindowsUpdates(http, "0.1.1")
        let! regular = updater.CheckAsync(CancellationToken.None)
        Assert.Equal("0.2.0", (Option.ofObj regular |> Option.get).Version)
        let! preview = updater.CheckAsync(true, CancellationToken.None)
        Assert.Equal("0.3.0-rc.10", (Option.ofObj preview |> Option.get).Version)
        let! noDowngrade = WindowsUpdates(http, "0.3.0-rc.10+commit").CheckAsync(true, CancellationToken.None)
        Assert.Null noDowngrade
        let! promotion = WindowsUpdates(http, "0.2.0-rc.10").CheckAsync(CancellationToken.None)
        Assert.Equal("0.2.0", (Option.ofObj promotion |> Option.get).Version)
    }
