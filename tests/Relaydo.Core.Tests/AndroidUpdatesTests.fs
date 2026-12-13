module Relaydo.Core.Tests.AndroidUpdatesTests

open System.Net
open System.Net.Http
open System.Threading
open System.Threading.Tasks
open Relaydo.Core
open Xunit

let private entry version prerelease =
    let tag = $"android-{version}"
    let name = $"Relaydo-{version}-android.apk"
    let url = $"https://github.com/VladislavKresov/Relaydo/releases/download/{tag}/{name}"
    let flag = if prerelease then "true" else "false"
    $$"""{"tag_name":"{{tag}}","draft":false,"prerelease":{{flag}},"assets":[{"name":"{{name}}","state":"uploaded","size":1000,"browser_download_url":"{{url}}"}]}"""

let private check pages current preview =
    task {
        use http = new HttpClient(
            { new HttpMessageHandler() with
                override _.SendAsync(request, _) =
                    let index = request.RequestUri |> nonNull |> fun uri -> int (uri.Query.Split('=') |> Array.last) - 1
                    let entries = List.item index pages |> String.concat ","
                    let response = new HttpResponseMessage(HttpStatusCode.OK)
                    response.Content <- new StringContent("[" + entries + "]")
                    Task.FromResult response })
        return! AndroidUpdates.checkAsync http current preview CancellationToken.None
    }

[<Fact>]
let ``Android channel orders prereleases numerically and promotes stable builds`` () =
    task {
        let pages = [[entry "0.3.0-alpha.10" true; entry "0.3.0-alpha.9" true; entry "0.2.1" false]]
        let! newer = check pages "0.3.0-alpha.4" true
        Assert.Equal("0.3.0-alpha.10", newer.Value.Version)
        let! stable = check pages "0.3.0-alpha.4" false
        Assert.True(stable.IsNone)
        let! promoted = check [[entry "0.3.0" false]] "0.3.0-rc.2" false
        Assert.Equal("0.3.0", promoted.Value.Version)
        let! same = check pages "0.3.0-alpha.10" true
        Assert.True(same.IsNone)
    }

[<Fact>]
let ``Android check ignores drafts foreign URLs incomplete packages and Windows releases`` () =
    task {
        let e = entry "0.4.0" false
        let bad =
            [ e.Replace("github.com", "example.org")
              e.Replace("android-0.4.0", "v0.4.0")
              e.Replace("uploaded", "starter")
              e.Replace("android.apk", "win-x64.zip")
              e.Replace("false", "true")
              entry "0.4.0-rc.03" true ]
        let! result = check [bad] "0.3.0" true
        Assert.True(result.IsNone)
        let! hidden = check [[entry "0.4.0" true; entry "0.5.0-alpha.1" false]] "0.3.0" false
        Assert.True(hidden.IsNone)
    }

[<Fact>]
let ``Android check follows the next page of mixed releases`` () =
    task {
        let! result = check [List.replicate 100 "{}"; [entry "0.4.0" false]] "0.3.0" false
        Assert.Equal("0.4.0", result.Value.Version)
    }
