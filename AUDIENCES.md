# SupraChat human / automation / agent contract

Contract review date: 2026-11-28. Runtime acceptance is recorded separately.

SupraChat is one capability product with three first-class interaction shells. No audience gets a separate backend or divergent capability implementation.

## Audience invariant

| Audience | Primary shell | Contract |
| --- | --- | --- |
| Human | `SupraChat` desktop GUI | discoverable desktop navigation, first-party ChatGPT product view, Agent Lab, native OS integrations |
| Automation | `SupraChat.Automation` | deterministic JSON on stdout, diagnostics on stderr, stable exit codes, no token material |
| Agent | `SupraChat.Automation stdio` | line-delimited JSON-RPC 2.0 over stdin/stdout, explicit methods and typed errors |

Accessibility is a cross-cutting fourth invariant: keyboard/screen-reader users, automation, and agents must receive equivalent semantic access to consequential state and actions. See `ACCESSIBILITY.md`.

All three shells reuse:
- the same local SIWC credential store;
- the same Responses implementation;
- the same bundled Codex app-server runtime;
- the same capability/authority boundaries;
- the same platform-specific adapters.

Interactive OAuth remains a human authorization boundary. After authorization, automation and agents may use the saved local grant according to its scopes.

## Automation CLI

Each ordinary command writes one JSON result to stdout. Persistent `stdio` and
`trace-session` modes use JSON lines and may emit multiple messages. Diagnostics
stay on stderr. The `capabilities` result describes protocol limits; `help`
lists the existing CLI commands.

Use `suprachat-cli help <command>` or `suprachat-cli <command> --help` for focused
help. These forms describe the command without invoking it, including commands
that otherwise start authorization or change state. Help retains JSON output
so both people and programs can inspect it. Put `--help` immediately after the
command; a later `--help` token can be the literal value of an input option.

Common commands:

```text
SupraChat.Automation capabilities
SupraChat.Automation doctor
SupraChat.Automation auth-status
SupraChat.Automation models
SupraChat.Automation respond --model <id> --input <text> [--web-search]
SupraChat.Automation responses-raw --model <id> [--body <json>]
SupraChat.Automation codex-rpc --method <method> [--params <json>]
SupraChat.Automation stdio
```

For `responses-raw`, JSON may be supplied on stdin when `--body` is omitted.

Exit codes:
- `0`: success;
- `2`: usage / invalid parameters / unsupported machine method;
- `3`: local authorization or ChatGPT-plan scope required;
- `4`: runtime/upstream execution failure.

Credential/token values are never emitted.

## Agent stdio protocol

Start:

```text
SupraChat.Automation stdio
```

Each stdin line is one JSON-RPC 2.0 request object. This transport profile does
not accept batch arrays. Parameters, when present, are a named JSON object;
omit `params` or use `{}` for methods that take no arguments. A request ID may
be a string, number or explicit null and is echoed without reinterpretation.
Use a non-null unique ID when a result or failure must be observed.

Each stdout line is a response or a server notification. Valid requests without
an `id` are notifications and receive no response, including on failure. Clients
must distinguish responses by `id` from asynchronous `responses/ws/event` and
`codex/event` notifications. Stdout never contains the startup diagnostic.

Common methods (use `capabilities/read` for the complete current list):
- `capabilities/read`
- `doctor/read`
- `auth/status`
- `models/list`
- `responses/create`
- `responses/raw`
- `codex/request`
- `accessibility/read`
- `accessibility/preferences/read`
- `accessibility/preferences/write`

Example:

```json
{"jsonrpc":"2.0","id":1,"method":"capabilities/read"}
```

Typed error example:

```json
{"jsonrpc":"2.0","id":1,"error":{"code":-32000,"message":"No local ChatGPT authorization is available.","data":{"type":"AUTH_REQUIRED"}}}
```

The machine protocol deliberately does not auto-approve Codex server requests, bypass interactive consent, or manufacture authority. Agent capability and agent authority remain separate.

Protocol failures use the standard JSON-RPC numeric classes while preserving
the existing application identifier in `error.data.type`:

| Numeric code | Meaning | Typical `data.type` |
| --- | --- | --- |
| `-32700` | Invalid JSON input | `PARSE_ERROR` |
| `-32600` | Invalid request envelope, version, method or ID type | `INVALID_REQUEST` |
| `-32601` | Unknown method | `METHOD_NOT_FOUND` |
| `-32602` | Invalid method parameters | `INVALID_PARAMS` |
| `-32000` | Application refusal or unavailable authority/capacity | Existing typed application error, such as `AUTH_REQUIRED` or `BUSY` |
| `-32001` | Runtime or upstream failure | `FAILED` |

