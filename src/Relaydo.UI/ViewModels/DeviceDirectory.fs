namespace Relaydo.ViewModels

open System
open System.Threading.Tasks
open CommunityToolkit.Mvvm.Input
open Microsoft.Extensions.Logging
open Relaydo
open Relaydo.Core

/// One row per identity, even when both LAN pairing and several relays are available.
type AvailableDeviceViewModel internal
    (id: string, direct: DiscoveredDevice option, routes: RelayedDevice list,
     choose: DiscoveredDevice -> unit, request: RelayedDevice -> Task) as this =
    inherit ViewModelBase()

    let mutable routeIndex = 0
    let route () = routes |> List.tryItem routeIndex
    let chooseCode = RelayCommand(fun () -> direct |> Option.iter choose)
    let pair = AsyncRelayCommand(fun () ->
        match route () with
        | Some device -> request device
        | None -> Task.CompletedTask)

    member _.DeviceId = id
    member _.SelectedRoute = route ()
    member _.Name = match direct with Some d -> d.Name | None -> routes.Head.Name
    member _.DeviceOs = match direct with Some d -> d.Platform | None -> routes.Head.Platform
    member _.Detail = $"{this.DeviceOs} · {Format.shortId id}"
    member _.HasDirect = direct.IsSome
    member _.HasRoutes = not routes.IsEmpty
    member _.HasAlternatives = routes.Length > 1
    member _.Origin =
        match route () with
        | Some via -> Locale.Text($"Через «{via.ViaName}»", $"Via “{via.ViaName}”")
        | None -> Locale.Text("В локальной сети", "On your local network")
    member _.RouteNames =
        routes |> List.map (fun d ->
            let name = $"{d.ViaName} · {Format.shortId d.ViaDeviceId}"
            Locale.Text($"Через {name}", $"Via {name}"))
    member _.RouteIndex
        with get () = routeIndex
        and set value =
            if value >= 0 && value < routes.Length && this.SetProperty(&routeIndex, value) then
                this.Notify(nameof this.SelectedRoute)
                this.Notify(nameof this.Origin)
    member _.ChooseCommand = chooseCode
    member _.RequestCommand = pair
    member internal _.Matches(local, paths) = direct = local && routes = paths

/// Merge announcements with the permitted directory only while Devices is visible.
/// Re-rendering a chat or a transfer must not trigger more network requests.
type internal DeviceDirectory
    (runtime: AppRuntime option, choose, request, changed: unit -> unit) =
    let mutable available: AvailableDeviceViewModel list = []
    let mutable nearby: NearbyItemViewModel list = []
    let mutable local: DiscoveredDevice list = []
    let mutable routes: RelayedDevice list = []
    let mutable sources = Map.empty<string,int64>
    let mutable fetching = false
    let mutable pending = false
    let mutable active = false

    let candidates (n: Node) =
        n.Sessions
        |> List.choose (fun session ->
            if not session.IsClosed && not session.IsRelayed &&
               (session.PeerInfo |> Option.exists (fun info -> List.contains "relay-directory/1" info.Capabilities))
            then Some(session.PeerDeviceId, session.Id)
            else None)
        |> Map.ofList

    let merge (n: Node) =
        let known = n.Peers.All |> List.filter (fun p -> not p.RevokedByPeer) |> List.map _.DeviceId |> Set.ofList
        // LastSeen changes on every datagram. It does not change the row.
        let discovered =
            n.Discovered
            |> List.filter (fun d -> not (known.Contains d.DeviceId))
            |> List.map (fun d -> { d with LastSeen = DateTimeOffset.MinValue })
        let paths = routes |> List.filter (fun d -> not (known.Contains d.DeviceId))
        let directChanged = discovered <> local
        if directChanged then
            local <- discovered
            nearby <- local |> List.map (fun d -> NearbyItemViewModel(d,choose))
        let lan = local |> List.map (fun d -> d.DeviceId,d) |> Map.ofList
        let via = paths |> List.groupBy _.DeviceId |> Map.ofList
        let previous = available |> List.map (fun d -> d.DeviceId,d) |> Map.ofList
        let next =
            List.append (local |> List.map _.DeviceId) (paths |> List.map _.DeviceId)
            |> List.distinct
            |> List.map (fun id ->
                let direct = lan.TryFind id
                let alternatives = via.TryFind id |> Option.defaultValue []
                match previous.TryFind id with
                | Some row when row.Matches(direct,alternatives) -> row
                | previousRow ->
                    let row = AvailableDeviceViewModel(id,direct,alternatives,choose,request)
                    previousRow
                    |> Option.bind _.SelectedRoute
                    |> Option.bind (fun selected -> alternatives |> List.tryFindIndex (fun d -> d.ViaDeviceId = selected.ViaDeviceId))
                    |> Option.iter (fun i -> row.RouteIndex <- i)
                    row)
        if directChanged || next <> available then
            available <- next
            changed ()

    let rec poll (rt: AppRuntime) =
        let n = rt.Node
        if active && not sources.IsEmpty then
            if fetching then pending <- true
            else
                fetching <- true
                let snapshot = sources
                task {
                    try
                        try
                            let! result = n.ListRelayedDevicesAsync()
                            // A connection can be replaced during a query. Do not publish
                            // the previous connection's directory under the new session.
                            let current = candidates n
                            routes <- result |> List.filter (fun d ->
                                snapshot.ContainsKey d.ViaDeviceId &&
                                snapshot.TryFind d.ViaDeviceId = current.TryFind d.ViaDeviceId)
                            merge n
                        with ex ->
                            (rt.CreateLogger "Relaydo.UI").LogDebug(ex, "Device discovery failed")
                    finally
                        fetching <- false
                        if pending then
                            pending <- false
                            poll rt
                } |> ignore

    member _.Nearby = nearby
    member _.Available = available
    member _.Sync(visible, force) =
        active <- visible
        runtime |> Option.iter (fun rt ->
            let current = if rt.Plugins.IsActive "relay" then candidates rt.Node else Map.empty
            let different = current <> sources
            if different then
                routes <- routes |> List.filter (fun d ->
                    current.ContainsKey d.ViaDeviceId &&
                    sources.TryFind d.ViaDeviceId = current.TryFind d.ViaDeviceId)
                sources <- current
            merge rt.Node
            if different || force then poll rt)

    member _.RefreshLanguage() =
        for row in available do
            row.Notify(nameof row.Origin)
            row.Notify(nameof row.RouteNames)
        for row in nearby do row.Notify(nameof row.Hint)
