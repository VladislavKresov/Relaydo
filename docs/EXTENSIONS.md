# Relaydo API v1

See [Native plugin screens](PLUGIN-UI.md) for declarative forms, responsive layouts and the Ollama chat example.

An extension runs as a separate desktop service. Relaydo owns device discovery, pairing, session encryption, relay routing, permissions and remote calls. The service receives a local HTTPS request for one declared action. A paired terminal builds a form from the action example and renders results or live updates. Only the executing computer needs the service.

## Try the WordCount extension

1. Build Relaydo from this branch with .NET 10. Run the [sample](../samples/WordCount/Program.cs) from the repository root. On Windows, use `dotnet run --project samples/WordCount -- "$env:LOCALAPPDATA\Relaydo"`. For an isolated profile, pass the same absolute directory as Relaydo's `--data-dir`.
2. Leave the service running. It creates a private identity and publishes its manifest after binding port 48721. Start or restart Relaydo. Open **Plugins → Built-in → Extension information** to see the number of local actions and the manifest directory. Check the Relaydo log for rejected files.
3. Pair two devices running API-capable builds. On the host, open the terminal’s card in **Devices**, select **Access** and grant `example.text.count`. Grants default to off for every pairing, including existing devices.
4. On the terminal, open **Apps** and select **Count words** on the host. You can also open the host’s device card and refresh the list under **Apps and actions**. Input `{"text":"one two three"}` returns `{"words":3}`. Try revoking the grant and running the cached action again.
5. To uninstall, revoke the grants, stop the service, remove its manifest and restart Relaydo. Remove its private identity files if retiring the installation. This manual mode is useful during development. For distribution, see signed packages below.

## Build a service

Reference [Relaydo.Extensions.csproj](../sdk/Relaydo.Extensions/Relaydo.Extensions.csproj) from an independent .NET 10 project with the ASP.NET Core runtime. The SDK handles the listener, certificate, credential, manifest and routing. A handler receives the authenticated device fingerprint, a request ID, a JSON value and a cancellation token.

```csharp
var service = new ActionService("org.example.weather");
service.Add("read", "Read temperature", new JsonObject { ["room"] = "office" },
    async (call, cancellation) =>
    {
        var room = call.Input.GetProperty("room").GetString();
        if (room != "office") throw new ArgumentException("Unknown room");
        var value = await sensor.ReadCelsiusAsync(cancellation);
        return new JsonObject { ["celsius"] = value };
    });
await service.RunAsync(profileDirectory, 48722, stoppingToken);
```

Here `sensor` is the developer's integration. Validate input, authorize resources within the action and use separate actions for operations that need different permissions. Copy or clone the input before retaining it beyond the callback. Use application-level idempotency keys for operations with side effects. Cancellation is cooperative. A timeout or disconnect can leave the outcome unknown. Relaydo makes no application-level retry.

## Language-independent local contract

Read on desktop startup from `<profile>/extensions/*.json`. Use UTF-8 without a BOM and publish via atomic rename. The following template uses placeholders. Generate credentials independently for each installation.

```json
{
  "api": 1,
  "id": "example.text",
  "port": 48721,
  "certificateSha256": "<64 hex digits, SHA-256 of DER leaf certificate>",
  "token": "<64 hex digits from 32 random bytes>",
  "actions": [
    { "id": "count", "title": "Count words", "example": { "text": "Hello Relaydo" } }
  ]
}
```

- Plugin IDs contain up to 64 characters. Each dot-separated component matches `[a-z][a-z0-9_-]{0,30}`. An action ID uses one component. The full name joins the two with a dot. Keep names stable. Titles contain 1–100 UTF-16 code units without control characters. The optional JSON example defaults to `{}` and fits in 1 KiB. Examples are visible to authorized terminals.
- Use one manifest per plugin, up to 64 KiB each. Conflicting plugin IDs are rejected as a group. Keep at most 64 manifests and 64 actions total per profile. Unsupported major versions, malformed manifests and duplicate JSON properties are rejected. Only the first 65 matching files are inspected.
- Listen exclusively on IPv4 loopback on a dedicated port from 1024 through 65535. Accept `POST /relaydo/v1/invoke` with `Content-Type: application/json`. Require `Authorization: Bearer <token>` before dispatch. Compare in constant time. Relaydo pins the exact TLS leaf certificate to the manifest digest, including self-signed certificates. The pin is the trust anchor. Proxies, cookies and redirects are disabled.
- The body is a JSON object such as `{"api":1,"requestId":"edeeeae185634ccaa8afb497aa8c0bdb","caller":"SHA256:…","action":"example.text.count","input":{"text":"Hello Relaydo"}}`. Request IDs are 32 lowercase hex digits. Treat the caller as an opaque identity. Accept only declared actions. Unknown optional fields may be ignored.
- Return HTTP 200 with `Content-Type: application/json` and one UTF-8 JSON value. Use a non-200 status for failure. Relaydo withholds service error details from peers. For expected business outcomes, return a documented JSON result. Inputs are limited to 32 KiB and results to 64 KiB, depth 32. The broker allows one concurrent request for each ordinary action, up to four for each stream action and four total, with a 10-second service deadline and a 15-second terminal deadline. Stream and event actions use short, caller-scoped polling requests.

