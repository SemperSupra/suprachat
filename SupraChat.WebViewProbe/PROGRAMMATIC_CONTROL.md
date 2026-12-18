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
| `terminal/stop` | `session`, `attempt` | Request Stop. Poll `terminal/read` for `Stopped` and `stop_verified`. |

Use the `attempt` from the browser acknowledgement when starting or stopping
the terminal. A normal completion is verified when the terminal reports
`Exited`, exit code zero, `effect_observed`, and `sequence_verified`.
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
