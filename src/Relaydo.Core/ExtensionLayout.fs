namespace Relaydo.Core

open System
open System.Text.Json
open System.Text.Json.Nodes
open System.Collections.Generic

/// Only these widgets can be instantiated from a peer's descriptor.
type ExtensionWidget =
    | Caption of string
    | Field of name: string * label: string * multiline: bool
    | Section of string * ExtensionWidget list
    | Row of ExtensionWidget list

type ExtensionLayout =
    { Widgets: ExtensionWidget list
      DynamicChoices: bool
      Submit: string
      Chat: (string * string) option }

module ExtensionLayout =
    /// Resolve display strings only. Every terminal must validate the same layout,
    /// including translations in languages other than the one being displayed.
    let tryReadLocalized (language: string) (action: ExtensionAction) =
        try
            let root = (JsonNode.Parse action.Ui |> nonNull).AsObject()
            let values = (JsonNode.Parse action.Example |> nonNull).AsObject()
            let check ok = if not ok then invalidOp "Invalid layout"
            check (nonNull root["version"] |> fun v -> v.GetValue<int>() = 1)
            check (values.Count <= 32 && values |> Seq.forall (fun kv -> kv.Value :? JsonValue))
            let names = HashSet<string>()
            let mutable count = 0
            let required o key =
                let s = Json.str o key |> Option.defaultValue ""
                check (s.Length > 0 && s.Length <= 160 && not (s |> Seq.exists Char.IsControl))
                s
            let label (o: JsonObject) key =
                let mutable display = required o key
                for code in [ "ru"; "en" ] do
                    let localized = key + "." + code
                    if o.ContainsKey localized then
                        let value = required o localized
                        if language = code then display <- value
                display
            let bind o =
                let name = required o "bind"
                check (values.ContainsKey name && names.Add name)
                name
            let rec children depth (o: JsonObject) =
                check (depth <= 4)
                let items = (nonNull o["children"]).AsArray()
                check (depth = 1 || items.Count > 0)
                [ for child in items do
                    count <- count + 1
                    check (count <= 48)
                    let item = (nonNull child).AsObject()
                    match required item "type" with
                    | "text" -> yield Caption(label item "text")
                    | "section" -> yield Section(label item "label", children (depth+1) item)
                    | "row" -> yield Row(children (depth+1) item)
                    | "field" | "textarea" as kind ->
                        yield Field(bind item, label item "label", kind = "textarea")
                    | _ -> invalidOp "Unknown widget" ]
            let widgets = children 1 root
            let chat =
                match root["chat"] with
                | null -> None
                | c ->
                    let name = bind (c.AsObject())
                    check (action.Mode = "stream" && (nonNull values[name]).GetValueKind() = JsonValueKind.String &&
                           not (values.ContainsKey "history"))
                    Some(name, label (c.AsObject()) "placeholder")
            check (names.Count = values.Count)
            Some { DynamicChoices = action.Mode = "stream" && Json.bool root "dynamicChoices" = Some true; Widgets = widgets; Chat = chat; Submit = label root "submit" }
        with _ -> None

    /// Read the mandatory source text regardless of the current UI language.
    let tryRead action = tryReadLocalized "" action

    /// Keep complete recent turns within the stream start request's 32 KiB envelope.
    let withHistory (input: string) (turns: (string * string) list) =
        let body = (JsonNode.Parse input |> nonNull).AsObject()
        let history = JsonArray()
        body["history"] <- history
        let message (role: string) (text: string) =
            let o = JsonObject()
            o["role"] <- JsonValue.Create role
            o["content"] <- JsonValue.Create text
            o
        let mutable size = Text.Encoding.UTF8.GetByteCount(body.ToJsonString())
        if size > 32700 then invalidOp "Сократите сообщение"
        for question, answer in List.rev turns do
            if size <= 32700 then
                let q, a = message "user" question, message "assistant" answer
                size <- size + q.ToJsonString().Length + a.ToJsonString().Length + 2
                if size <= 32700 then
                    history.Insert(0, a)
                    history.Insert(0, q)
        body.ToJsonString()