## Trust and compatibility

The service runs with its OS account's privileges. Install only trusted services. A local process with access to the profile can read credentials and potentially bypass device permissions. Protect the profile with OS permissions. Keep `extensions` and `extension-state` private and outside shared folders, downloads and source control. The SDK keeps the private key and bearer secret in the latter directory. Rotate the key and token together if compromised and restart the host. A manifest revision identifies configuration, not the service binary or its publisher.

Permissions are stored on the host per pairing, full action name and SHA-256 of the exact manifest bytes. Any edit, including whitespace, produces a different revision. Restoring an old manifest can restore its prior grants. Revoke before removal or rollback. Renewing a pairing clears grants. Revocation cancels the local request and blocks subsequent calls. Already committed changes may persist. Relaydo logs grant changes and invocation metadata. Plugins should avoid logging secrets and arguments.

The remote protocol advertises `extensions/1` when a desktop has actions. `extensions.v1.list` takes an empty payload and returns an array of permitted descriptors with `id`, `title`, `revision`, a JSON-encoded string `example` and optional `mode` and `choices`. `extensions.v1.invoke` takes `key` (full name plus `@` plus revision) and `input` (JSON-encoded string) and returns raw JSON. Both calls run through existing paired sessions. Local credentials and endpoints stay on the host. A stale descriptor cannot invoke a different revision. Older peers keep their existing capabilities. Breaking protocol changes require a new major capability and route. Give incompatible business operations new action IDs.

| Platform | Role and default profile |
| --- | --- |
| Windows | Host and terminal. `%LOCALAPPDATA%\Relaydo` |
| macOS | Desktop host and terminal code. `~/Library/Application Support/Relaydo` |
| Linux | Desktop host and terminal code. `$XDG_DATA_HOME/relaydo` or `~/.local/share/relaydo` |
| Android and iOS | Foreground terminal through the shared UI and core. No local manifest loader or SDK runtime. |

Windows is the verified desktop target. Remaining platforms need device testing and distribution builds. API v1 uses the existing request/response transport for calls, incremental results and subscriptions. Use the same or a newer terminal build for live actions.

## Forms, background work and events

A flat example object with up to 32 primitive fields produces editable controls. Property names become labels. Strings and numbers use text input, booleans use switches, and a string can declare a dropdown through an optional `choices` object such as `{"pace":["normal","fast"]}`. Include the initial value among its choices. Nested and non-object examples use the JSON editor. The controls guide entry. Validate the received input in the handler.

For a long operation, call `AddStream` with an async handler that awaits `emit(value)` for each JSON frame. Pass `events: true` to expose an event source. See [WordCount](../samples/WordCount/Program.cs) for a progress stream and a periodic event. Standard actions default to `mode: "call"`. The other modes are `stream` and `events`.

The same authenticated invoke endpoint transports the following inputs. The host checks the same action grant on every call.

| Input | Response |
| --- | --- |
| `{"op":"start","input":{"steps":15}}` | `{"job":"opaque-id"}` |
| `{"op":"poll","job":"opaque-id"}` | `{"frames":[{"step":1}],"state":"running"}` |
| `{"op":"cancel","job":"opaque-id"}` | `{"state":"cancelled"}` |
| `{"op":"cancelAll"}` | Stops this caller's jobs for this action on revocation |

Only the initiating caller and action may poll or cancel a job. End states are `complete`, `cancelled` and `failed`. Delivery uses bounded polling, with no replay after a lost response. The SDK permits eight concurrent producers, 32 retained jobs, 16 queued frames per job, four frames per response and 8 KiB per frame. An idle lease expires after 45 seconds, checked every five seconds. Cancellation is cooperative. Services should observe the token during work and between frames.

