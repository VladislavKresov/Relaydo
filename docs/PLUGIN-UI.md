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
- Use up to 8 KiB per UI, 48 widgets, four levels, 32 fields and 160 characters per label. Keep the whole manifest under 64 KiB. Stream string frames are decoded as JSON strings once and appended verbatim, including on legacy clients' forms. Other JSON frames are printed on separate lines.
- Add `"chat":{"bind":"prompt","placeholder":"Message…"}` to a stream layout to bind a string field to the pinned composer. Remove its regular field widget. Reserve `history` for Relaydo. The action receives other form fields, the current prompt and an array of previous messages in order, e.g. `[{"role":"user","content":"Hi"},{"role":"assistant","content":"Hello"}]`. Accept missing history from legacy clients.
- On the plugin host, open Devices and select a local chat app. No pairing is needed there. Shared chats belong to the host profile and action revision. Any paired device with both the action grant and the separate shared history grant can read and continue **all** shared chats for that action. Only the host can delete them. The host or sender can stop a reply. Generation continues on the host if the terminal disconnects.
- Private conversations stay on the terminal, scoped to the peer, pairing and action revision. Opening a private chat never imports it into the shared list. Both stores use plaintext JSON under `plugin-chats`. Protect the profile and keep it outside shared directories. A manifest revision change starts a separate history.
- Select an earlier chat by its first question and timestamp to resume it. New chat starts an empty conversation. Only the most recent 20 successful turns that fit the 32 KiB envelope are included in a request. Failed and interrupted replies are excluded. Changing the model or role continues the selected conversation.
- Completed replies render Markdown headings, emphasis, bullet points, inline code and fenced code. Links and HTML stay inert.

## Dynamic choices

Stream layouts can opt in with `"dynamicChoices":true`. Register an SDK `SetChoicesProvider` for the stream. Relaydo calls the authorized action with `{"op":"choices"}` when the screen opens or the user requests a refresh. Return a JSON object mapping selector fields to arrays of 1–100 labels (up to 128 characters each) and an optional `_status` string. Keep valid defaults in the manifest for older clients. Validate selections again on invocation.

## Local Ollama example

On Windows install [Ollama Chat](EXTENSIONS.md#signed-desktop-packages) through Plugins and restart Relaydo. Alternatively run `dotnet run --project samples/OllamaChat -- "$env:LOCALAPPDATA\Relaydo"` before starting Relaydo. Use only one instance on port 48723. Version 1.1 registers before contacting Ollama. Start Ollama with a local model and refresh the chat parameters. The [example](../samples/OllamaChat/Program.cs) reads up to 64 [local models](https://docs.ollama.com/api/tags) sorted by size and streams [chat completions](https://docs.ollama.com/api/chat) from IPv4 loopback on port 11434. Auto uses the smallest local model.

After upgrading from 1.0.1, review and re-enable `local.ollama.chat` on each paired device and optionally enable shared history. The package revision changes once and previous conversations remain in the old scope. Adding a model or skill does not change this revision. On the phone, open the PC, refresh Commands and choose Ollama.

### Host workspace

Open Plugins → Ollama Chat → «Навыки и MCP». The managed service receives a directory scoped to publisher and plugin ID via `RELAYDO_WORKSPACE`. Standalone launches default to `ollama-workspace` in the supplied profile. Use the chat refresh button after edits.

- Create `skills/Reviewer/SKILL.md` containing instructions for the model. The directory name appears in the menu. Up to 64 skills, each at most 16 KiB, are supported. YAML front matter is skipped. Scripts and references are not executed. Keep secrets out of instructions. Authorized clients can select these skills and the model may disclose their contents.
- Optionally copy `mcp.example.json` to `mcp.json` and edit the endpoint and allowed tool names. For example, `{"url":"http://127.0.0.1:8080/mcp","tools":["get_weather"]}`. Run a trusted [Streamable HTTP](https://modelcontextprotocol.io/specification/2025-11-25/basic/transports) server separately. Use one IPv4 loopback endpoint. Remove the file to disable tools.
- Choose one tool and a [tool-capable model](https://docs.ollama.com/capabilities/tool-calling). Discovery is automatic. Each execution requires a fresh Windows host confirmation showing the caller ID, endpoint, tool and arguments. Only approve expected requests. Refusal or 60 seconds of inactivity prevents execution. At most one tool call per prompt. Tool output goes to the model and may be included in the shared conversation.
