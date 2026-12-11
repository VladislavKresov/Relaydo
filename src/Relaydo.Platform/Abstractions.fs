namespace Relaydo.Platform

open System.Collections.Generic
open System.IO
open System.Threading.Tasks
open Microsoft.Extensions.Logging

/// Secret storage backed by the OS (DPAPI, Keychain, Android Keystore, Secret Service).
/// Implementations must be thread-safe. Keys are short ASCII identifiers such as "device-identity".
type IKeyStore =
    /// Human-readable backend name, shown in diagnostics.
    abstract Name: string
    /// False when the backend stores secrets without OS protection (e.g. a plain file fallback).
    abstract IsProtected: bool
    /// Returns the stored value, or null when the key is absent.
    abstract Load: key: string -> byte[] | null
    /// Creates or replaces the value.
    abstract Save: key: string * value: byte[] -> unit
    /// Removes the value; does nothing when the key is absent.
    abstract Delete: key: string -> unit

/// Everything the shared core needs from the platform head. Created by each head before the UI starts.
[<Sealed; AllowNullLiteral>]
type PlatformServices
    (
        platformName: string,
        appDataDirectory: string,
        defaultDeviceName: string,
        keyStore: IKeyStore,
        loggerProviders: IReadOnlyList<ILoggerProvider>
    ) =
    /// "Windows", "macOS", "Linux", "Android", "iOS".
    member _.PlatformName = platformName
    /// Private, writable directory for settings, logs and data.
    member _.AppDataDirectory = appDataDirectory
    /// Suggested device name before the user picks one.
    member _.DefaultDeviceName = defaultDeviceName
    member _.KeyStore = keyStore
    /// Extra log sinks of the platform (e.g. logcat). Console and file sinks are added by the core.
    member _.LoggerProviders = loggerProviders
    /// Default folder for received files (the user can pick another one in settings).
    member val DownloadsDirectory = Path.Combine(appDataDirectory, "Downloads") with get, set

/// Text access to the system clipboard. Callers may run off the UI thread.
type ITextClipboard =
    abstract ReadTextAsync: unit -> Task<string option>
    abstract WriteTextAsync: text: string -> Task

module KeyStore =
    /// F#-friendly wrapper over IKeyStore.Load.
    let tryLoad (store: IKeyStore) key =
        match store.Load key with
        | null -> None
        | value -> Some value
