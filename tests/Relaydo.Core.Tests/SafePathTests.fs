module Relaydo.Core.Tests.SafePathTests

open System
open System.Diagnostics
open System.IO
open Xunit
open Relaydo.Core

let private ok (r: Result<'T, string>) =
    match r with
    | Ok v -> v
    | Error e -> failwith $"unexpected error: {e}"

let private isError (r: Result<'T, string>) =
    match r with
    | Ok _ -> false
    | Error _ -> true

[<Theory>]
[<InlineData("report.pdf", "report.pdf")>]
[<InlineData("CON", "_CON")>]
[<InlineData("nul.txt", "_nul.txt")>]
[<InlineData("com1", "_com1")>]
[<InlineData("LPT9.log", "_LPT9.log")>]
[<InlineData("a:b*c?.txt", "a_b_c_.txt")>]
[<InlineData("name. . ", "name")>]
[<InlineData("..", "_")>]
[<InlineData(".", "_")>]
[<InlineData("", "_")>]
[<InlineData("tab\there", "tab_here")>]
[<InlineData("файл.txt", "файл.txt")>]
let ``sanitizeName makes names creatable everywhere`` (input: string, expected: string) =
    Assert.Equal(expected, SafePath.sanitizeName input)

[<Fact>]
let ``sanitizeName keeps names within 255 UTF-8 bytes and keeps the extension`` () =
    let long = String('я', 300) + ".txt"
    let result = SafePath.sanitizeName long
    Assert.True(Text.Encoding.UTF8.GetByteCount result <= 255)
    Assert.EndsWith(".txt", result)

[<Fact>]
let ``sanitizeRelative cannot climb out`` () =
    Assert.Equal<string list>([ "_"; "_"; "etc"; "passwd" ], ok (SafePath.sanitizeRelative "../../etc/passwd"))
    Assert.Equal<string list>([ "abs"; "path" ], ok (SafePath.sanitizeRelative "/abs/path"))
    Assert.Equal<string list>([ "C_"; "Windows"; "win.ini" ], ok (SafePath.sanitizeRelative @"C:\Windows\win.ini"))
    Assert.Equal<string list>([ "a"; "b" ], ok (SafePath.sanitizeRelative "./a//b/."))
    Assert.True(isError (SafePath.sanitizeRelative "/./"))

[<Theory>]
[<InlineData("..")>]
[<InlineData("a/../b")>]
[<InlineData("a//b")>]
[<InlineData("/a")>]
[<InlineData("a/")>]
[<InlineData(@"a\b")>]
[<InlineData("a/./b")>]
[<InlineData("CON")>]
[<InlineData("dir/aux.txt")>]
[<InlineData("a:b")>]
[<InlineData("C:/Windows")>]
[<InlineData("trailing.")>]
[<InlineData("nul\u0000byte")>]
let ``validateRelative refuses unsafe shared-folder paths`` (path: string) =
    Assert.True(isError (SafePath.validateRelative path), path)

[<Fact>]
let ``validateRelative accepts normal paths`` () =
    Assert.Equal<string list>([], ok (SafePath.validateRelative ""))
    Assert.Equal<string list>([ "Фото"; "2024 лето"; "img 1.jpg" ], ok (SafePath.validateRelative "Фото/2024 лето/img 1.jpg"))

[<Fact>]
let ``resolveUnder stays inside the root`` () =
    use dir = new TestDirectory()
    let root = Path.Combine(dir.Path, "shared")
    Directory.CreateDirectory(Path.Combine(root, "sub")) |> ignore
    Assert.Equal(Path.Combine(root, "sub", "x.txt"), ok (SafePath.resolveUnder root [ "sub"; "x.txt" ]))
    Assert.True(isError (SafePath.resolveUnder root [ ".."; "outside.txt" ]))
    // "shared2" starts with "shared" but is another folder.
    Assert.True(isError (SafePath.resolveUnder root [ ".."; "shared2"; "x" ]))

/// Creates a directory link: a symbolic link, or a junction on Windows without the symlink privilege.
/// None when the OS allows neither (the test then checks nothing).
let private tryLinkDirectory (link: string) (target: string) =
    try
        Directory.CreateSymbolicLink(link, target) |> ignore
        true
    with _ when OperatingSystem.IsWindows() ->
        let psi = ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"", UseShellExecute = false, CreateNoWindow = true)
        use p = Process.Start psi |> nonNull
        p.WaitForExit()
        Directory.Exists link

[<Fact>]
let ``links leading out of the root are refused, links inside are fine`` () =
    use dir = new TestDirectory()
    let root = Path.Combine(dir.Path, "shared")
    let outside = Path.Combine(dir.Path, "secret")
    Directory.CreateDirectory(Path.Combine(root, "real")) |> ignore
    Directory.CreateDirectory outside |> ignore
    File.WriteAllText(Path.Combine(outside, "key.txt"), "secret")
    File.WriteAllText(Path.Combine(root, "real", "ok.txt"), "ok")
    if tryLinkDirectory (Path.Combine(root, "escape")) outside
       && tryLinkDirectory (Path.Combine(root, "inside")) (Path.Combine(root, "real")) then
        Assert.True(isError (SafePath.resolveUnder root [ "escape"; "key.txt" ]))
        Assert.True(isError (SafePath.resolveUnder root [ "escape" ]))
        Assert.Equal(Path.Combine(root, "inside", "ok.txt"), ok (SafePath.resolveUnder root [ "inside"; "ok.txt" ]))

        let folder = { Id = "f"; Name = "shared"; Path = root; Access = FolderAccess.AllPaired; Writable = false }
        let listing = ok (SharedFolderAccess.list folder "")
        let names = listing.Entries |> List.map (fun e -> e.Name)
        Assert.DoesNotContain("escape", names)
        Assert.Contains("inside", names)
        Assert.True(isError (SharedFolderAccess.list folder "escape"))
        let files = ok (SharedFolderAccess.collect folder [ "" ])
        Assert.DoesNotContain(files, fun f -> f.FullPath.Contains "secret")

[<Fact>]
let ``uniqueName never reuses an existing name`` () =
    use dir = new TestDirectory()
    File.WriteAllText(dir.File "a.txt", "")
    File.WriteAllText(dir.File "a (1).txt", "")
    Directory.CreateDirectory(dir.File "Photos") |> ignore
    Assert.Equal("a (2).txt", SafePath.uniqueName dir.Path "a.txt" (fun _ -> false))
    Assert.Equal("Photos (1)", SafePath.uniqueName dir.Path "Photos" (fun _ -> false))
    Assert.Equal("b (1).txt", SafePath.uniqueName dir.Path "b.txt" (fun n -> n = "b.txt"))
    Assert.Equal("new.txt", SafePath.uniqueName dir.Path "new.txt" (fun _ -> false))

[<Fact>]
let ``shared folder listing and collection`` () =
    use dir = new TestDirectory()
    let root = Path.Combine(dir.Path, "share")
    Directory.CreateDirectory(Path.Combine(root, "docs", "deep")) |> ignore
    File.WriteAllText(Path.Combine(root, "readme.txt"), "hello")
    File.WriteAllText(Path.Combine(root, "docs", "a.txt"), "a")
    File.WriteAllText(Path.Combine(root, "docs", "deep", "b.txt"), "bb")
    let folder = { Id = "f"; Name = "share"; Path = root; Access = FolderAccess.AllPaired; Writable = false }

    let top = ok (SharedFolderAccess.list folder "")
    Assert.Equal<string list>([ "docs"; "readme.txt" ], top.Entries |> List.map (fun e -> e.Name))
    Assert.True(top.Entries.Head.IsDirectory)
    Assert.Equal(5L, top.Entries[1].Size)

    let files = ok (SharedFolderAccess.collect folder [ "docs"; "readme.txt" ])
    let paths = files |> List.map (fun f -> f.EntryPath) |> List.sort
    Assert.Equal<string list>([ "docs/a.txt"; "docs/deep/b.txt"; "readme.txt" ], paths)

    Assert.True(isError (SharedFolderAccess.collect folder [ "../share/readme.txt" ]))
    Assert.True(isError (SharedFolderAccess.list folder "missing"))
