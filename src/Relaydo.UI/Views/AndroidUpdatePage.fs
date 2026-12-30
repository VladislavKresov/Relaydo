namespace Relaydo.Views

open Relaydo
open System
open System.Net.Http
open System.Reflection
open System.Threading
open System.Threading.Tasks
open Avalonia
open Avalonia.Controls
open Avalonia.Media
open CommunityToolkit.Mvvm.Input
open Relaydo.Core
open Relaydo.ViewModels

module internal AndroidUpdatePage =
    let private http = new HttpClient(Timeout = TimeSpan.FromSeconds 20., MaxResponseContentBufferSize = 8L * 1024L * 1024L)

    let create (runtime: AppRuntime) =
        let info = Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>() |> nonNull
        let version = info.InformationalVersion.Split('+')[0]
        let message text = TextBlock(Text = text, TextWrapping = TextWrapping.Wrap)
        let settings = runtime.Settings
        let enabled = settings.GetBool(SettingKeys.AndroidPrereleases, version.Contains('-'))
        let prereleases = CheckBox(IsChecked = Nullable enabled)
        let check = Button()
        let download = Button(IsVisible = false)
        download.Classes.Add "primary"
        let status = message ""
        let mutable renderStatus = fun () -> (Locale.Text("Проверка версий Android на GitHub", "Check GitHub for Android releases."))
        let show render =
            renderStatus <- render
            status.Text <- renderStatus ()
        let fail (text: string) = show (fun () -> LocalText.error text)
        let mutable update: AndroidUpdate option = None
        let reset () =
            update <- None
            download.IsVisible <- false

        let checkNow () : Task =
            task {
                reset ()
                prereleases.IsEnabled <- false
                show (fun () -> (Locale.Text("Проверяю GitHub…", "Checking GitHub…")))
                try
                    try
                        use timeout = new CancellationTokenSource(TimeSpan.FromSeconds 25.)
                        let! result = AndroidUpdates.checkAsync http version (prereleases.IsChecked.GetValueOrDefault()) timeout.Token
                        update <- result
                        match result with
                        | None -> show (fun () -> (Locale.Text("Для выбранного канала новых версий нет.", "You’re up to date on this channel.")))
                        | Some release ->
                            show (fun () -> (Locale.Text($"Доступна версия {release.Version} · {Format.bytes release.Size}", $"Version {release.Version} available · {Format.bytes release.Size}")))
                            download.IsVisible <- true
                    with
                    | :? OperationCanceledException -> show (fun () -> (Locale.Text("GitHub не ответил вовремя. Повторите проверку.", "GitHub took too long to respond. Try again.")))
                    | :? HttpRequestException as ex ->
                        let error = ex.Message
                        show (fun () -> (Locale.Text($"Не удалось проверить GitHub. {error}", $"Could not check GitHub. {error}")))
                    | ex -> fail ex.Message
                finally prereleases.IsEnabled <- true
            }

        prereleases.IsCheckedChanged.Add(fun _ ->
            reset ()
            try
                settings.SetBool(SettingKeys.AndroidPrereleases, prereleases.IsChecked.GetValueOrDefault())
                show (fun () -> (Locale.Text("Канал изменён. Проверьте обновления.", "Channel changed. Check for updates.")))
            with ex -> fail ex.Message)
        check.Command <- AsyncRelayCommand(fun () -> checkNow ())
        download.Command <- AsyncRelayCommand(fun () ->
            task {
                try
                    match update, TopLevel.GetTopLevel download with
                    | Some release, NonNull top ->
                        let! opened = top.Launcher.LaunchUriAsync release.Download
                        if not opened then show (fun () -> (Locale.Text("Не удалось запустить браузер.", "Could not open the browser.")))
                    | _ -> ()
                with ex -> fail ex.Message
            } :> Task)
        let body = StackPanel(Spacing = 10.)
        let title = message $"Relaydo {version}"
        title.FontWeight <- FontWeight.SemiBold
        title.FontSize <- 17.
        body.Children.Add title
        body.Children.Add prereleases
        body.Children.Add check
        body.Children.Add status
        body.Children.Add download
        let hint = message ""
        hint.Opacity <- 0.7
        body.Children.Add hint
        let refresh () =
            prereleases.Content <- (Locale.Text("Получать предрелизы", "Include prereleases"))
            check.Content <- (Locale.Text("Проверить обновления", "Check for updates"))
            download.Content <- (Locale.Text("Скачать APK", "Download APK"))
            hint.Text <- (Locale.Text("Скачивание откроется в браузере. Для обновления откройте загруженный APK и подтвердите установку в Android.", "The download opens in your browser. Open the downloaded APK and confirm installation in Android."))
            status.Text <- renderStatus ()
        refresh ()
        let mutable subscription: IDisposable option = None
        body.AttachedToVisualTree.Add(fun _ ->
            refresh ()
            if subscription.IsNone then subscription <- Some(Locale.Changed.Subscribe refresh))
        body.DetachedFromVisualTree.Add(fun _ ->
            subscription |> Option.iter _.Dispose()
            subscription <- None)
        body