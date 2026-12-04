# Product parent comparison

R120 compares the stable parent, the detach-only patch, and the former full window layout against the same source baseline and independent UIA observer. The former arm restores only the two pinned MainWindow files. The detach-only arm preserves current viewport and focus code.

On one Windows runner, run stable/detach-only/former, detach-only/former/stable, and former/stable/detach-only. Each condition appears three times and once at each within-sequence position. Publish a distinct executable per condition and use a fresh producer, observer and browser user-data directory override for each trial.

The stable oracle requires a complete UIA round trip without detach or fatal. Both treatment arms must record initial UIA and at least one detach. Natural exit, COM result, selection return and observer completion remain separate outcomes. A treatment survivor is a valid result. A missing oracle or unobserved treatment means the comparison is incomplete.

If only the former arm exits fatally in this block, investigate what differs in its ownership and layout path. If both treatments exit fatally, investigate common lifecycle behavior and timing. If neither exits fatally, preserve the earlier failure and the same-run non-reproduction. Runtime version and cross-image effects require separate evidence.
