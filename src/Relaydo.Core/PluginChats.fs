namespace Relaydo.Core

open System
open System.Collections.Generic
open System.IO
open System.Text.Json
open System.Text.Json.Nodes
open System.Threading
open System.Threading.Tasks
open Microsoft.Extensions.Logging

type ActionRun() =
    let gate = obj()
    let stop = new CancellationTokenSource()
    let finished = TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
    let mutable active = true
    let mutable output = ""
    let mutable failed = false
    member _.Failed = lock gate (fun () -> failed || stop.IsCancellationRequested)
    member internal _.Fail() = lock gate (fun () -> failed <- true)
    member _.Completion = finished.Task
    member _.IsRunning = lock gate (fun () -> active)
    member _.Output = lock gate (fun () -> output)
    member _.Cancel() = lock gate (fun () -> if active then stop.Cancel())
    member internal _.Cancelled = stop.IsCancellationRequested
    member internal _.Append(text: string, ?fragment: bool) =
        lock gate (fun () ->
            let combined = if output = "" then text elif defaultArg fragment false then output + text else output + Environment.NewLine + text
            output <- combined.Substring(max 0 (combined.Length - 65536)))
    member internal _.Finish() =
        lock gate (fun () ->
            active <- false
            stop.Dispose())
        finished.TrySetResult() |> ignore

/// One local conversation. Runs are retained while a page is closed or recreated.
type PluginChat internal (id: Guid, updated: DateTimeOffset, initial: (string * ActionRun) list) =
    let turns = ResizeArray<string * ActionRun>(initial)
    member _.Id = id
    member val Updated = updated with get, internal set
    member internal _.Items = turns
    member _.Turns = lock turns (fun () -> List.ofSeq turns)
    member this.Title =
        match this.Turns with
        | [] -> "Новый чат"
        | (question, _) :: _ ->
            let title = question.ReplaceLineEndings(" ").Trim()
            if title.Length <= 64 then title else title.Substring(0, 63).TrimEnd() + "…"

/// The pairing and action revision partition both the displayed history and outgoing context.
type PluginChats(directory: string, device: string, pairing: string, key: string) =
    let scope = Text.Encoding.UTF8.GetBytes(String.concat "/" [device; pairing; key])
    let folder = Path.Combine(directory, "plugin-chats", Convert.ToHexString(Security.Cryptography.SHA256.HashData scope))
    let path (chat: PluginChat) = Path.Combine(folder, chat.Id.ToString("N") + ".json")
    let mutable warning = ""
    let gate = obj()
    let sessions = ResizeArray<PluginChat>()
    let empty () = PluginChat(Guid.NewGuid(), DateTimeOffset.UtcNow, [])
    let mutable current = empty ()

    let save (chat: PluginChat) =
        try
            let o = JsonObject()
            o["updated"] <- Json.timeValue chat.Updated
            o["turns"] <- Json.ofObjects [
                for q, run in chat.Turns do
                    let turn = JsonObject()
                    turn["q"] <- JsonValue.Create q
                    turn["a"] <- JsonValue.Create run.Output
                    turn["failed"] <- JsonValue.Create(run.IsRunning || run.Failed)
                    yield turn ]
            Json.save (path chat) o
            warning <- ""
        with _ -> warning <- "Не удалось сохранить историю на устройстве"

    do
        try
            if Directory.Exists folder then
                for file in Directory.EnumerateFiles(folder, "*.json") do
                    match Guid.TryParseExact(Path.GetFileNameWithoutExtension(file), "N"), Json.tryLoad file with
                    | (true, id), Some o ->
                        let turns =
                            [ for t in Json.array o "turns" do
                                match Json.str t "q", Json.str t "a" with
                                | Some q, Some a ->
                                    let run = ActionRun()
                                    if Json.bool t "failed" <> Some false then run.Fail()
                                    run.Append(if a = "" && run.Failed then "Ответ прерван" else a)
                                    run.Finish()
                                    yield q, run
                                | _ -> () ]
                        if not turns.IsEmpty then
                            sessions.Add(PluginChat(id, Json.time o "updated" |> Option.defaultValue DateTimeOffset.MinValue, turns))
                    | _ -> ()
            if sessions.Count > 0 then current <- sessions |> Seq.maxBy _.Updated
        with _ -> warning <- "Не удалось загрузить часть истории"

    member _.Warning = lock gate (fun () -> warning)
    member _.Current = current
    member _.All = sessions |> Seq.sortByDescending _.Updated |> Seq.toList
    member _.New() = current <- empty ()
    member _.Open(chat) = if sessions.Contains chat then current <- chat
    member _.DeleteCurrent() =
        lock gate (fun () ->
            File.Delete(path current)
            sessions.Remove current |> ignore
            current <- empty ())
    member _.Record(question, run: ActionRun) =
        let chat = current
        lock gate (fun () ->
            if not (sessions.Contains chat) then sessions.Add chat
            chat.Updated <- DateTimeOffset.UtcNow
            lock chat.Items (fun () -> chat.Items.Add(question, run))
            save chat)
        task {
            do! run.Completion
            lock gate (fun () -> if sessions.Contains chat then save chat)
        } |> ignore