The terminal keeps running jobs when the device page closes and retains the latest 65,536 characters of output. Disconnecting ends the subscription. Jobs run in memory. Terminating Relaydo or its service can interrupt work.

### Configure a rule

1. On the host, grant the terminal both the event source and the target command. For WordCount, grant `example.text.tick` and `example.text.count`.
2. On the terminal, fetch actions and edit the target's parameters. Expand Automation and select the timer event. Save the rule. The terminal subscribes using the event source's example and invokes the command with the saved parameters on each tick, at most once per second.
3. Choose On connection to run once when the peer connects. Choose Manual and save to remove the rule. Stop ends the current run. A saved rule can start again when the device reconnects.

Rules are local to the terminal, scoped to the pairing and exact action revisions. Each target has one rule. An event triggers a normal action on the same host. Event payloads appear in output. The command receives the user's fixed input. Keep secrets out of saved inputs, which are stored in the profile's `automations.json`. The terminal must be running and connected. Mobile subscriptions require the foreground app.

## Built-in catalog

On Windows x64, open **Plugins → Catalog** and click **Install** next to Ollama Chat. The same card offers **Update** when a newer version is available. Restart Relaydo to activate the change, then open **Apps** to launch the chat. Review the action grants after updates. The service runs with your OS privileges.

Relaydo ships with a baseline package listing and pins the trusted signing key per plugin ID. On first opening the catalog and on refresh it reads the latest published plugins.json asset among the 30 most recent GitHub releases. Only supported IDs, platforms and repository URLs qualify. The package must pass signature, digest, publisher, ID, version and runtime checks. Publisher changes and downgrades are rejected. The separate third-party section retains manual trust verification.

## Shared chat access

Relaydo advertises `extensions.chat.v1` for hosted chat layouts. The action listing includes `sharedChat: true` only for an authorized peer. The host checks both grants on every shared request and constructs the history input. Revoking the action also clears its shared history grant. The existing streaming plugin API works for local, shared and private conversations. See [chat layouts](PLUGIN-UI.md) for storage and access details.

## Signed desktop packages

A managed plugin is a self-contained executable accepting its private profile directory as the only argument. Publish one package per runtime. Supported targets are win, linux and osx on x64 or arm64. The service must write its matching manifest within eight seconds and use an available loopback port. Each build has an isolated profile. Managed services run with the current user's OS privileges. Signing authenticates the signing key and payload. Evaluate the publisher before installation.

Generate the publisher key once and store it privately outside your checkout. The command prints its public SHA-256 fingerprint. Distribute that fingerprint independently through a trusted channel.

```powershell
dotnet run --project sdk/Relaydo.Pack -- keygen C:\Private\publisher.pem
dotnet publish samples/WordCount -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o artifacts/service
dotnet run --project sdk/Relaydo.Pack -- pack C:\Private\publisher.pem example.text 1.0.0 win-x64 artifacts/service/WordCount.exe WordCount.relaydo
```

The packer signs the format, plugin ID, three-part numeric version, runtime and SHA-256 payload digest with ECDSA. The package begins with a 1024-byte ASCII header padded with spaces. Its seven LF-separated fields are `relaydo-1`, ID, version, runtime, uppercase payload digest, base64 public key (SPKI) and base64 signature (P1363 over the first five fields joined with LF, SHA-256). The binary follows, up to 192 MiB.

Open **Plugins → Catalog → Local packages**, select **Open folder**, copy the package there and select **Refresh list**. To download a package instead, expand **External catalog**, enter the HTTPS address of the publisher’s JSON feed and select **Load catalog**. Select **Download** for the package you want, then open **Local packages** to install it. Feed links are untrusted metadata. The downloader checks the signed package against the requested ID, runtime and version before adding it to the local catalog.

```json
{
  "api": 1,
  "packages": [
    {
      "id": "example.text",
      "runtime": "win-x64",
      "version": "1.0.0",
      "url": "https://example.org/releases/WordCount.relaydo"
    }
  ]
}
```

Feeds are limited to 128 KiB and 128 entries. Enter the independently obtained fingerprint for first installation. Subsequent updates require the same publisher and a higher version. Restart Relaydo to apply installations, updates or removals. Each profile supports up to 16 managed services. Updating the service changes its private profile when its binary changes. Review and grant actions for the new manifest. Uninstall removes the installed package and retains service state and the original catalog download. Revoke permissions before removal to avoid restoring an old grant on reinstall.
