namespace Relaydo.Views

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
        let prereleases = CheckBox(Content = "Получать предрелизы", IsChecked = Nullable enabled)
        let check = Button(Content = "Проверить обновления")
        let download = Button(Content = "Скачать APK", IsVisible = false)
        download.Classes.Add "accent"
        let status = message "Проверка версий Android на GitHub"
        let mutable update: AndroidUpdate option = None
        let reset () =
            update <- None
            download.IsVisible <- false

        let checkNow () : Task =
            task {
                reset ()
                prereleases.IsEnabled <- false
                status.Text <- "Проверяю GitHub…"
                try
                    try
                        use timeout = new CancellationTokenSource(TimeSpan.FromSeconds 25.)
                        let! result = AndroidUpdates.checkAsync http version (prereleases.IsChecked.GetValueOrDefault()) timeout.Token
                        update <- result
                        match result with
                        | None -> status.Text <- "Для выбранного канала новых версий нет."
                        | Some release ->
                            status.Text <- $"Доступна версия {release.Version} · {Format.bytes release.Size}"
                            download.IsVisible <- true
                    with
                    | :? OperationCanceledException -> status.Text <- "GitHub не ответил вовремя. Повторите проверку."
                    | :? HttpRequestException as ex -> status.Text <- $"Не удалось проверить GitHub. {ex.Message}"
                    | ex -> status.Text <- ex.Message
                finally prereleases.IsEnabled <- true
            }

        prereleases.IsCheckedChanged.Add(fun _ ->
            reset ()
            try
                settings.SetBool(SettingKeys.AndroidPrereleases, prereleases.IsChecked.GetValueOrDefault())
                status.Text <- "Канал изменён. Проверьте обновления."
            with ex -> status.Text <- ex.Message)
        check.Command <- AsyncRelayCommand(fun () -> checkNow ())
        download.Command <- AsyncRelayCommand(fun () ->
            task {
                try
                    match update, TopLevel.GetTopLevel download with
                    | Some release, NonNull top ->
                        let! opened = top.Launcher.LaunchUriAsync release.Download
                        if not opened then status.Text <- "Не удалось запустить браузер."
                    | _ -> ()
                with ex -> status.Text <- ex.Message
            } :> Task)
        let body = StackPanel(Spacing = 14., Margin = Thickness 16.)
        let title = message $"Relaydo {version}"
        title.FontWeight <- FontWeight.SemiBold
        title.FontSize <- 21.
        body.Children.Add title
        body.Children.Add prereleases
        body.Children.Add check
        body.Children.Add status
        body.Children.Add download
        let hint = message "Скачивание откроется в браузере. Для обновления откройте загруженный APK и подтвердите установку в Android."
        hint.Opacity <- 0.7
        body.Children.Add hint
        TabItem(Header = "Обновления", Content = ScrollViewer(Content = body))
