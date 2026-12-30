module Relaydo.Core.Tests.ExtensionTests

open System
open System.IO
open System.Text.Json.Nodes
open System.Threading
open System.Threading.Tasks
open Xunit
open Relaydo.Core
open Relaydo.Core.Tests.TestNodes
open Relaydo.Extensions
open Relaydo.Platform.Desktop

let private broker (device: TestNode) actions =
    ExtensionService(device.Node, actions, testLoggerFactory.CreateLogger "extensions")

[<Fact>]
let ``a terminal calls only granted actions of an independent local service`` () =
    task {
        use hostDir = new TestDirectory()
        use clientDir = new TestDirectory()
        use host = new TestNode(hostDir.Path, "Host")
        use client = new TestNode(clientDir.Path, "Terminal")
        use stop = new CancellationTokenSource()
        let service = ActionService "example.text"
        let mutable calls = 0
        service.Add("count", "Count", JsonValue.Create("example"), fun call _ ->
            Interlocked.Increment(&calls) |> ignore
            Assert.Equal(client.Id, call.Caller)
            Task.FromResult<JsonNode | null>(JsonValue.Create(call.Input.GetString() |> nonNull |> String.length)))
        service.Add("other", "Other", null, fun _ _ -> failwith "not granted")
        let running = service.RunAsync(hostDir.Path, freePort (), stop.Token)
        try
            let manifest = hostDir.File("extensions/example.text.json")
            do! waitUntil "SDK ready" (TimeSpan.FromSeconds 10.) (fun () -> File.Exists manifest || running.IsCompleted)
            if running.IsCompleted then do! running
            let load () = DesktopExtensions.Load(hostDir.Path, Action<string>(fun file -> failwith file))
            let actions = load ()
            let! direct = actions[0].InvokeAsync(client.Id, "\"test\"", stop.Token)
            Assert.Equal("4", direct)
            calls <- 0
            let api = broker host actions
            let terminal = broker client [||]
            do! host.StartAsync()
            do! client.StartAsync()
            let! _ = pairByCode host client
            let! empty = terminal.ListAsync host.Id
            Assert.Empty empty
            let count = actions[0].Descriptor
            let denied action =
                Assert.ThrowsAsync<RpcException>(fun () -> terminal.InvokeAsync(host.Id, action, "\"hello\"") :> Task)
            let! refused = denied count
            Assert.Equal(Relaydo.Protocol.RpcStatus.Forbidden, refused.Status)
            Assert.Equal(0, calls)
            api.SetAllowed(client.Id, count, true)
            let! visible = terminal.ListAsync host.Id
            Assert.Equal<ExtensionAction list>([count], visible)
            let! _ = denied actions[1].Descriptor
            let! result = terminal.InvokeAsync(host.Id, visible.Head, "\"Привет\"")
            Assert.Equal("6", result)
            Assert.Equal(1, calls)
            let saved = PeerStore(hostDir.File "peers.json", FileKeyStore(hostDir.File "keys"))
            Assert.Contains(count.Key, (saved.TryFind client.Id).Value.ExtensionGrants)

            let config = (JsonNode.Parse(File.ReadAllText manifest) |> nonNull).AsObject()
            config["token"] <- JsonValue.Create(String('0', 64))
            File.WriteAllText(manifest, config.ToJsonString())
            let invalidToken = (load ())[0]
            let! _ = Assert.ThrowsAsync<InvalidDataException>(fun () ->
                invalidToken.InvokeAsync(client.Id, "{}", stop.Token) :> Task)
            config["certificateSha256"] <- JsonValue.Create(String('0', 64))
            File.WriteAllText(manifest, config.ToJsonString())
            let replaced = (load ())[0]
            Assert.NotEqual<string>(count.Key, replaced.Descriptor.Key)
            let! _ = denied replaced.Descriptor
            let! _ = Assert.ThrowsAnyAsync<Net.Http.HttpRequestException>(fun () ->
                replaced.InvokeAsync(client.Id, "\"test\"", stop.Token) :> Task)
            Assert.Equal(1, calls)
            api.SetAllowed(client.Id, count, false)
            let! _ = denied count
            Assert.Equal(1, calls)
        finally
            stop.Cancel()
        do! running
    }

