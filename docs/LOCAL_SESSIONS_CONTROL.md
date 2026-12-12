# Local Windows Sessions control

Select a session in the desktop **Sessions** tab. Choose **Enable local
controls** and copy the endpoint displayed next to it. Use the existing
SupraChat machine executable from the same Windows sign-in.

```powershell
SupraChat.Automation.exe sessions-local-read --endpoint <name>
SupraChat.Automation.exe sessions-local-show --endpoint <name> --session <id> --pane split
```

The read response reports the session ID, pane, native WebView readiness and
visibility, and terminal visibility and process phase. The exit code is
available for an owned completed command. Pass the session ID from that
response to show `ledger`, `split`, `webui`, or `terminal`.
The command ID changes with each terminal launch in the selected session.
Clients can associate later phase and output observations with that launch.

The same desktop projection is available over the agent's JSON-RPC stdio.

```json
{"jsonrpc":"2.0","id":1,"method":"sessions/local/read","params":{"endpoint":"<name>"}}
{"jsonrpc":"2.0","id":2,"method":"sessions/local/show","params":{"endpoint":"<name>","session":"<id>","pane":"webui"}}
```

Access expires on disable, selection change, Sessions tab exit, or window
close. Re-enabling creates a fresh endpoint. The pipe checks the account and
authentication session of the Windows peer.

## Coordinate text across the panes

Select **Allow pane text access** before enabling local controls. Text access
applies to the selected session and expires with the endpoint. For WebUI
operations, bind the session to its ChatGPT conversation URL and display that
conversation in the paired WebUI pane.

| CLI command | JSON-RPC method | Behavior |
| --- | --- | --- |
| `sessions-local-webui-read` | `sessions/local/webui/read` | Read the bound conversation's composer and latest visible assistant reply. Streaming completion is unknown. |
| `sessions-local-webui-stage` | `sessions/local/webui/stage` | Stage text in an empty composer when its revision still matches. A focused composer is reserved for the human using it. |
| `sessions-local-terminal-read` | `sessions/local/terminal/read` | Read the session's terminal draft and the tail of its last observed command output. |
| `sessions-local-terminal-stage` | `sessions/local/terminal/stage` | Stage one line in the session's empty terminal draft. The human can use **Paste Draft** and **Run** in the terminal. |

All four methods require `endpoint` and the selected `session`. Both stage
methods also require the `revision` returned by a read on that surface and
the proposed `text`. For CLI staging, pass `--revision` and supply text on
stdin. A stale revision or occupied draft requires a fresh read and a new
decision. Machine calls and the human UI work against the same panes. An ACP
or MCP adapter can forward the typed calls through JSON-RPC stdio.

After a WebUI or terminal stage is dispatched, a lost or invalid reply can
return `DRAFT_STATE_UNKNOWN`. The equivalent result for changing the paired
pane is `PANE_STATE_UNKNOWN`. CLI and JSON-RPC report that the request may
have changed the desktop. Read the affected surface before deciding whether
to repeat it. While the browser task is settling, text reads and
additional stage requests return `WEBUI_DRAFT_IN_FLIGHT`. The structural
diagnostic stays available. Read the composer again after settlement and use
the new revision to decide whether to stage.

The host returns bounded text with a truncation flag. Staging changes the
local draft. Sending a prompt and starting or stopping a shell process
through machine interfaces require the owner and session authority in issue #195.
