namespace Relaydo.Core

open System
open System.IO
open System.Text
open Microsoft.Extensions.Logging
open NetSync.Diagnostics

module internal LogFormat =
    let level (level: LogLevel) =
        match level with
        | LogLevel.Trace -> "TRC"
        | LogLevel.Debug -> "DBG"
        | LogLevel.Information -> "INF"
        | LogLevel.Warning -> "WRN"
        | LogLevel.Error -> "ERR"
        | LogLevel.Critical -> "CRT"
        | _ -> "---"

    let line (category: string) (lvl: LogLevel) (message: string) (ex: exn | null) =
        let sb = StringBuilder()
        sb.Append(DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss.fff zzz"))
          .Append(' ').Append(level lvl)
          .Append(' ').Append(category)
          .Append(": ").Append(message) |> ignore
        match ex with
        | null -> ()
        | ex -> sb.AppendLine().Append(ex.ToString()) |> ignore
        sb.ToString()

/// Minimal logger base: formats the message and hands a finished line to a sink.
type internal LineLogger(category: string, minLevel: LogLevel, write: string -> unit) =
    interface ILogger with
        member _.BeginScope<'TState when 'TState: not null>(_state: 'TState) : IDisposable | null = null
        member _.IsEnabled(level) = level >= minLevel && level <> LogLevel.None
        member this.Log<'TState>(level, _eventId, state: 'TState, ex: exn | null, formatter: Func<'TState, exn | null, string>) =
            if (this :> ILogger).IsEnabled level then
                write (LogFormat.line category level (formatter.Invoke(state, ex)) ex)

/// Writes to stdout (visible in IDE output, journald, Xcode device log).
[<Sealed>]
type ConsoleLoggerProvider(minLevel: LogLevel) =
    let gate = obj ()
    interface ILoggerProvider with
        member _.CreateLogger(category) =
            LineLogger(category, minLevel, fun line -> lock gate (fun () -> Console.Out.WriteLine line))
        member _.Dispose() = ()

/// Daily log files "relaydo-yyyyMMdd.log" in one directory, keeping the newest <c>retainDays</c> files.
[<Sealed>]
type FileLoggerProvider(directory: string, minLevel: LogLevel, retainDays: int) =
    let gate = obj ()
    let mutable currentDay = DateOnly.MinValue
    let mutable writer: StreamWriter | null = null

    let prune () =
        try
            let files = Directory.GetFiles(directory, "relaydo-*.log") |> Array.sortDescending
            if files.Length > retainDays then
                files[retainDays..] |> Array.iter File.Delete
        with _ -> ()

    let ensureWriter () =
        let today = DateOnly.FromDateTime DateTime.Now
        match writer with
        | w when not (isNull w) && today = currentDay -> nonNull w
        | old ->
            match old with
            | null -> ()
            | w -> w.Dispose()
            Directory.CreateDirectory directory |> ignore
            let path = Path.Combine(directory, $"""relaydo-{today.ToString("yyyyMMdd")}.log""")
            let stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite ||| FileShare.Delete)
            let w = new StreamWriter(stream, UTF8Encoding(false), AutoFlush = true)
            writer <- w
            currentDay <- today
            prune ()
            w

    member _.Directory = directory

    interface ILoggerProvider with
        member _.CreateLogger(category) =
            LineLogger(category, minLevel, fun line ->
                lock gate (fun () ->
                    try (ensureWriter ()).WriteLine line
                    with _ -> ())) // logging must never take the app down
        member _.Dispose() =
            lock gate (fun () ->
                match writer with
                | null -> ()
                | w -> w.Dispose()
                writer <- null)

/// Routes NetSync's own log lines into Microsoft.Extensions.Logging.
[<Sealed>]
type NetSyncLogger(logger: ILogger) =
    interface INetLogger with
        member _.Log(level, message) =
            let lvl =
                match level with
                | NetLogLevel.Debug -> LogLevel.Debug
                | NetLogLevel.Info -> LogLevel.Information
                | NetLogLevel.Warning -> LogLevel.Warning
                | NetLogLevel.Error -> LogLevel.Error
                | _ -> LogLevel.Information
            logger.Log(lvl, "{NetSyncMessage}", message)