[<Fact>]
let ``invalid and conflicting local manifests fail closed`` () =
    use dir = new TestDirectory()
    let directory = Directory.CreateDirectory(dir.File "extensions")
    let write name (contents: string) = File.WriteAllText(Path.Combine(directory.FullName, name + ".json"), contents)
    let manifest =
        """{"api":1,"id":"example","port":47474,"token":"TOKEN","certificateSha256":"PIN","actions":[{"id":"test","title":"Test"}]}"""
            .Replace("TOKEN", String('a',64)).Replace("PIN", String('b',64))
    write "broken" "{"
    write "future" (manifest.Replace("\"api\":1", "\"api\":2"))
    write "duplicate" (manifest.Replace("\"api\":1", "\"api\":1,\"api\":1"))
    write "one" manifest
    let errors = ResizeArray<string>()
    let load () = DesktopExtensions.Load(dir.Path, Action<string>(errors.Add))
    Assert.Single(load ()) |> ignore
    Assert.Equal(3, errors.Count)
    write "two" manifest
    Assert.Empty(load ())

[<Fact>]
let ``revoking an action cancels a running call and isolates its errors`` () =
    task {
        use hostDir = new TestDirectory()
        use clientDir = new TestDirectory()
        use host = new TestNode(hostDir.Path, "Host")
        use client = new TestNode(clientDir.Path, "Terminal")
        let entered = TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
        let cancelled = TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
        let action = { Id = "demo.wait"; Title = "Wait"; Revision = String('a',64); Example = "{}"; Mode = "call"; Choices = "{}"; Ui = "{}"; Shared = false }
        let handler =
            { new IExtensionAction with
                member _.Descriptor = action
                member _.InvokeAsync(_, _, cancellation) =
                    task {
                        entered.SetResult()
                        try
                            do! Task.Delay(Timeout.Infinite, cancellation)
                            return "{}"
                        with :? OperationCanceledException ->
                            cancelled.SetResult()
                            return failwith "private service detail"
                    } }
        let api = broker host [|handler|]
        let terminal = broker client [||]
        do! host.StartAsync()
        do! client.StartAsync()
        let! _ = pairByCode host client
        api.SetAllowed(client.Id, action, true)
        let pending = terminal.InvokeAsync(host.Id, action, "{}")
        do! entered.Task.WaitAsync(TimeSpan.FromSeconds 5.)
        let! _ = Assert.ThrowsAsync<RpcException>(fun () -> terminal.InvokeAsync(host.Id, action, "{}") :> Task)
        api.SetAllowed(client.Id, action, false)
        do! cancelled.Task.WaitAsync(TimeSpan.FromSeconds 3.)
        let! failure = Assert.ThrowsAsync<RpcException>(fun () -> pending :> Task)
        Assert.DoesNotContain("private service detail", failure.Message)
    }

