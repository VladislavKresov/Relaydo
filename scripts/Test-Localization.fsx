// Run from the repository root with dotnet fsi scripts/Test-Localization.fsx.
#load "../src/Relaydo.UI/Strings.fs"
open System
open System.IO
open System.Text.RegularExpressions
open System.Xml.Linq

let ui = Path.Combine(__SOURCE_DIRECTORY__, "../src/Relaydo.UI")
let catalog = Relaydo.Strings.catalog
let keys = catalog |> Seq.map (fun (key, _, _) -> key) |> Set.ofSeq
if keys.Count <> catalog.Length then failwith "Duplicate string keys"
for key, ru, en in catalog do
    if [ key; ru; en ] |> List.exists String.IsNullOrWhiteSpace then
        failwithf "Missing key or translation for '%s'" key
    if Regex.IsMatch(en, "[А-Яа-яЁё]") then failwithf "Untranslated English label for %s" key

let labels =
    [ for file in Directory.EnumerateFiles(Path.Combine(ui,"Views"), "*.axaml") do
          for element in XDocument.Load(file).Descendants() do
              for attribute in element.Attributes() do
                  let value = attribute.Value
                  let resource = Regex.Match(value, @"^\{DynamicResource L\.([A-Za-z0-9]+)\}$")
                  if resource.Success then yield resource.Groups[1].Value
                  // A language name must remain readable regardless of the current selection.
                  elif value <> "Русский" && Regex.IsMatch(value, "[А-Яа-яЁё]") then
                      failwithf "%s has a hard-coded UI label %s" file value ]
let used = Set.ofList labels
if used <> keys then
    failwithf "Missing translations %A. Unused keys %A." (used - keys) (keys - used)
printfn "Checked %d bindings and %d RU/EN label pairs." labels.Length keys.Count