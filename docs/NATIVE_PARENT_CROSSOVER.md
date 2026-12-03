# Native parent crossover experiment

The pinned WinForms/WebView2 comparator requests actual controller creation against a native parent and applies one treatment while the request is pending. This run holds the Windows runner and observed WebView2 runtime fixed and starts a fresh process and synthetic profile for every trial.

The sequences are keep/hide/destroy, hide/destroy/keep, and destroy/keep/hide. Each arm appears once at each position. The prediction is a usable controller for keep and hide, and E_ABORT after confirmed destruction. Record all nine trial receipts, including process exit, controller outcome, and harness observation completeness. An unexpected complete observation is divergent. A missing receipt, failed precondition, missing block identifier, or runtime drift makes the block inconclusive. Keep the original result, with no automatic retry.

This is a one-block mechanism check. It measures the native comparator with self-observation. Application fatal exit, independent UIA visibility, failure rates, and runtime-to-runtime generalization require separate evidence.
