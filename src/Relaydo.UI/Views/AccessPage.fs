namespace Relaydo.Views

open Avalonia
open Avalonia.Controls
open Avalonia.Layout
open Avalonia.Media
open Relaydo.ViewModels

module AccessPage =
    let create (peer: DeviceViewModel) close =
        let page = Grid(RowDefinitions = RowDefinitions("Auto,Auto,*"), RowSpacing = 14., MaxWidth = 640.)
        let header = Grid(ColumnDefinitions = ColumnDefinitions("*,Auto"), ColumnSpacing = 10.)
        let title = StackPanel(Spacing = 4.)
        title.Children.Add(TextBlock(Text = "Запросить доступ", FontSize = 21., FontWeight = FontWeight.SemiBold))
        title.Children.Add(TextBlock(Text = peer.Name, TextTrimming = TextTrimming.CharacterEllipsis))
        let back = Button(Content = "Назад", VerticalAlignment = VerticalAlignment.Center)
        back.Click.Add(fun _ -> close ())
        Grid.SetColumn(back,1)
        header.Children.Add title
        header.Children.Add back
        page.Children.Add header
        let status = TextBlock(Text = "Загружаем недостающие права…", TextWrapping = TextWrapping.Wrap)
        Grid.SetRow(status,1)
        page.Children.Add status
        let rows = StackPanel(Spacing = 10.)
        let scroll = ScrollViewer(Content = rows)
        Grid.SetRow(scroll,2)
        page.Children.Add scroll
        let mutable active = true
        page.DetachedFromVisualTree.Add(fun _ -> active <- false)
        let rec load () : System.Threading.Tasks.Task<unit> =
            task {
                try
                    let! choices = peer.Access.ListAsync peer.DeviceId
                    if active then
                        rows.Children.Clear()
                        status.Text <-
                            if choices.IsEmpty then "Все доступные права уже выданы."
                            else "Выберите право. Владелец устройства получит запрос и сможет его отклонить."
                        for choice in choices do
                            let label = TextBlock(Text = choice.Label, TextWrapping = TextWrapping.Wrap)
                            let ask = Button(Content = "Запросить")
                            let row = Grid(ColumnDefinitions = ColumnDefinitions("*,Auto"),ColumnSpacing = 8.)
                            label.VerticalAlignment <- VerticalAlignment.Center
                            row.Children.Add label
                            Grid.SetColumn(ask,1)
                            row.Children.Add ask
                            rows.Children.Add row
                            ask.Click.Add(fun _ ->
                                rows.IsEnabled <- false
                                back.IsEnabled <- false
                                status.Text <- "Ждём решения владельца…"
                                task {
                                    try
                                        let! granted = peer.Access.RequestAsync(peer.DeviceId,choice.Key)
                                        if active && granted then
                                            peer.RefreshActionsCommand.Execute null
                                            do! load ()
                                            status.Text <- "Право получено. " + choice.Label
                                        else status.Text <- "Запрос отклонён или время ожидания истекло."
                                    with ex -> status.Text <- ex.Message
                                    rows.IsEnabled <- true
                                    back.IsEnabled <- true
                                } |> ignore)
                with ex -> status.Text <- ex.Message
            }
        load () |> ignore
        page
