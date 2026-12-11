namespace Relaydo.Core

open System
open System.IO
open System.Text.Json
open System.Text.Json.Nodes

/// Small reflection-free helpers over JsonNode (safe under trimming and AOT).
module internal Json =
    let str (o: JsonObject) (name: string) : string option =
        match o[name] with
        | :? JsonValue as v ->
            match v.TryGetValue<string>() with
            | true, NonNull s -> Some s
            | _ -> None
        | _ -> None

    let int64 (o: JsonObject) (name: string) : int64 option =
        match o[name] with
        | :? JsonValue as v ->
            match v.TryGetValue<int64>() with
            | true, i -> Some i
            | _ -> None
        | _ -> None

    let bool (o: JsonObject) (name: string) : bool option =
        match o[name] with
        | :? JsonValue as v ->
            match v.TryGetValue<bool>() with
            | true, b -> Some b
            | _ -> None
        | _ -> None

    let guid (o: JsonObject) (name: string) : Guid option =
        str o name
        |> Option.bind (fun s ->
            match Guid.TryParse s with
            | true, g -> Some g
            | _ -> None)

    let time (o: JsonObject) (name: string) : DateTimeOffset option =
        str o name
        |> Option.bind (fun s ->
            match DateTimeOffset.TryParse(s, Globalization.CultureInfo.InvariantCulture, Globalization.DateTimeStyles.None) with
            | true, t -> Some t
            | _ -> None)

    let array (o: JsonObject) (name: string) : JsonObject list =
        match o[name] with
        | :? JsonArray as arr ->
            arr
            |> Seq.choose (fun n ->
                match n with
                | :? JsonObject as x -> Some x
                | _ -> None)
            |> List.ofSeq
        | _ -> []

    let strings (o: JsonObject) (name: string) : string list =
        match o[name] with
        | :? JsonArray as arr ->
            arr
            |> Seq.choose (fun n ->
                match n with
                | :? JsonValue as v ->
                    match v.TryGetValue<string>() with
                    | true, NonNull s -> Some s
                    | _ -> None
                | _ -> None)
            |> List.ofSeq
        | _ -> []

    let ofStrings (items: string seq) =
        let arr = JsonArray()
        for s in items do
            arr.Add(JsonValue.Create s)
        arr

    let ofObjects (items: JsonObject seq) =
        let arr = JsonArray()
        for o in items do
            arr.Add o
        arr

    let timeValue (t: DateTimeOffset) = JsonValue.Create(t.ToString("O", Globalization.CultureInfo.InvariantCulture))

    /// Reads a JSON object file; a missing or corrupt file gives None (a corrupt one is kept as .corrupt).
    let tryLoad (path: string) : JsonObject option =
        try
            if File.Exists path then
                match JsonNode.Parse(File.ReadAllText path) with
                | :? JsonObject as o -> Some o
                | _ -> None
            else
                None
        with :? JsonException ->
            try File.Move(path, path + ".corrupt", true) with _ -> ()
            None

    /// Writes through a temporary file so a crash never leaves half a file.
    let save (path: string) (o: JsonNode) =
        Directory.CreateDirectory(Path.GetDirectoryName path |> nonNull) |> ignore
        let tmp = path + ".tmp"
        File.WriteAllText(tmp, o.ToJsonString(JsonSerializerOptions(WriteIndented = false)))
        File.Move(tmp, path, true)
