namespace Relaydo.Core

open System
open System.Net.Http
open System.Text.Json.Nodes
open System.Threading

type AndroidUpdate = { Version: string; Download: Uri; Size: int64 }

module AndroidUpdates =
    let private parse (version: string) =
        let parts = version.Split('-', 2)
        match Version.TryParse parts[0] with
        | true, NonNull core when core.Build >= 0 && core.Revision < 0 && core.ToString() = parts[0] ->
            if parts.Length = 1 then Some(core, 3, 0)
            else
                match parts[1].Split('.') with
                | [| stage; count |] ->
                    let rank = match stage with "alpha" -> 0 | "beta" -> 1 | "rc" -> 2 | _ -> -1
                    match Int32.TryParse count with
                    | true, n when n >= 0 && string n = count && rank >= 0 -> Some(core, rank, n)
                    | _ -> None
                | _ -> None
        | _ -> None

    let private repo = "VladislavKresov/Relaydo"

    let private candidate includePrereleases (release: JsonObject) =
        match Json.str release "tag_name" with
        | Some tag when tag.StartsWith("android-", StringComparison.Ordinal) && Json.bool release "draft" = Some false ->
            let version = tag.Substring(8)
            match parse version with
            | Some ((_, stage, _) as key) when includePrereleases || (stage = 3 && Json.bool release "prerelease" = Some false) ->
                let name = $"Relaydo-{version}-android.apk"
                let url = $"https://github.com/{repo}/releases/download/{tag}/{name}"
                Json.array release "assets"
                |> List.tryPick (fun asset ->
                    match Json.int64 asset "size" with
                    | Some size when size > 0L && Json.str asset "name" = Some name &&
                                     Json.str asset "state" = Some "uploaded" &&
                                     Json.str asset "browser_download_url" = Some url ->
                        Some(key, { Version = version; Download = Uri url; Size = size })
                    | _ -> None)
            | _ -> None
        | _ -> None

    let checkAsync (http: HttpClient) (current: string) includePrereleases (ct: CancellationToken) =
        task {
            let mutable best = parse current |> Option.defaultWith (fun () -> invalidArg "current" "Invalid Android version")
            let mutable found = None
            let mutable page = 1
            let mutable more = true
            while more do
                let url = $"https://api.github.com/repos/{repo}/releases?per_page=100&page={page}"
                use request = new HttpRequestMessage(HttpMethod.Get, url)
                request.Headers.UserAgent.ParseAdd($"Relaydo/{current}")
                request.Headers.Accept.ParseAdd("application/vnd.github+json")
                use! response = http.SendAsync(request, ct)
                response.EnsureSuccessStatusCode() |> ignore
                use! stream = response.Content.ReadAsStreamAsync ct
                let! data = JsonNode.ParseAsync(stream, cancellationToken = ct)
                match data with
                | :? JsonArray as releases ->
                    for item in releases do
                        match item with
                        | :? JsonObject as release ->
                            match candidate includePrereleases release with
                            | Some (key, update) when key > best ->
                                best <- key
                                found <- Some update
                            | _ -> ()
                        | _ -> ()
                    page <- page + 1
                    more <- releases.Count = 100
                | _ -> invalidOp "Некорректный ответ GitHub"
            return found
        }
