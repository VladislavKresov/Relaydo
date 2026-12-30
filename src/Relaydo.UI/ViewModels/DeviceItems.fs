namespace Relaydo.ViewModels

open Relaydo
open System
open System.Threading.Tasks
open CommunityToolkit.Mvvm.Input
open Relaydo.Core

/// A paired device in the list.
type PeerItemViewModel(deviceId: string, ping: string -> Task, remove: string -> Task, openDevice: string -> unit) as this =
    inherit ViewModelBase()

    let mutable name = ""
    let mutable platform = ""
    let mutable os = ""
    let mutable pingTime: TimeSpan option = None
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

    member _.DeviceOs
        with get () = os
        and set v = this.SetProperty(&os, v) |> ignore

    member _.Detail
        with get () = detail
        and set v = this.SetProperty(&detail, v) |> ignore

    member _.PingText
        with get () = pingTime |> Option.map Format.milliseconds |> Option.defaultValue (LocalText.error pingText)
        and set v =
            pingTime <- None
            pingText <- v
            this.Notify(nameof this.PingText)

    member internal _.SetPing(elapsed: TimeSpan) =
        pingTime <- Some elapsed
        this.Notify(nameof this.PingText)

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
        | Online -> (Locale.Text("в сети", "online"))
        | Connecting -> (Locale.Text("подключение…", "connecting…"))
        | Offline -> (Locale.Text("не в сети", "offline"))
        | Revoked -> (Locale.Text("удалило сопряжение", "unpaired"))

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
    member _.DeviceOs = device.Platform
    member _.EndPointText = string device.EndPoint
    member _.PairingOpen = device.PairingOpen
    member _.Hint = if device.PairingOpen then (Locale.Text("ждёт спаривания", "waiting to pair")) else (Locale.Text("откройте на нём «Показать код»", "choose “Show code” on that device"))
    member _.ChooseCommand = chooseCommand
