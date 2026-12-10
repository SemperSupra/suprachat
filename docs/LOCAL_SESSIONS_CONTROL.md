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

The same desktop projection is available over the agent's JSON-RPC stdio.

```json
{"jsonrpc":"2.0","id":1,"method":"sessions/local/read","params":{"endpoint":"<name>"}}
{"jsonrpc":"2.0","id":2,"method":"sessions/local/show","params":{"endpoint":"<name>","session":"<id>","pane":"webui"}}
```

Access expires on disable, selection change, Sessions tab exit, or window
close. Re-enabling creates a fresh endpoint. The pipe checks the account and
authentication session of the Windows peer. No terminal output, command text,
paths, WebUI content or account credentials are returned. The endpoint exposes
presentation and lifecycle observation. Provider actions and terminal execution
through machine interfaces require the owner and session authority in issue #195.
