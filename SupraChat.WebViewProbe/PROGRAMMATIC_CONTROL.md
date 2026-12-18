# Programmatic WebUI and terminal fixture

The Windows probe exposes a JSON-RPC session over inherited stdin and stdout.
It drives an in-private native WebView2 on a disposable loopback page and a
local `SessionTerminalHost`. The two share a fixture session and a witnessed
attempt. The terminal runs one fixed file-witness action per launch, either
to completion or until stopped.

Build and run the external client in an interactive Windows test guest.

```powershell
dotnet build SupraChat.WebViewProbe/SupraChat.WebViewProbe.csproj -c Release
./tools/local/Test-SupraChatProgrammaticPairedControl.ps1 -ReceiptPath ./paired-control.json
```

An independent client starts
`dotnet SupraChat.WebViewProbe/bin/Release/net10.0-windows/SupraChat.WebViewProbe.dll --stdio-control`
with both streams redirected. Read the `control/ready` notification for the
session ID and method list. Send one UTF-8 JSON object per line with
`jsonrpc: "2.0"`, an integer `id`, a `method`, and the listed `params`.
Read each reply before sending the next request. Close stdin to end the session.

| Method | Parameters | Result |
| --- | --- | --- |
| `webui/read` | `session` | Current fixture state and accepted attempt, when available. |
| `webui/activate` | `session` | Activate the fixture button and read back the response through WebView, server and trace. The server refuses replay. |
| `terminal/run` | `session`, `attempt`, `mode` | Launch the fixed action for the accepted attempt. `complete` exits naturally. `hold` makes the process available for a Stop test. |
| `terminal/read` | `session` | Process phase, exit code if available, file-effect readback and trace verification. |
| `terminal/stop` | `session`, `attempt` | Request Stop. Poll `terminal/read` for `LocalExitAfterStop` and `local_exit_after_stop_observed`. |

Use the `attempt` from the browser acknowledgement when starting or stopping
the terminal. A normal completion is verified when the terminal reports
`Exited`, exit code zero, `effect_observed`, and `sequence_verified`.
After Stop, the fixture verifies shell exit and both output boundaries.
Descendant shutdown stays unverified and `stop_verified` remains false.
The fixture rejects a foreign session, stale attempt, extra parameters, and a
second terminal launch. There is a bounded session lifetime and frame size.

The fixture admits no provider credentials, arbitrary JavaScript or shell
commands. Signed-in provider control and authenticated owner admission remain
separate production qualification gates under issue #195.

## Capture the plaintext application protocol

Pass a fresh directory to the external test driver to collect the application
messages alongside its completion and Stop trials.

```powershell
./tools/local/Test-SupraChatProgrammaticPairedControl.ps1 `
    -ReceiptPath ./paired-control.json `
    -ProtocolCaptureDirectory ./paired-plaintext
```

`complete.json` and `hold.json` contain the accepted-shape JSON-RPC request
lines and emitted reply lines, the loopback HTTP action request and reply
bodies, the Terminal's exact synthetic stdout line, and independent file
readback. The capture omits HTTP headers and the fixture nonce. The plaintext
mode uses fixed loopback content and a disposable WebView profile.

Each receipt uses a single monotonic clock for recorder observations. The
WebUI HTTP response supplies an attempt identifier. The native browser
witness and the external controller's terminal launch bind to that attempt.
Independent native stream and event identifiers preserve observed browser,
launch and process exit order. The test verifies the file effect, stdout,
natural exit or verified Stop, and refusal of a replay. Recorder order is
the order the host observed the evidence. It does not resolve intervals
inside either runtime.

## Detect and review composer drift

The Windows Sessions endpoint exposes `sessions/local/webui/diagnose`
over JSON-RPC, and `sessions-local-webui-diagnose` in the CLI. Use the
selected session's endpoint and session ID with local controls enabled.
The WebView stays bound to that session's ChatGPT conversation. The response
classifies the composer as ready, missing, ambiguous, unavailable, or blocked
by a modal. It carries candidate counts and the viewport class and works
with pane text access disabled.

Run the watcher alongside the desktop to sample this capability:

```powershell
./tools/local/Watch-SupraChatWebUiDrift.ps1 -AutomationDll $automationDll `
    -Endpoint $endpoint -Session $session -OutputDirectory ./webui-drift
```

By default the watcher samples every 15 seconds for 120 samples. It writes
an incident after two matching actionable observations and deduplicates
the result by structure and adapter hash. A missing composer with no
other candidate and a visible modal remain health observations only.
The incident contains no conversation URL, draft, reply, raw DOM, or
arbitrary selector values.

Each live watch also writes a `*.coverage.json` receipt with aggregate
counts and the adapter hash. `COMPLETE` means every requested sample
returned a composer classification other than unavailable. `PARTIAL`
means at least one sample yielded that evidence. `NONE` includes runs
where the pane stayed hidden or the composer stayed unavailable. Check
`watch_completed` separately. The receipt contains no session identifier,
endpoint, raw response, or pane text.

Add `-SubmitToChatGPT` to ask the locally signed-in Codex CLI, in a fresh
ephemeral session, to review the incident and the checked-out adapter
source. It saves a structured diagnosis, candidate diff and regression
test proposal. The watcher writes proposals as data. A coding worker
can take the proposal into a draft branch for the normal fixture and
live-layout review before release. Gemini can review the same incident
and adapter source as an independent reviewer. The probe's synthetic
missing-composer receipt can be passed as `-ProbeReceipt` in place of
the three live endpoint arguments.

## Observe both desktop panes and follow Terminal output

With local Sessions controls and pane text access enabled, call
`sessions/local/panes/read` with `endpoint` and `session`. Its CLI
equivalent is `sessions-local-panes-read --endpoint <name> --session <id>`.
The result includes the selected session, the Terminal draft and output
tail, and the WebUI draft and latest visible reply when available.
`web_ui_status` explains a WebUI observation failure, such as a missing
conversation binding. The Terminal result remains available in that case.
This is one selected-session response with sequential observations of
the two panes. The visible reply does not carry a completion guarantee.

Use the returned `state.terminal_command_id` to read incremental output:

```text
sessions-local-terminal-output --endpoint <name> --session <id> --command <id> --cursor 0
```

The JSON-RPC method `sessions/local/terminal/output` takes `endpoint`,
`session`, `command_id` and a numeric `cursor`. Start at zero and pass
`terminal_output.next_cursor` to resume. Cursors count UTF-16 code units.
`more` reports buffered data beyond this page. The command phase and page
are sampled together, so a client can finish once it reaches a settled
phase with no buffered data remaining. `gap` reports a cursor before
retained output after a user clears the buffer. A replacement command
invalidates the previous command ID.

These observation methods leave both drafts and the execution controls
untouched. The existing stage commands continue to prepare local review
buffers.