[<Fact>]
let ``packages require a trusted publisher and monotonic signed updates`` () =
    use dir = new TestDirectory()
    use manager = new PackageManager(dir.Path)
    use signer = Security.Cryptography.ECDsa.Create(Security.Cryptography.ECCurve.NamedCurves.nistP256)
    use stranger = Security.Cryptography.ECDsa.Create(Security.Cryptography.ECCurve.NamedCurves.nistP256)
    Directory.CreateDirectory manager.Catalog |> ignore
    let exe = dir.File "sample"
    File.WriteAllText(exe, "sample payload")
    let pack name version key =
        let path = Path.Combine(manager.Catalog, name + ".relaydo")
        let publisher = SignedPackage.Pack("example.text", version, Runtime.InteropServices.RuntimeInformation.RuntimeIdentifier, exe, path, key)
        let entry = manager.Scan(false, Action<string>(fun _ -> ())) |> Array.find (fun e -> e.Path = path)
        entry, publisher
    let installed () = manager.Scan(true, Action<string>(fun _ -> ()))
    let first, pin = pack "one" "1.0.0" signer
    Assert.Throws<InvalidDataException>(fun () -> manager.Install(first, "bad")) |> ignore
    manager.Install(first, pin)
    Assert.Single(installed ()) |> ignore
    let other, another = pack "other" "1.1.0" stranger
    Assert.Throws<InvalidDataException>(fun () -> manager.Install(other, another)) |> ignore
    let second, _ = pack "two" "1.1.0" signer
    manager.Install(second, pin)
    Assert.Throws<InvalidDataException>(fun () -> manager.Install(first, pin)) |> ignore
    let corrupt, _ = pack "broken" "2.0.0" signer
    File.AppendAllText(corrupt.Path, "changed")
    Assert.Throws<InvalidDataException>(fun () -> manager.Install(corrupt, pin)) |> ignore
    let active = Assert.Single(installed ())
    Assert.Equal(Version(1,1,0), active.Package.Version)
    manager.Uninstall active
    Assert.Empty(installed ())

