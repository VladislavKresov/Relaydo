namespace Relaydo.Views

open Relaydo
open System
open System.IO
open System.Threading.Tasks
open Avalonia.Controls
open Avalonia.Platform.Storage
open Relaydo.Core
open Relaydo.ViewModels

/// Android document providers grant stream access. Snapshot the selection so a queued
/// transfer remains readable after the system picker revokes its temporary grant.
module internal MobileDocuments =
    let importItems share (items: IStorageItem list) =
        let runtime = AppRuntime.Current |> nonNull
        let root =
            if share then Path.Combine(runtime.Platform.AppDataDirectory, "shared-imports")
            else runtime.Transfers.Value.PickedDirectory
        let batch = Path.Combine(root, Guid.NewGuid().ToString("N"))
        let mutable count = 0
        let rec copy (parent: string) depth (item: IStorageItem) : Task<string> =
            task {
                count <- count + 1
                if depth > 64 || count > Relaydo.Protocol.Files.MaxEntries then
                    invalidOp (Locale.Text("Слишком много вложенных папок или файлов", "Too many nested folders or files."))
                let name = SafePath.uniqueName parent (SafePath.sanitizeName item.Name) (fun _ -> false)
                let path = Path.Combine(parent, name)
                match item with
                | :? IStorageFile as file ->
                    use! input = file.OpenReadAsync()
                    use output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true)
                    do! input.CopyToAsync(output)
                | :? IStorageFolder as folder ->
                    Directory.CreateDirectory path |> ignore
                    let children = folder.GetItemsAsync().GetAsyncEnumerator()
                    let mutable error = None
                    try
                        let mutable more = true
                        while more do
                            let! next = children.MoveNextAsync()
                            more <- next
                            if next then
                                use child = children.Current
                                let! _ = copy path (depth + 1) child
                                ()
                    with ex -> error <- Some ex
                    do! children.DisposeAsync()
                    error |> Option.iter raise
                | _ -> invalidOp (Locale.Text("Неизвестный тип документа", "Unknown document type."))
                return path
            }
        task {
            try
                Directory.CreateDirectory batch |> ignore
                let paths = ResizeArray<string>()
                for item in items do
                    let! path = copy batch 0 item
                    paths.Add path
                return List.ofSeq paths
            with ex ->
                try Directory.Delete(batch, true) with _ -> ()
                return raise ex
        }

    let pick (items: IStorageItem list) share (report: string -> unit) =
        task {
            try
                if items.IsEmpty then return []
                else
                    try
                        return! Task.Run<string list>(fun () -> importItems share items)
                    with ex ->
                        report (Locale.Text($"Не удалось прочитать документы: {LocalText.error ex.Message}", $"Could not read the documents. {LocalText.error ex.Message}"))
                        return []
            finally
                for item in items do item.Dispose()
        }

    /// Show only finished files. The user chooses each export destination in Android.
    let browse (top: TopLevel) (panel: DockPanel) (path: string) =
        let status = panel.FindControl<TextBlock>("DocumentStatus") |> nonNull
        let list = panel.FindControl<ListBox>("Documents") |> nonNull
        let save = panel.FindControl<Button>("SaveDocument") |> nonNull
        let close = panel.FindControl<Button>("CloseDocuments") |> nonNull
        let options = EnumerationOptions(RecurseSubdirectories = true, AttributesToSkip = (FileAttributes.ReparsePoint ||| FileAttributes.Hidden))
        let names =
            Directory.EnumerateFiles(path, "*", options)
            |> Seq.map (fun file -> Path.GetRelativePath(path, file))
            |> Seq.filter (fun name -> not (name.StartsWith(".relaydo-", StringComparison.Ordinal)))
            |> Seq.sort |> Seq.toArray
        status.Text <- if names.Length = 0 then (Locale.Text("Пока нет файлов", "No files yet")) else (Locale.Text("Выберите файл для сохранения", "Select a file to save"))
        list.ItemsSource <- names
        list.SelectedIndex <- if names.Length = 0 then -1 else 0
        save.IsEnabled <- names.Length > 0
        let export () =
            task {
                match list.SelectedItem with
                | :? string as name ->
                    save.IsEnabled <- false
                    try
                        try
                            let! target = top.StorageProvider.SaveFilePickerAsync(FilePickerSaveOptions(SuggestedFileName = Path.GetFileName name))
                            match target with
                            | null -> ()
                            | file ->
                                use file = file
                                use input = File.OpenRead(Path.Combine(path, name))
                                use! output = file.OpenWriteAsync()
                                do! input.CopyToAsync(output)
                                do! output.FlushAsync()
                                status.Text <- (Locale.Text("Файл сохранён", "File saved"))
                        with ex -> status.Text <- LocalText.error ex.Message
                    finally save.IsEnabled <- true
                | _ -> ()
            }
        save.Command <- CommunityToolkit.Mvvm.Input.AsyncRelayCommand(fun () -> export () :> Task)
        close.Command <- CommunityToolkit.Mvvm.Input.RelayCommand(fun () -> panel.IsVisible <- false)
        panel.IsVisible <- true
