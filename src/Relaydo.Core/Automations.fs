namespace Relaydo.Core

open System
open System.Collections.Generic
open System.IO
open System.Text.Json
open System.Text.Json.Nodes
open System.Threading
open System.Threading.Tasks
open Microsoft.Extensions.Logging

/// A terminal owns one run and one optional rule per paired action revision.
type AutomationService(node: Node, api: ExtensionService, directory: string, log: ILogger) =
    let gate = obj()
    let path = Path.Combine(directory, "automations.json")
    let histories = Dictionary<string * string * string, PluginChats>()
    let runs = Dictionary<string * string, ActionRun>()
    let mutable stopped = false
    let mutable rules = Json.tryLoad path |> Option.defaultWith (fun () -> JsonObject())
    let ruleName device key = device + "/" + key
    let pairing device =
        node.Peers.TryFind device |> Option.map (fun p -> p.PairedAt.ToString("O")) |> Option.defaultValue ""

    let readRule device key =
        lock gate (fun () ->
            match rules[ruleName device key] with
            | :? JsonObject as r when Json.str r "pairing" = Some(pairing device) ->
                match Json.str r "trigger", Json.str r "input" with
                | Some trigger, Some input -> Some(trigger, input)
                | _ -> None
            | _ -> None)

    // Decode at the transport boundary exactly once, including legacy descriptors without UI.
    // Replacing escape sequences on the assembled answer would corrupt source code.
    let appendValue (run: ActionRun) fragment (value: JsonElement) =
        if value.ValueKind = JsonValueKind.String then
            run.Append(nonNull (value.GetString()), fragment = fragment)
        else run.Append(value.GetRawText())

    let appendResult run (result: string) =
        use document = JsonDocument.Parse result
        appendValue run false document.RootElement

    let streamWith (invoke: string -> Task<string>) (action: ExtensionAction) input (run: ActionRun) (onFrame: string -> Task) =
        task {
            let start = JsonObject()
            start["op"] <- JsonValue.Create "start"
            start["input"] <- JsonNode.Parse(input: string)
            let! response = invoke (start.ToJsonString())
            let id = ((JsonNode.Parse(response) |> nonNull).AsObject())["job"] |> nonNull
            let request (op: string) =
                let body = JsonObject()
                body["op"] <- JsonValue.Create op
                body["job"] <- id.DeepClone()
                invoke (body.ToJsonString())
            let mutable running = true
            try
                while running && not run.Cancelled do
                    let! reply = request "poll"
                    use document = JsonDocument.Parse reply
                    let batch = document.RootElement
                    for frame in batch.GetProperty("frames").EnumerateArray() do
                        if not run.Cancelled then
                            appendValue run (action.Mode = "stream") frame
                            do! onFrame (frame.GetRawText())
                    match batch.GetProperty("state").GetString() with
                    | "complete" -> running <- false
                    | "running" -> do! Task.Delay 100
                    | _ -> invalidOp "Расширение завершило поток с ошибкой"
            finally
                if running then
                    task {
                        try
                            let! _ = request "cancel"
                            ()
                        with _ -> ()
                    } |> ignore
        }

    let stream device action =
        streamWith (fun input -> api.InvokeAsync(device, action, input)) action

    let shared =
        SharedChats(node, api, directory, fun caller action input run ->
            let invoke body =
                api.InvokeHostedAsync(caller, action, body)
            streamWith invoke action input run (fun _ -> Task.CompletedTask))

    let launch device (action: ExtensionAction) (work: ActionRun -> Task<unit>) =
        let run = ActionRun()
        lock gate (fun () ->
            if stopped then invalidOp "Relaydo завершает работу"
            let key = device, action.Key
            match runs.TryGetValue key with
            | true, previous when previous.IsRunning && not previous.Cancelled -> invalidOp "Действие уже запущено"
            | _ -> runs[key] <- run)
        Task.Run(Func<Task>(fun () ->
            task {
                try
                    try
                        if not run.Cancelled then do! work run
                    with ex ->
                        log.LogWarning("Action run {Action} stopped for {Device}", action.Id, device)
                        run.Fail()
                        run.Append ex.Message
                    if run.Cancelled then run.Append "Остановлено"
                finally
                    run.Finish()
            })) |> ignore
        run

    let execute device (action: ExtensionAction) input =
        launch device action (fun run ->
            task {
                if action.Mode = "call" then
                    let! value = api.InvokeAsync(device, action, input)
                    appendResult run value
                else
                    do! stream device action input run (fun _ -> Task.CompletedTask)
            })

    let subscribe device (source: ExtensionAction) (target: ExtensionAction) input =
        launch device target (fun run ->
            let mutable nextAllowed = 0L
            stream device source source.Example run (fun _ ->
                task {
                    if Environment.TickCount64 >= nextAllowed &&
                       readRule device target.Key = Some(source.Key, input) && not run.Cancelled then
                        nextAllowed <- Environment.TickCount64 + 1000L
                        let! value = api.InvokeAsync(device, target, input)
                        appendResult run value
                }))

    // A replacement session during simultaneous dialing belongs to the same online interval.
    let online = HashSet<string>()
    let connected =
        node.PeerConnected.Subscribe(fun session ->
            let device = session.PeerDeviceId
            let hasRules = lock gate (fun () -> rules |> Seq.exists (fun pair -> pair.Key.StartsWith(device + "/", StringComparison.Ordinal)))
            if hasRules then
                task {
                    try
                        do! Task.Delay 750
                        let! actions =
                            if session.IsClosed then Task.FromResult []
                            else api.ListAsync device
                        let first =
                            lock gate (fun () ->
                                not stopped && not session.IsClosed && online.Add device)
                        for action in actions do
                            if first && not session.IsClosed then
                                match readRule device action.Key with
                                | Some("connected", input) -> execute device action input |> ignore
                                | Some(source, input) ->
                                    match actions |> List.tryFind (fun a -> a.Key = source && a.Mode = "events") with
                                    | Some event -> subscribe device event action input |> ignore
                                    | _ -> ()
                                | _ -> ()
                    with _ -> log.LogWarning("Could not activate rules for {Device}", device)
                } |> ignore)

    let disconnected =
        node.PeerDisconnected.Subscribe(fun device ->
            lock gate (fun () ->
                online.Remove device |> ignore
                for KeyValue((owner, _), run) in runs do
                    if owner = device then run.Cancel()))

    member _.LoadChoicesAsync(device, action) = api.InvokeAsync(device, action, """{"op":"choices"}""")
    member _.Shared = shared
    member _.IsHost device = node.DeviceId = device

    member _.Chats(device, key) =
        let generation = pairing device
        if generation = "" then invalidOp "Устройство не спарено"
        let scope = device, generation, key
        lock histories (fun () ->
            match histories.TryGetValue scope with
            | true, history -> history
            | _ ->
                let history = PluginChats(directory, device, generation, key)
                histories[scope] <- history
                history)

    member _.Find(device, key) =
        lock gate (fun () ->
            match runs.TryGetValue((device, key)) with
            | true, run -> Some run
            | _ -> None)

    member _.Start(device, action, input) = execute device action input
    member _.Rule(device, key) = readRule device key

    member this.Configure(device, action: ExtensionAction, trigger: string, source: ExtensionAction option, input: string) =
        let generation = pairing device
        if generation = "" then invalidOp "Устройство не спарено"
        if trigger <> "" then
            if Text.Encoding.UTF8.GetByteCount input > 32768 then invalidOp "Слишком большой запрос"
            JsonNode.Parse(input) |> ignore
            if trigger <> "connected" && (action.Mode <> "call" || not (source |> Option.exists (fun a -> a.Mode = "events" && a.Key = trigger))) then
                invalidOp "Недоступный источник события"
        lock gate (fun () ->
            let next = rules.DeepClone().AsObject()
            let key = ruleName device action.Key
            if trigger = "" then next.Remove key |> ignore
            else
                let rule = JsonObject()
                rule["pairing"] <- JsonValue.Create generation
                rule["trigger"] <- JsonValue.Create trigger
                rule["input"] <- JsonValue.Create input
                next[key] <- rule
            Json.save path next
            rules <- next
            this.Find(device, action.Key) |> Option.iter (fun run -> run.Cancel()))
        match source with
        | Some event when trigger = event.Key -> subscribe device event action input |> ignore
        | _ -> ()

    member _.Stop() =
        shared.Stop()
        connected.Dispose()
        disconnected.Dispose()
        lock gate (fun () ->
            stopped <- true
            for run in runs.Values do run.Cancel())