[<Theory>]
[<InlineData(false)>]
[<InlineData(true)>]
let ``streams and event rules deliver data and stop after revocation`` (viaRelay: bool) =
    task {
        use hostDir = new TestDirectory()
        use clientDir = new TestDirectory()
        use host = new TestNode(hostDir.Path, "Host")
        use client = new TestNode(clientDir.Path, "Terminal")
        use relayDir = new TestDirectory()
        use relay = new TestNode(relayDir.Path, "Relay")
        use stop = new CancellationTokenSource()
        let service = ActionService "example.live"
        let producerStopped = TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
        let mutable calls = 0
        service.Add("count", "Count", JsonObject(), fun _ _ ->
            Interlocked.Increment(&calls) |> ignore
            Task.FromResult<JsonNode | null>(JsonValue.Create "triggered"))
        service.AddStream("timer", "Tick", JsonObject(), StreamHandler(fun _ emit ct ->
            task {
                do! emit.Invoke(JsonValue.Create "tick")
                try do! Task.Delay(Timeout.Infinite, ct)
                finally producerStopped.TrySetResult() |> ignore
            }), true)
        service.AddStream("work", "Work", JsonObject(), StreamHandler(fun _ emit _ ->
            task {
                for i in 1 .. 7 do do! emit.Invoke(JsonValue.Create i)
            }))
        service.AddStream("legacy", "Legacy", JsonObject(), StreamHandler(fun _ emit _ ->
            task {
                for part in ["При"; "вет\n"; "\"мир\" "; @"C:\new\code"; " 🎉"] do do! emit.Invoke(JsonValue.Create part)
            }))
        let ui = JsonNode.Parse("""{"version":1,"children":[],"chat":{"bind":"prompt","placeholder":"Спросить"},"submit":"Send"}""") |> nonNull
        service.AddStream("chat", "Chat", JsonNode.Parse("""{"prompt":""}"""), StreamHandler(fun call emit _ ->
            task {
                if call.Input.GetProperty("prompt").GetString() = "Continue" then
                    let messages = call.Input.GetProperty("history")
                    do! emit.Invoke(JsonValue.Create(messages[0].GetProperty("content").GetString()))
                else
                    for part in ["Доб";"рый "; "день!"] do do! emit.Invoke(JsonValue.Create part)
            }), ui = ui.AsObject())
        service.SetChoicesProvider("chat", Func<_,_>(fun _ ->
            Task.FromResult((JsonNode.Parse("""{"model":["local"]}""") |> nonNull).AsObject())))
        let running = service.RunAsync(hostDir.Path, freePort (), stop.Token)
        let until = waitUntil "extension operation" (TimeSpan.FromSeconds 8.)
        try
            do! until (fun () -> File.Exists(hostDir.File "extensions/example.live.json") || running.IsCompleted)
            if running.IsCompleted then do! running
            let api = broker host (DesktopExtensions.Load(hostDir.Path, Action<string>(fun file -> failwith file)))
            let terminal = broker client [||]
            let engine = AutomationService(client.Node, terminal, clientDir.Path, testLoggerFactory.CreateLogger "rules")
            do! host.StartAsync()
            do! client.StartAsync()
            if viaRelay then
                do! relay.StartAsync()
                let! _ = pairByCode relay host
                let! _ = pairByCode relay client
                relay.Node.SetPermissions(client.Id, Permission.defaults ||| Permission.Relay)
                let offer = host.Node.OpenPairingOffer()
                let link = Relaydo.Protocol.PairingLink.tryParse offer.Link |> Result.defaultWith failwith
                let! _ = client.Node.PairWithLinkAsync(Relaydo.Protocol.PairingLink.toUri { link with EndPoints = [relay.EndPoint] })
                Assert.True((client.Node.TryGetSession host.Id).Value.IsRelayed)
                for action in api.Actions do api.SetAllowed(relay.Id, action, true)
                let! hidden = terminal.ListAsync host.Id
                Assert.Empty hidden
            else
                let! _ = pairByCode host client
                ()
            for action in api.Actions do api.SetAllowed(client.Id, action, true)
            let! actions = terminal.ListAsync host.Id
            let find mode = actions |> List.find (fun action -> action.Mode = mode)
            let chat = actions |> List.find (fun a -> a.Title = "Chat")
            Assert.True((ExtensionLayout.tryRead chat).IsSome)
            let! choices = engine.LoadChoicesAsync(host.Id, chat)
            Assert.Equal("""{"model":["local"]}""", choices)
            let! localChoices = api.InvokeAsync(host.Id, chat, """{"op":"choices"}""")
            Assert.Equal(choices, localChoices)
            let response = engine.Start(host.Id, chat, """{"prompt":"Hi"}""")
            do! until (fun () -> not response.IsRunning)
            Assert.False(response.Failed)
            Assert.Equal("Добрый день!", response.Output)
            let hostEngine = AutomationService(host.Node, api, hostDir.Path, testLoggerFactory.CreateLogger "host")
            let request (owner: AutomationService) op id count input =
                owner.Shared.RequestAsync(host.Id, chat, op, id, count, input, 0)
            let read owner id = request owner "read" id 0 ""
            let waitReply owner id =
                task {
                    let mutable page = Unchecked.defaultof<SharedPage>
                    for _ in 1..100 do
                        if obj.ReferenceEquals(page,null) || page.Busy then
                            do! Task.Delay 40
                            let! data = read owner id
                            page <- data
                    Assert.False(page.Busy)
                    return page
                }
            let! created = request hostEngine "send" Guid.Empty 0 """{"prompt":"Первый вопрос"}"""
            let! local = waitReply hostEngine created.Id
            Assert.Equal("Добрый день!", local.Turns.Head.Answer)
            Assert.False(chat.Shared)
            let! denied = Assert.ThrowsAsync<RpcException>(fun () -> read engine created.Id :> Task)
            Assert.Equal(Relaydo.Protocol.RpcStatus.Forbidden, denied.Status)
            api.SetShared(client.Id, chat, true)
            let! refreshed = terminal.ListAsync host.Id
            Assert.True((refreshed |> List.find (fun a -> a.Title = "Chat")).Shared)
            let! remote = request engine "latest" Guid.Empty 0 ""
            Assert.Equal(created.Id, remote.Id)
            let! _ = request engine "send" remote.Id 1 """{"prompt":"Continue"}"""
            let! _ = Assert.ThrowsAsync<RpcException>(fun () -> request engine "send" remote.Id 1 """{"prompt":"stale"}""" :> Task)
            let! continued = waitReply hostEngine remote.Id
            Assert.Equal(2, continued.Count)
            Assert.Equal("Первый вопрос", continued.Turns[1].Answer)
            let! _ = Assert.ThrowsAsync<RpcException>(fun () -> request engine "delete" remote.Id 2 "" :> Task)
            api.SetShared(client.Id, chat, false)
            let! _ = Assert.ThrowsAsync<RpcException>(fun () -> read engine remote.Id :> Task)
            hostEngine.Stop()
            let restored = AutomationService(host.Node, api, hostDir.Path, testLoggerFactory.CreateLogger "restored")
            let! saved = waitReply restored remote.Id
            Assert.Equal(2, saved.Count)
            let! deleted = request restored "delete" remote.Id 2 ""
            Assert.Empty deleted.Chats
            restored.Stop()
            let legacy = engine.Start(host.Id, actions |> List.find (fun a -> a.Title = "Legacy"), "{}")
            do! until (fun () -> not legacy.IsRunning)
            Assert.Equal("Привет\n\"мир\" C:\\new\\code 🎉", legacy.Output)
            let work = engine.Start(host.Id, actions |> List.find (fun a -> a.Title = "Work"), "{}")
            do! until (fun () -> not work.IsRunning)
            Assert.Equal(String.Join(Environment.NewLine, [1 .. 7]), work.Output)
            let timer, count = find "events", find "call"
            engine.Configure(host.Id, count, timer.Key, Some timer, "{}")
            do! until (fun () -> calls = 1)
            let subscription = engine.Find(host.Id, count.Key).Value
            do! until (fun () -> subscription.Output.Contains "triggered")
            api.SetAllowed(client.Id, timer, false)
            do! until (fun () -> not subscription.IsRunning)
            do! producerStopped.Task.WaitAsync(TimeSpan.FromSeconds 3.)
            engine.Configure(host.Id, count, "", None, "")
            Assert.True(engine.Rule(host.Id, count.Key).IsNone)
            engine.Stop()
        finally
            stop.Cancel()
        do! running
    }

