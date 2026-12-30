namespace Relaydo.ViewModels

open System
open System.Threading.Tasks
open CommunityToolkit.Mvvm.Input
open Relaydo
open Relaydo.Core

/// An app is an action with a validated UI. A host without a grant never sends
/// the action's descriptor. Opening this page must not run a plugin or ask for access.
type AppGroupViewModel internal (rt: AppRuntime, session: Session option, openDevice: string -> unit) as this =
    inherit ViewModelBase()

    let id = session |> Option.map _.PeerDeviceId |> Option.defaultValue rt.Node.DeviceId
    let openHost = RelayCommand(fun () -> openDevice id)
    let mutable loading = false
    let mutable failed = false
    let mutable apps: RemoteActionViewModel list = []

    let setApps descriptors =
        apps <-
            [ for descriptor in descriptors do
                if ExtensionLayout.tryRead descriptor |> Option.isSome then
                    match apps |> List.tryFind (fun a -> a.Descriptor = descriptor) with
                    | Some previous -> yield previous
                    | None ->
                        let app = RemoteActionViewModel(rt.Automations,id,descriptor,descriptors)
                        if app.HasLayout then yield app ]
        this.Notify(nameof this.Apps)

    do if session.IsNone then setApps rt.Extensions.Actions

    member _.IsRemote = session.IsSome
    member _.Apps = apps
    member _.OpenDeviceCommand = openHost
    member _.Name =
        match session with
        | None -> Locale.Text("На этом устройстве", "On this device")
        | Some s -> s.PeerInfo |> Option.map _.DeviceName |> Option.defaultValue (Format.shortId id)
    member _.Subtitle =
        match session with
        | None -> rt.DeviceName
        | Some s ->
            let platform = s.PeerInfo |> Option.map _.Platform |> Option.defaultValue ""
            $"{platform} · {Format.shortId id}"
    member _.Status =
        if loading then Locale.Text("Проверяем доступные приложения…", "Checking available apps…")
        elif failed then Locale.Text("Не удалось получить приложения. Обновите список.", "Could not load apps. Refresh to try again.")
        elif apps.IsEmpty then Locale.Text("Нет доступных приложений. Запросить доступ можно в карточке устройства.", "No apps available. Open the device to request access.")
        else ""

    member internal _.Session = session
    member internal _.RefreshLabels() =
        this.Notify(nameof this.Name)
        this.Notify(nameof this.Subtitle)
        this.Notify(nameof this.Status)
        for app in apps do app.RefreshLanguage()

    member internal _.Reload() =
        if session.IsSome && not loading then
            loading <- true
            this.Notify(nameof this.Status)
            task {
                try
                    let! descriptors = rt.Extensions.ListAsync id
                    if rt.Node.TryGetSession id = session then
                        setApps descriptors
                        failed <- false
                with _ ->
                    setApps []
                    failed <- true
                loading <- false
                this.Notify(nameof this.Status)
            } |> ignore

type ApplicationsViewModel internal (runtime: AppRuntime option, openDevice) as this =
    inherit ViewModelBase()

    let local =
        runtime |> Option.bind (fun rt ->
            let group = AppGroupViewModel(rt,None,openDevice)
            if group.Apps.IsEmpty then None else Some group)
    let mutable groups = Option.toList local
    let reload = RelayCommand(fun () -> this.Sync(true))

    member _.Groups = groups
    member _.IsEmpty = groups.IsEmpty
    member _.ReloadCommand = reload

    /// A reconnect gets a fresh group. A late reply to an old request can
    /// update only its detached group, never the replacement session.
    member internal _.Sync(force: bool) =
        runtime |> Option.iter (fun rt ->
            let hosts =
                rt.Node.Sessions
                |> List.filter (fun s ->
                    not s.IsClosed &&
                    (s.PeerInfo |> Option.exists (fun info -> List.contains "extensions/1" info.Capabilities)))
                |> List.sortBy (fun s -> s.PeerInfo |> Option.map _.DeviceName, s.PeerDeviceId)
            let remote =
                hosts |> List.map (fun session ->
                    match groups |> List.tryFind (fun group -> group.Session = Some session) with
                    | Some group ->
                        if force then group.Reload()
                        group
                    | None ->
                        let group = AppGroupViewModel(rt,Some session,openDevice)
                        group.Reload()
                        group)
            let next = Option.toList local @ remote
            if groups <> next then
                groups <- next
                this.Notify(nameof this.Groups)
                this.Notify(nameof this.IsEmpty)
            for group in groups do
                group.Notify(nameof group.Name)
                group.Notify(nameof group.Subtitle))

    member internal _.RefreshLanguage() =
        for group in groups do group.RefreshLabels()

    member internal _.TryGetHost(action: RemoteActionViewModel) =
        groups |> List.tryPick (fun group ->
            if not (List.contains action group.Apps) then None
            else
                match group.Session, runtime with
                | None, _ -> Some group.Name
                | Some s, Some rt when rt.Node.TryGetSession s.PeerDeviceId = Some s -> Some group.Name
                | _ -> None)