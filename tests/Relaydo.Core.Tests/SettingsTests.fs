module Relaydo.Core.Tests.SettingsTests

open System.IO
open Xunit
open Relaydo.Core

[<Fact>]
let ``values survive a reload`` () =
    use dir = new TestDirectory()
    let path = dir.File "settings.json"
    let s = SettingsStore(path)
    s.SetString(SettingKeys.DeviceName, "Ноутбук")
    s.SetInt(SettingKeys.ListenPort, 47800)
    s.SetBool("flag", true)

    let reloaded = SettingsStore(path)
    Assert.Equal("Ноутбук", reloaded.GetString(SettingKeys.DeviceName, "x"))
    Assert.Equal(47800, reloaded.GetInt(SettingKeys.ListenPort, 0))
    Assert.True(reloaded.GetBool("flag", false))

[<Fact>]
let ``missing and mistyped keys return the fallback`` () =
    use dir = new TestDirectory()
    let s = SettingsStore(dir.File "settings.json")
    s.SetString("port", "not a number")
    Assert.Equal(1, s.GetInt("port", 1))
    Assert.Equal("d", s.GetString("absent", "d"))
    Assert.Equal(None, s.TryGetString "absent")

[<Fact>]
let ``remove deletes the key`` () =
    use dir = new TestDirectory()
    let path = dir.File "settings.json"
    let s = SettingsStore(path)
    s.SetString("k", "v")
    s.Remove "k"
    Assert.Equal(None, SettingsStore(path).TryGetString "k")

[<Fact>]
let ``a corrupt file is set aside and the store starts empty`` () =
    use dir = new TestDirectory()
    let path = dir.File "settings.json"
    File.WriteAllText(path, "{ not json")
    let s = SettingsStore(path)
    Assert.Equal(None, s.TryGetString SettingKeys.DeviceName)
    Assert.True(File.Exists(path + ".corrupt"))
    s.SetString("k", "v") // writable again
    Assert.Equal(Some "v", SettingsStore(path).TryGetString "k")

[<Fact>]
let ``plugin preferences take effect on restart and respect dependencies`` () =
    task {
        use dir = new TestDirectory()
        let settingsPath = dir.File "settings.json"
        let calls = ResizeArray<string>()
        let plugin id required dependencies =
            { Metadata =
                { Id = id
                  Name = id
                  Description = id
                  Required = required
                  Dependencies = dependencies }
              Activate = fun service ->
                  for dependency in dependencies do
                      Assert.Equal(dependency, unbox<string> (service dependency))
                  calls.Add("start " + id)
                  { Service = nonNull (box id)
                    Stop = fun () ->
                        calls.Add("stop " + id)
                        System.Threading.Tasks.Task.CompletedTask } }
        let catalog = [ plugin "folders" false [ "files" ]; plugin "files" false [ "devices" ]; plugin "devices" true [] ]
        let create () =
            PluginHost(SettingsStore settingsPath, catalog, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance)

        let host = create ()
        Assert.Equal<string>([ "start devices"; "start files"; "start folders" ], calls)
        Assert.Throws<System.InvalidOperationException>(fun () -> host.SetEnabled("devices", false)) |> ignore
        host.SetEnabled("files", false)
        Assert.True(host.IsActive "folders")
        let folderStatus = host.Plugins |> List.find (fun p -> p.Metadata.Id = "folders")
        Assert.True(folderStatus.EnabledOnRestart)
        Assert.Equal<string>([ "files" ], folderStatus.MissingDependencies)
        do! host.StopAsync()
        do! host.StopAsync()
        Assert.Equal<string>([ "stop folders"; "stop files"; "stop devices" ], calls |> Seq.skip 3)
        calls.Clear()

        let restarted = create ()
        Assert.Equal<string>([ "start devices" ], calls)
        Assert.False(restarted.IsActive "files")
        Assert.False(restarted.IsActive "folders")
        do! restarted.StopAsync()
    }