[<Fact>]
let ``a saved connection trigger fires once after terminal restart`` () =
    task {
        use hostDir = new TestDirectory()
        use terminalDir = new TestDirectory()
        use host = new TestNode(hostDir.Path, "Host")
        let mutable calls = 0
        let descriptor =
            { Id = "demo.connect"; Title = "Connect"; Revision = String('b', 64)
              Example = "{}"; Mode = "call"; Choices = "{}"; Ui = "{}"; Shared = false }
        let handler =
            { new IExtensionAction with
                member _.Descriptor = descriptor
                member _.InvokeAsync(_, input, _) =
                    Assert.Equal("42", input)
                    Interlocked.Increment(&calls) |> ignore
                    Task.FromResult "true" }
        let api = broker host [|handler|]
        let engine (client: TestNode) =
            AutomationService(client.Node, broker client [||], terminalDir.Path, testLoggerFactory.CreateLogger "rules")
        do! host.StartAsync()
        let first = new TestNode(terminalDir.Path, "Terminal")
        do! first.StartAsync()
        let! _ = pairByCode host first
        api.SetAllowed(first.Id, descriptor, true)
        let initial = engine first
        initial.Configure(host.Id, descriptor, "connected", None, "42")
        initial.Stop()
        do! (first :> IAsyncDisposable).DisposeAsync()
        do! waitUntil "disconnected" (TimeSpan.FromSeconds 5.) (fun () -> host.Node.Status first.Id <> Online)
        use next = new TestNode(terminalDir.Path, "Terminal")
        let restored = engine next
        do! next.StartAsync()
        do! waitUntil "connection rule" (TimeSpan.FromSeconds 10.) (fun () -> calls > 0)
        let run = restored.Find(host.Id, descriptor.Key).Value
        do! waitUntil "completed" (TimeSpan.FromSeconds 5.) (fun () -> not run.IsRunning)
        Assert.Equal("true", run.Output)
        Assert.Equal(1, calls)
        restored.Stop()
    }

