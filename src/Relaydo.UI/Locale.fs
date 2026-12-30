namespace Relaydo

open System.Globalization
open Avalonia
open Avalonia.Controls
open Avalonia.Media
open Avalonia.Styling
open Relaydo.Core

/// Preferences are local to the installation. Wire values, device names, model output
/// and plugin-supplied content must never pass through the resource catalogue.
[<AbstractClass; Sealed>]
type Locale private () =
    static let changed = Event<unit>()
    static let systemLanguage = if CultureInfo.CurrentUICulture.TwoLetterISOLanguageName = "ru" then "ru" else "en"
    static let mutable language = "system"
    static let mutable theme = "system"
    static let modes = [| "system"; "light"; "dark" |]
    static let locales = [| "system"; "ru"; "en" |]
    static let read key choices =
        match AppRuntime.Current with
        | null -> Array.head choices
        | rt ->
            let saved = rt.Settings.GetString(key,Array.head choices)
            if Array.contains saved choices then saved else Array.head choices

    static let write key value =
        match AppRuntime.Current with
        | null -> ()
        | rt -> rt.Settings.SetString(key,value)

    static member Language = if language = "system" then systemLanguage else language
    static member LanguageMode = language
    static member Theme = theme
    static member IsDark =
        match Application.Current with
        | null -> theme = "dark"
        | app -> app.ActualThemeVariant = ThemeVariant.Dark
    static member Text(ru:string, en:string) = if Locale.Language = "ru" then ru else en
    static member Changed = changed.Publish

    static member private Translate(app: Application) =
        for key,ru,en in Strings.catalog do
            app.Resources["L." + key] <- Locale.Text(ru,en)

    static member private ApplyTheme(app:Application) =
        app.RequestedThemeVariant <-
            match theme with
            | "light" -> ThemeVariant.Light
            | "dark" -> ThemeVariant.Dark
            | _ -> ThemeVariant.Default

    static member Initialize(app:Application) =
        language <- read "ui.language" locales
        theme <- read "ui.theme" modes
        Locale.Translate(app)
        Locale.ApplyTheme(app)

    static member SetLanguage(value:string) =
        if value <> language && Array.contains value locales then
            write "ui.language" value
            language <- value
            Locale.Translate(Application.Current |> nonNull)
            changed.Trigger()

    static member SetTheme(value:string) =
        if value <> theme && Array.contains value modes then
            write "ui.theme" value
            theme <- value
            Locale.ApplyTheme(Application.Current |> nonNull)

module Presentation =
    let brush (key:string) : IBrush =
        let app = Application.Current |> nonNull
        match app.FindResource(app.ActualThemeVariant,key) with
        | :? IBrush as brush -> brush
        | _ -> Brushes.Transparent

/// Maps only stable platform/plugin identifiers to built-in vector paths.
type GlyphConverter() =
    interface Avalonia.Data.Converters.IValueConverter with
        member _.Convert(value,_,parameter,_) =
            let key =
                match (string value).ToLowerInvariant(), string parameter with
                | ("android" | "ios" | "iphone" | "ipad"), _ -> "phone"
                | _, "os" -> "desktop"
                | "chat", _ -> "chat"
                | "files", _ -> "files"
                | "shared-folders", _ -> "folder"
                | "remote-desktop", _ -> "desktop"
                | "relay", _ -> "relay"
                | "clipboard", _ -> "clipboard"
                | "devices", _ -> "devices"
                | _ -> "plugin"
            let app = Application.Current |> nonNull
            app.Resources["I." + key]
        member _.ConvertBack(_,_,_,_) = AvaloniaProperty.UnsetValue
