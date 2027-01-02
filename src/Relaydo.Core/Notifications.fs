namespace Relaydo.Core

open System
open System.Threading.Tasks

type NotificationKind =
    | Message = 0
    | Pairing = 1
    | Access = 2
    | Desktop = 3

/// No message text, codes, invitation tokens or approval actions leave the app.
type AppNotification =
    { Id: string
      Kind: NotificationKind
      DeviceId: string
      Name: string
      AutoApproved: bool
      Ended: Task | null }

/// Process lifetime. Subscribe before starting the node, including in background mode.
type AppNotifications internal (node: Node, access: AccessRequests, chat: ChatService option, desktop: RemoteDesktopService option) =
    let received = Event<AppNotification>()
    let opened = Event<NotificationKind * string>()
    let notify kind deviceId (name: string) auto ended =
        try
            let safe =
                name |> Seq.filter (fun c ->
                    not (Char.IsControl c) &&
                    Char.GetUnicodeCategory c <> Globalization.UnicodeCategory.Format &&
                    c <> '\u2028' && c <> '\u2029')
                |> Seq.truncate 64 |> Seq.toArray |> String
            received.Trigger {
                Id = if kind = NotificationKind.Message then "chat-" + deviceId else Guid.NewGuid().ToString("N")
                Kind = kind; DeviceId = deviceId; Name = safe.Trim()
                Ended = ended; AutoApproved = auto }
        with _ -> () // An unavailable notification service must not affect the RPC.
    do
        node.PairingRequested.Add(fun (request, expired) ->
            notify NotificationKind.Pairing request.DeviceId request.DeviceName false expired)
        access.Requested.Add(fun invite ->
            notify NotificationKind.Access invite.DeviceId invite.Name false invite.Ended)
        desktop |> Option.iter (fun service ->
            service.Requested.Add(fun share ->
                notify NotificationKind.Desktop share.DeviceId share.Name share.AutoApproved share.Decided))
        chat |> Option.iter (fun service ->
            service.MessageReceived.Add(fun message ->
                if message.Direction = Incoming then
                    node.Peers.TryFind message.PeerId |> Option.iter (fun peer ->
                        notify NotificationKind.Message peer.DeviceId peer.Name false null)))

    [<CLIEvent>]
    member _.Received = received.Publish
    member _.Opened = opened.Publish
    member _.Open(kind, deviceId) = opened.Trigger(kind, deviceId)