[<Fact>]
let ``catalog selects the current platform and rejects insecure package links`` () =
    let feed url =
        let text =
            """{"api":1,"packages":[{"runtime":"other"},{"id":"demo","version":"1.0.0","runtime":"RID","url":"URL"}]}"""
                .Replace("RID", Runtime.InteropServices.RuntimeInformation.RuntimeIdentifier).Replace("URL", url)
        PackageFeed.Parse(Text.Encoding.UTF8.GetBytes text)
    let item = Assert.Single(feed "https://example.org/demo.relaydo")
    Assert.Equal("demo", item.Id)
    Assert.Throws<InvalidDataException>(fun () -> feed "http://example.org/demo" |> ignore) |> ignore
    Assert.Throws<InvalidDataException>(fun () -> feed "file:///test" |> ignore) |> ignore

[<Fact>]
let ``extension widgets bind only declared fields once and reject executable content`` () =
    let action =
        { Id = "demo.form"; Title = "Demo"; Revision = String('a',64); Example = """{"name":"","enabled":true}"""
          Mode = "call"; Choices = "{}"
          Shared = false
          Ui = """{"version":1,"submit":"Run","children":[{"type":"section","label":"A","children":[{"type":"row","children":[{"type":"field","bind":"name","label":"Name"},{"type":"field","bind":"enabled","label":"Enabled"}]}]}]}""" }
    Assert.True((ExtensionLayout.tryRead action).IsSome)
    for ui in [ action.Ui.Replace("enabled","name"); action.Ui.Replace("enabled","other")
                action.Ui.Replace("row","script"); action.Ui.Replace("1","2"); "{}" ] do
        Assert.True((ExtensionLayout.tryRead { action with Ui = ui }).IsNone)

let private translatedAction =
    { Id = "demo.chat"; Title = "Demo"; Revision = String('a',64); Example = """{"tone":"neutral","prompt":""}"""
      Mode = "stream"; Choices = """{"tone":["neutral","friendly"]}"""; Shared = false
      Ui = """{
        "version":1,"dynamicChoices":true,
        "submit":"Go","submit.ru":"Начать","submit.en":"Send",
        "chat":{"bind":"prompt","placeholder":"Message","placeholder.ru":"Текст"},
        "children":[
          {"type":"text","text":"Help","text.en":"Instructions"},
          {"type":"section","label":"Options","label.ru":"Настройки","children":[
            {"type":"field","type.ru":"script","bind":"tone","bind.ru":"prompt",
             "label":"Tone","label.ru":"Стиль","label.en":"Style"}
          ]}
        ]}""" }

[<Fact>]
let ``localized ui resolves display text per key and keeps widget types and parameter names`` () =
    let expected submit hint caption section field =
        Some { Submit = submit; Chat = Some("prompt", hint); DynamicChoices = true
               Widgets = [ Caption caption; Section(section, [ Field("tone", field, false) ]) ] }
    let source = expected "Go" "Message" "Help" "Options" "Tone"
    Assert.Equal(source, ExtensionLayout.tryRead translatedAction)
    Assert.Equal(source, ExtensionLayout.tryReadLocalized "fr" translatedAction)
    Assert.Equal(expected "Начать" "Текст" "Help" "Настройки" "Стиль", ExtensionLayout.tryReadLocalized "ru" translatedAction)
    Assert.Equal(expected "Send" "Message" "Instructions" "Options" "Style", ExtensionLayout.tryReadLocalized "en" translatedAction)

