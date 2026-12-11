namespace Relaydo.ViewModels

open System
open System.Threading.Tasks
open CommunityToolkit.Mvvm.Input
open Relaydo.Core

/// A paired device in the list.
type PeerItemViewModel(deviceId: string, ping: string -> Task, remove: string -> Task, openDevice: string -> unit) as this =
    inherit ViewModelBase()

    let mutable name = ""
    let mutable platform = ""
    let mutable status = Offline
    let mutable detail = ""
    let mutable pingText = ""
    let mutable unread = 0

    let pingCommand = AsyncRelayCommand(fun () -> ping deviceId)
    let removeCommand = AsyncRelayCommand(fun () -> remove deviceId)
    let openCommand = RelayCommand(fun () -> openDevice deviceId)

    member _.DeviceId = deviceId
    member val ShortId = Format.shortId deviceId

    member _.Name
        with get () = name
        and set v = this.SetProperty(&name, v) |> ignore

    member _.Platform
        with get () = platform
        and set v = this.SetProperty(&platform, v) |> ignore

    member _.Detail
        with get () = detail
        and set v = this.SetProperty(&detail, v) |> ignore

    member _.PingText
        with get () = pingText
        and set v = this.SetProperty(&pingText, v) |> ignore

    member _.Status
        with get () = status
        and set v =
            if status <> v then
                status <- v
                this.Notify(nameof this.Status)
                this.Notify(nameof this.StatusText)
                this.Notify(nameof this.IsOnline)

    member _.IsOnline = status = Online

    member _.StatusText =
        match status with
        | Online -> "в сети"
        | Connecting -> "подключение…"
        | Offline -> "не в сети"
        | Revoked -> "удалило сопряжение"

    /// Unread messages from this device.
    member _.Unread
        with get () = unread
        and set v =
            if unread <> v then
                unread <- v
                this.Notify(nameof this.Unread)
                this.Notify(nameof this.HasUnread)

    member _.HasUnread = unread > 0

    member _.PingCommand = pingCommand
    member _.RemoveCommand = removeCommand
    member _.OpenCommand = openCommand

/// A device heard on the LAN that is not paired yet.
type NearbyItemViewModel(device: DiscoveredDevice, choose: DiscoveredDevice -> unit) =
    inherit ViewModelBase()
    let chooseCommand = RelayCommand(fun () -> choose device)

    member _.DeviceId = device.DeviceId
    member _.Name = device.Name
    member _.Platform = device.Platform
    member _.EndPointText = string device.EndPoint
    member _.PairingOpen = device.PairingOpen
    member _.Hint = if device.PairingOpen then "ждёт спаривания" else "откройте на нём «Показать код»"
    member _.ChooseCommand = chooseCommand
