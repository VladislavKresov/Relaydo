# Native plugin screens

Pass an optional `ui: JsonObject` to `Add` or `AddStream`, or include the same object under `ui` in the action manifest. Relaydo renders it locally. The layout travels in the authorized catalog and participates in the manifest revision. A screen can invoke only its own action. No HTML, scripts, XAML, arbitrary type names, remote assets or host object bindings are evaluated. Keep credentials and local addresses out of the descriptor. Older clients ignore the layout. Unsupported layouts use the standard action form.

Example for `example: {"topic":"","tone":"neutral","notes":""}` and `choices: {"tone":["neutral","friendly"]}`

```json
{
  "version": 1,
  "children": [
    {"type":"text","text":"Prepare a draft"},
    {"type":"section","label":"Brief","children":[
      {"type":"row","children":[
        {"type":"field","bind":"topic","label":"Topic"},
        {"type":"field","bind":"tone","label":"Tone"}
      ]},
      {"type":"textarea","bind":"notes","label":"Details"}
    ]}
  ],
  "submit":"Create draft"
}
```

- The default is a vertical stack. Rows wrap with the screen width. Fields infer a toggle, selector, numeric or text editor from the example and choices. A textarea enables multiline text. Relaydo supplies navigation, host identity, submit, stop and selectable output. Bind each flat example property once.
- Use up to 8 KiB per UI, 48 widgets, four levels, 32 fields and 160 characters per label. Keep the whole manifest under 64 KiB. For actions with a UI, string frames are appended verbatim. Other JSON frames are printed on separate lines.
- Add `"chat":{"bind":"prompt","placeholder":"Message…"}` to a stream layout to bind a string field to the pinned composer. Remove its regular field widget. Reserve `history` for the terminal. The action receives other form fields, the current prompt and an array of previous messages in order, e.g. `[{"role":"user","content":"Hi"},{"role":"assistant","content":"Hello"}]`. Accept missing history from legacy clients.
- The terminal keeps up to 20 turns in the current device view in memory. It sends recent successful turns that fit the 32 KiB envelope. Changing the model or role continues that context. New chat clears the conversation. Changing devices or restarting can discard it. Plugins are responsible for any storage on the host.

## Local Ollama example

Start Ollama with at least one local model, then run `dotnet run --project samples/OllamaChat -- "$env:LOCALAPPDATA\Relaydo"` on Windows before starting Relaydo. Alternatively install a [signed package](EXTENSIONS.md#signed-desktop-packages) through Plugins and restart Relaydo. Use only one instance on port 48723. The [example](../samples/OllamaChat/Program.cs) reads [installed models](https://docs.ollama.com/api/tags) at startup and streams [chat completions](https://docs.ollama.com/api/chat) from IPv4 loopback on port 11434. It offers up to ten local models by size. Changing the list can change the manifest revision and require a new grant. The three roles are system prompts without tools or shell access.

On the PC, open the paired phone and allow `local.ollama.chat`. On the phone, open the PC, refresh Commands and choose Ollama. The phone needs only Relaydo and a foreground connection. If the operation fails, check the desktop service, available memory and model support for the requested options.
