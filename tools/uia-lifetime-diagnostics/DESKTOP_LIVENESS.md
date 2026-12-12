# Desktop liveness observations

Set `SUPRACHAT_DESKTOP_LIVENESS_FILE` to an absolute, unused path in a local directory
owned by the diagnostic launcher, then launch SupraChat as a child process.
The app samples its dispatcher and the last WebView2 event it observed every
500 ms. A separate background writer publishes at most 240 samples. The app
creates a fresh file and never overwrites an existing one.

Run `Measure-SupraChatDesktopLiveness.ps1` from the supervising PowerShell
process with the launcher's `System.Diagnostics.Process` handle and the sample
path. It checks process exit, the background writer's progress, and dispatcher
progress separately. The renderer field records the last event observable
through WebView2. Use `renderer_sample_fresh` to see whether the dispatcher
sampled that observation during the measurement window. The observer uses
the dispatcher tick's monotonic timestamp to exclude a delayed publication
of a sample taken before the window.

Use `renderer_event_fresh` when the WebView2 event itself must have occurred
during the measurement window. An advancing dispatcher can keep sampling a
cached renderer event. Version 2 recordings carry the source event's monotonic
time separately. For a version 1 recording, `renderer_event_time_observed` and
`renderer_event_fresh` are both false. Timestamps remain local to the recorder
and observer. These fields do not establish renderer responsiveness between
events or authorize navigation or input.

The local raw file uses process ID and start time for ownership validation.
The emitted JSON excludes those values, paths, URLs, credentials and content.
An unavailable or exhausted recording has its own status. Timeouts indicate
missing progress within the observation window. The tool performs no retry,
restart, renderer navigation or input.
