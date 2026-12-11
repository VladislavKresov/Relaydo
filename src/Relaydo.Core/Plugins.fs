namespace Relaydo.Core

open System
open System.Collections.Generic
open System.Threading.Tasks
open Microsoft.Extensions.Logging

type PluginMetadata =
    { Id: string
      Name: string
      Description: string
      Required: bool
      Dependencies: string list }

type PluginStatus =
    { Metadata: PluginMetadata
      EnabledOnRestart: bool
      IsActive: bool
      MissingDependencies: string list }

type internal PluginActivation =
    { Service: obj
      Stop: unit -> Task }

type internal PluginDefinition =
    { Metadata: PluginMetadata
      Activate: (string -> obj) -> PluginActivation }

/// Activates the built-in catalog in dependency order. Configuration changes apply on restart,
/// so a session never advertises capabilities or holds a transfer queue from two plugin sets.
[<Sealed>]
type PluginHost internal (settings: SettingsStore, definitions: PluginDefinition list, log: ILogger) =
    let registry = Dictionary<string, PluginActivation>(StringComparer.Ordinal)
    let active = ResizeArray<string * PluginActivation>()
    let catalog = Dictionary<string, PluginDefinition>(StringComparer.Ordinal)
    let visiting = HashSet<string>(StringComparer.Ordinal)
    let gate = obj ()
    let mutable stopping: Task option = None
    let setting id = "plugins." + id + ".enabled"
    let enabled (plugin: PluginMetadata) = plugin.Required || settings.GetBool(setting plugin.Id, true)

    let rec activate id =
        let definition = catalog[id]
        if not (enabled definition.Metadata) then false
        elif registry.ContainsKey id then true
        else
            if not (visiting.Add id) then invalidOp $"Cyclic plugin dependency: {id}"
            try
                if definition.Metadata.Dependencies |> List.forall activate then
                    let instance = definition.Activate(fun dependency -> registry[dependency].Service)
                    registry.Add(id, instance)
                    active.Add(id, instance)
                    true
                else false
            finally
                visiting.Remove id |> ignore

    let stopActive () =
        task {
            for id, instance in Seq.rev active do
                try
                    do! instance.Stop()
                with ex ->
                    log.LogWarning(ex, "Stopping plugin {PluginId} failed", id)
        }

    do
        for definition in definitions do
            catalog.Add(definition.Metadata.Id, definition)
        try
            for definition in definitions do
                activate definition.Metadata.Id |> ignore
        with _ ->
            stopActive().GetAwaiter().GetResult()
            reraise ()

    member _.Plugins =
        definitions
        |> List.map (fun d ->
            { Metadata = d.Metadata
              EnabledOnRestart = enabled d.Metadata
              IsActive = registry.ContainsKey d.Metadata.Id
              MissingDependencies =
                d.Metadata.Dependencies |> List.filter (fun id -> not (enabled catalog[id].Metadata)) })

    member _.SetEnabled(id: string, value: bool) =
        if catalog[id].Metadata.Required && not value then invalidOp $"Required plugin: {id}"
        settings.SetBool(setting id, value)

    member _.IsActive(id: string) = registry.ContainsKey id

    member internal _.TryGet<'T>(id: string) =
        match registry.TryGetValue id with
        | true, plugin -> Some(unbox<'T> plugin.Service)
        | _ -> None

    member internal _.StopAsync() =
        lock gate (fun () ->
            match stopping with
            | Some pending -> pending
            | None ->
                let pending = stopActive () :> Task
                stopping <- Some pending
                pending)
