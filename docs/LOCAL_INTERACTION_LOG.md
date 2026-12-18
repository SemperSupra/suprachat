# Local interaction log

Open **Interaction log** from the Sessions workbench.

- Select a session and open **Add exchange** to paste a WebUI prompt and its response. Use **Load last terminal exchange** to review the selected session's most recent completed command and retained output. You can edit the text before saving. Terminal output that was cleared, clipped, or edited is marked partial.
- Choose **Coworking**, **Other**, or **Unclassified**. Enter a shared work-item reference such as `suprachat#123` to find related exchanges across sessions. Classifications can be updated from **Saved exchanges** without editing the saved text.
- Save a reviewed exchange explicitly. Entries persist on this device under the OS user profile's SupraChat application data in `interaction-log`. They are unencrypted local JSON files. The interaction log is separate from the metadata trace and workbench export.

WebUI entries are user-supplied. The log does not observe browser traffic, credentials, or signed-in history. It can be opened without selecting a session to read saved entries. Saving a new exchange requires a selected session so its origin is recorded.