Malformed envelopes are rejected before dispatch. A failed request does not
terminate the stdio session. These corrections follow the advertised
[JSON-RPC 2.0 contract](https://www.jsonrpc.org/specification); clients should
use the numeric class together with `data.type` when deciding how to recover.

`responses/create` and `responses/raw` may run concurrently, up to eight pending
requests. Other methods remain serialized, so a pending call can delay reading
subsequent commands. End-of-input waits for pending owned requests and then
closes session transports. For a running owned stream, inspect `trace/streams`,
prepare `control/preview`, and apply the reviewed `control/apply` action. Local
cancellation does not prove that a remote provider stopped processing. These
limits are exposed in `capabilities.protocol` so clients do not infer stronger
cancellation or concurrency guarantees.

## Platform UX/DX

### Windows

Human:
- Start Menu entry;
- optional Desktop shortcut;
- optional Alt+Space companion summon/toggle, disabled by default and explicitly enabled in Settings;
- `suprachat://` protocol;
- Open With integration for Agent Lab attachment types;
- Add/Remove Programs uninstall.

Automation/agent:
- installed `SupraChat.Automation.exe`;
- installer exposes a command shim / PATH entry when qualified;
- same stdio JSON-RPC surface as other platforms.

### macOS

Human target:
- normal `SupraChat.app` application bundle;
- `suprachat://` URL handling;
- Finder/open-file integration where supported.
- app-menu Settings and Command+Comma open a separate settings window; complete native menu and assistive-technology acceptance remain to be qualified.

Automation/agent:
- packaged `SupraChat.Automation` binary;
- user-installable command shim;
- same stdio JSON-RPC contract.

### Linux

Human target:
- per-user desktop entry;
- `x-scheme-handler/suprachat`;
- supported file/MIME association where qualified.

Automation/agent:
- `~/.local/bin/suprachat` command for the automation shell;
- GUI command remains separately addressable;
- same stdio JSON-RPC contract.

## DX rules

1. Human-readable UX must never be the only way to inspect a capability.
2. Machine-readable output must never require scraping GUI text.
3. Agent integration must not require shell-screen scraping or hidden browser cookies.
4. Every feature added to the core should answer: how does a human discover it, how does automation invoke/inspect it, and how does an agent invoke/inspect it?
5. When an interaction is intrinsically human (OAuth consent, destructive approval, sensitive permission), machine shells return a typed boundary state instead of bypassing it.
6. Machine schemas are versioned. Breaking changes require a new schema/method version rather than silent reinterpretation.
7. CI must exercise all three audience shells on every packaged desktop target. Native assistive-technology acceptance requires its own recorded task evidence; a build or machine-contract pass cannot substitute for it.


## Accessibility parity

Every capability review must record four access paths, not three:
- human GUI;
- accessible human GUI (keyboard + assistive technology semantics);
- automation JSON;
- agent JSON-RPC.

A control that exists only visually is incomplete. A machine method with no discoverable human/accessibility equivalent is also incomplete unless it is intentionally machine-only and documented as such.

Stable Avalonia automation IDs are part of the product contract because they serve both assistive technology and UI-automation qualification. Dynamic status must be exposed through live regions and structured machine state rather than color or position alone.

`accessibility/read` reports declared requirements and explicit qualification
status. `DECLARED_NOT_NATIVE_VERIFIED` means native assistive-technology task
acceptance has not been established by this response. Existing schema names
and capability fields remain stable; qualification scope, evidence requirements
and limitations are additive.

Preference reads expose saved values. CLI/RPC preference writes return
`saved_for_next_window_start`; they do not inspect or control a running GUI.
See `ACCESSIBILITY.md` for scale, motion, appearance and the optional Windows
companion-shortcut setting. Companion registration is off by default; the
machine receipt distinguishes a saved preference from actual registration and
reports whether the current platform supports the feature.

## Machine regression checks

Build the automation project, then run:

```text
python3 tools/audience-dx/verify.py -- dotnet /absolute/path/SupraChat.Automation.dll
```

The checks exercise the actual process protocol, help without invocation,
malformed envelopes, request-ID preservation, notification silence and standard
typed errors. On Linux, an isolated `XDG_DATA_HOME` also permits saved-preference
validation and CLI/RPC round trips. Other platforms report that mutation check
as skipped unless separately tested in a disposable user profile. The suite
does not use credentials or network operations and does not qualify native UI,
screen-reader behavior, provider execution or remote cancellation.
