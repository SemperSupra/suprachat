# Native controller timing experiment

Use the R117 comparator as the starting point. On one Windows runner and WebView2 runtime version, compare keeping the parent, destroying while creation is pending, and destroying after a usable controller is confirmed. Rotate the treatment order so each arm takes each position once.

Require complete evidence in every trial. The predicted outcomes are a usable controller for the keep arm, E_ABORT for the pending-destruction arm, and usable completion before parent removal for the ready-destruction arm. Report cleanup independently. Use a fresh process and synthetic profile for each trial.

The native comparator observes the actual controller task. SupraChat exposes environment and navigation stages, which cannot directly timestamp that task. The result can qualify the native timing contrast while the exact product callback remains unresolved.