[<Fact>]
let ``localized ui requires original text and validates even inactive translations`` () =
    let ui = translatedAction.Ui
    for invalid in [ ui.Replace("\"submit\":\"Go\",", "")
                     ui.Replace("\"Начать\"", "null")
                     ui.Replace("Текст", "")
                     ui.Replace("Instructions", "Invalid\\ncaption")
                     ui.Replace("Настройки", String('я', 161))
                     ui.Replace("\"Style\"", """{"type":"script"}""") ] do
        let action = { translatedAction with Ui = invalid }
        Assert.True((ExtensionLayout.tryRead action).IsNone)
        Assert.True((ExtensionLayout.tryReadLocalized "en" action).IsNone)
        Assert.True((ExtensionLayout.tryReadLocalized "ru" action).IsNone)

[<Fact>]
let ``chat context keeps the newest complete turns that fit a stream request`` () =
    let body = ExtensionLayout.withHistory """{"prompt":"Привет"}""" ["old",String('ю', 9000); "q","answer"]
    let history = ((JsonNode.Parse body |> nonNull).AsObject()["history"] |> nonNull).AsArray()
    Assert.Equal(2, history.Count)
    Assert.Equal("q", (nonNull history[0]).AsObject()["content"] |> string)
    Assert.Equal("answer", (nonNull history[1]).AsObject()["content"] |> string)
    Assert.Throws<InvalidOperationException>(fun () ->
        ExtensionLayout.withHistory ("{\"prompt\":\"" + String('я',6000) + "\"}") [] |> ignore) |> ignore

[<Fact>]
let ``plugin conversations survive restart and stay isolated by pairing and action`` () =
    use dir = new TestDirectory()
    let load () = PluginChats(dir.Path, "pc", "first", "chat@key")
    let store = load ()
    let reply answer =
        let run = ActionRun()
        run.Append answer
        run.Finish()
        run
    store.Record("Первый", reply "Привет\nмир")
    store.New()
    Assert.Empty store.Current.Turns
    store.Record("Второй", reply "Ответ")
    let reopened = load ()
    Assert.Equal(2, reopened.All.Length)
    let first = reopened.All |> List.find (fun c -> c.Title = "Первый")
    reopened.Open first
    Assert.Equal("Привет\nмир", (snd reopened.Current.Turns.Head).Output)
    Assert.Empty(PluginChats(dir.Path, "pc", "second", "chat@key").All)
    Assert.Empty(PluginChats(dir.Path, "pc", "first", "other@key").All)
    reopened.DeleteCurrent()
    Assert.Equal("Второй", (load ()).All.Head.Title)

[<Fact>]
let ``catalog pins identity and selects the newest eligible package`` () =
    let rid = Runtime.InteropServices.RuntimeInformation.RuntimeIdentifier
    let item id url = FeedItem(id, Version(2,0,0), rid, Uri(url: string))
    let url = "https://github.com/VladislavKresov/Relaydo/releases/download/test/plugin.relaydo"
    let selected = PluginCatalog.Select [| item "local.ollama" "https://example.org/a"; item "untrusted" url |]
    Assert.Equal<FeedItem[]>(PluginCatalog.Bundled(), selected)
    Assert.Throws<InvalidDataException>(fun () -> PluginCatalog.Publisher "untrusted" |> ignore) |> ignore
    if rid = "win-x64" then
        let update = item "local.ollama" url
        Assert.Equal(update, Assert.Single(PluginCatalog.Select [|update|]))

[<Fact>]
let ``headings emphasis and fenced code are distinct spans`` () =
    let spans = Relaydo.Views.ReplyMarkup.parse "# Тема\r\n## **Название**\n*курсив* и `code`\n```fs\n# **literal**\n```"
    Assert.Equal(1, spans[0].Heading)
    Assert.Equal("Тема", spans[0].Text)
    Assert.True(spans |> Seq.exists (fun s -> s.Heading = 2 && s.Style = Relaydo.Views.ReplyMarkup.Strong))
    Assert.True(spans |> Seq.exists (fun s -> s.Style = Relaydo.Views.ReplyMarkup.Emphasis && s.Text = "курсив"))
    Assert.True(spans |> Seq.exists (fun s -> s.Style = Relaydo.Views.ReplyMarkup.Code && s.Text = "# **literal**"))
