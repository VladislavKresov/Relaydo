namespace Relaydo.Core

open System
open System.Collections.Generic
open System.IO
open System.Security.Cryptography
open System.Text
open System.Text.Json.Nodes
open System.Threading.Tasks
open Microsoft.Extensions.Logging
open Relaydo.Protocol

type ChatDirection =
    | Incoming
    | Outgoing

type DeliveryState =
    /// Waiting for the device to come online (kept across restarts).
    | Pending
    | Delivered
    /// The device refused the message (no permission); not retried.
    | Refused of reason: string

type ChatMessage =
    { Id: Guid
      PeerId: string
      Direction: ChatDirection
      Text: string
      /// Sending time for outgoing messages, arrival time for incoming ones (device clocks differ).
      At: DateTimeOffset
      State: DeliveryState }

/// Conversation with one device: in memory plus an append-only JSONL file.
type internal Conversation =
    { Messages: ResizeArray<ChatMessage>
      Ids: HashSet<Guid>
      File: string
      mutable Lines: int }

/// Chat with paired devices: history, offline queue (delivered in order when the device connects),
/// duplicate-free redelivery. Thread-safe; events fire on background threads.
[<Sealed>]
type ChatService(node: Node, directory: string, loggerFactory: ILoggerFactory) =
    static let keepMessages = 2000

    let log = loggerFactory.CreateLogger "Relaydo.Chat"
    let gate = obj ()
    let conversations = Dictionary<string, Conversation>()
    let unread = Dictionary<string, int>()
    /// Peers whose queue is being sent; the value says "look again when done".
    let flushing = Dictionary<string, bool>()
    let received = Event<ChatMessage>()
    let changed = Event<string>()

    let fire (e: Event<'T>) (value: 'T) =
        try e.Trigger value
        with ex -> log.LogError(ex, "Chat event handler failed")

    let fileOf (peerId: string) =
        let hash = SHA256.HashData(Encoding.UTF8.GetBytes peerId)
        Path.Combine(directory, Convert.ToHexStringLower(hash, 0, 16) + ".jsonl")

    let stateFields (o: JsonObject) (state: DeliveryState) =
        match state with
        | Pending -> o["state"] <- JsonValue.Create "pending"
        | Delivered -> o["state"] <- JsonValue.Create "delivered"
        | Refused reason ->
            o["state"] <- JsonValue.Create "failed"
            o["error"] <- JsonValue.Create reason

    let parseState (o: JsonObject) =
        match Json.str o "state" with
        | Some "delivered" -> Delivered
        | Some "failed" -> Refused(Json.str o "error" |> Option.defaultValue "")
        | _ -> Pending

    let messageLine (m: ChatMessage) =
        let o = JsonObject()
        o["id"] <- JsonValue.Create(m.Id.ToString "N")
        o["dir"] <- JsonValue.Create(if m.Direction = Incoming then "in" else "out")
        o["text"] <- JsonValue.Create m.Text
        o["at"] <- Json.timeValue m.At
        stateFields o m.State
        o.ToJsonString()

    let updateLine (id: Guid) (state: DeliveryState) =
        let o = JsonObject()
        o["upd"] <- JsonValue.Create(id.ToString "N")
        stateFields o state
        o.ToJsonString()

    let rewrite (c: Conversation) =
        Directory.CreateDirectory directory |> ignore
        let tmp = c.File + ".tmp"
        File.WriteAllLines(tmp, c.Messages |> Seq.map messageLine)
        File.Move(tmp, c.File, true)
        c.Lines <- c.Messages.Count

    let load (peerId: string) : Conversation =
        let file = fileOf peerId
        let messages = ResizeArray<ChatMessage>()
        let index = Dictionary<Guid, int>()
        let mutable lines = 0
        if File.Exists file then
            for line in File.ReadLines file do
                lines <- lines + 1
                try
                    match JsonNode.Parse line with
                    | :? JsonObject as o ->
                        match Json.guid o "upd" with
                        | Some id ->
                            match index.TryGetValue id with
                            | true, i -> messages[i] <- { messages[i] with State = parseState o }
                            | _ -> ()
                        | None ->
                            match Json.guid o "id", Json.str o "text", Json.time o "at" with
                            | Some id, Some text, Some at when not (index.ContainsKey id) ->
                                index[id] <- messages.Count
                                messages.Add
                                    { Id = id
                                      PeerId = peerId
                                      Direction = (if Json.str o "dir" = Some "in" then Incoming else Outgoing)
                                      Text = text
                                      At = at
                                      State = parseState o }
                            | _ -> ()
                    | _ -> ()
                with _ ->
                    () // a torn last line after a crash
        let c =
            { Messages = messages
              Ids = HashSet(messages |> Seq.map (fun m -> m.Id))
              File = file
              Lines = lines }
        if messages.Count > keepMessages then
            messages.RemoveRange(0, messages.Count - keepMessages)
        if c.Lines > keepMessages * 2 then rewrite c
        c

    /// Caller holds the gate.
    let conversation (peerId: string) =
        match conversations.TryGetValue peerId with
        | true, c -> c
        | _ ->
            let c = load peerId
            conversations[peerId] <- c
            c

    /// Caller holds the gate.
    let append (c: Conversation) (line: string) =
        Directory.CreateDirectory directory |> ignore
        File.AppendAllText(c.File, line + "\n")
        c.Lines <- c.Lines + 1
        if c.Messages.Count > keepMessages then
            c.Messages.RemoveRange(0, c.Messages.Count - keepMessages)
        if c.Lines > keepMessages * 2 then rewrite c

    let setState (peerId: string) (id: Guid) (state: DeliveryState) =
        lock gate (fun () ->
            let c = conversation peerId
            match Seq.tryFindIndex (fun (m: ChatMessage) -> m.Id = id) c.Messages with
            | Some i ->
                c.Messages[i] <- { c.Messages[i] with State = state }
                append c (updateLine id state)
            | None -> ())
        fire changed peerId

    let nextPending (peerId: string) =
        lock gate (fun () ->
            (conversation peerId).Messages
            |> Seq.tryFind (fun m -> m.Direction = Outgoing && m.State = Pending))

    /// Sends queued messages one by one, in order. One loop per peer.
    let rec flush (peerId: string) =
        let start =
            lock gate (fun () ->
                match flushing.TryGetValue peerId with
                | true, _ ->
                    flushing[peerId] <- true
                    false
                | _ ->
                    flushing[peerId] <- false
                    true)
        if start then
            let work () : Task =
                task {
                    let mutable go = node.Status peerId = Online
                    let mutable retryLater = false
                    while go do
                        match nextPending peerId with
                        | None -> go <- false
                        | Some m ->
                            try
                                let payload = ChatPayload.encode { Id = m.Id; SentAt = m.At; Text = m.Text }
                                let! _ = node.CallAsync(peerId, ChatPayload.SendMethod, payload)
                                setState peerId m.Id Delivered
                            with
                            | :? RpcException as ex ->
                                log.LogInformation("{Peer} refused a message: {Error}", peerId, ex.Message)
                                setState peerId m.Id (Refused ex.Message)
                            | :? TimeoutException ->
                                retryLater <- true
                                go <- false
                            | ex ->
                                log.LogDebug("Message to {Peer} stays queued: {Error}", peerId, ex.Message)
                                go <- false
                    let again =
                        lock gate (fun () ->
                            let again = flushing[peerId]
                            flushing.Remove peerId |> ignore
                            again)
                    if again then
                        flush peerId
                    elif retryLater then
                        do! Task.Delay(TimeSpan.FromSeconds 10.0)
                        flush peerId
                }
            Task.Run(Func<Task>(work)) |> ignore

    let onChatSend (ctx: RpcContext) (payload: byte[]) : Task<byte[]> =
        match ChatPayload.decode (ReadOnlyMemory payload) with
        | Error reason -> Task.FromException<byte[]>(InvalidDataException $"Повреждённое сообщение: {reason}")
        | Ok m ->
            let peerId = ctx.Peer.DeviceId
            let message =
                lock gate (fun () ->
                    let c = conversation peerId
                    if c.Ids.Add m.Id then
                        let message =
                            { Id = m.Id
                              PeerId = peerId
                              Direction = Incoming
                              Text = m.Text
                              At = DateTimeOffset.Now
                              State = Delivered }
                        c.Messages.Add message
                        append c (messageLine message)
                        unread[peerId] <- (match unread.TryGetValue peerId with | true, n -> n + 1 | _ -> 1)
                        Some message
                    else
                        None) // redelivery after a lost answer
            match message with
            | Some msg ->
                fire received msg
                fire changed peerId
            | None -> ()
            Task.FromResult [||]

    do
        node.RegisterRpc(ChatPayload.SendMethod, Permission.Messages, onChatSend)
        node.AddCapability "chat/1"
        node.PeerConnected.Add(fun s -> flush s.PeerDeviceId)

    /// A message arrived from a device.
    [<CLIEvent>]
    member _.MessageReceived = received.Publish

    /// The conversation with the device (argument) changed.
    [<CLIEvent>]
    member _.Changed = changed.Publish

    member _.History(peerId: string) : ChatMessage list =
        lock gate (fun () -> (conversation peerId).Messages |> List.ofSeq)

    member _.Unread(peerId: string) =
        lock gate (fun () ->
            match unread.TryGetValue peerId with
            | true, n -> n
            | _ -> 0)

    member _.MarkRead(peerId: string) =
        let had = lock gate (fun () -> unread.Remove peerId)
        if had then fire changed peerId

    /// Queues a message and sends it now if the device is online.
    member _.Send(peerId: string, text: string) : ChatMessage =
        let text = text.Trim()
        if text.Length = 0 then invalidArg (nameof text) "Пустое сообщение"
        if text.Length > ChatPayload.MaxTextLength then
            invalidArg (nameof text) $"Сообщение длиннее {ChatPayload.MaxTextLength} символов"
        if (node.Peers.TryFind peerId).IsNone then invalidOp "Устройство не спарено"
        let message =
            { Id = Guid.NewGuid()
              PeerId = peerId
              Direction = Outgoing
              Text = text
              At = DateTimeOffset.Now
              State = Pending }
        lock gate (fun () ->
            let c = conversation peerId
            c.Ids.Add message.Id |> ignore
            c.Messages.Add message
            append c (messageLine message))
        fire changed peerId
        flush peerId
        message

    /// Puts a refused message back into the queue.
    member _.Retry(peerId: string, messageId: Guid) =
        setState peerId messageId Pending
        flush peerId

    member _.ClearHistory(peerId: string) =
        lock gate (fun () ->
            let c = conversation peerId
            c.Messages.Clear()
            c.Ids.Clear()
            try File.Delete c.File with _ -> ()
            c.Lines <- 0
            unread.Remove peerId |> ignore)
        fire changed peerId
