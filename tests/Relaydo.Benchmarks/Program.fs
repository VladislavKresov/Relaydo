module Relaydo.Benchmarks

[<EntryPoint>]
let main args =
    let run work = (work () : System.Threading.Tasks.Task<unit>).GetAwaiter().GetResult()
    match args with
    | [|"stream"|] -> run FlowBench.run
    | [|"files"|] -> run FileBench.run
    | [|"all"|] | [||] ->
        run FlowBench.run
        run FileBench.run
    | _ -> invalidArg (nameof args) "Expected stream, files or all"
    0
