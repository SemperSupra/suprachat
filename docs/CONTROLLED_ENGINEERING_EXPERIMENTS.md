# Controlled engineering experiments

Earlier iterations used matched controls for individual failures. This protocol records the factor under test, unchanged inputs, expected observations and the engineering decision before launching the run.

| Batch | Controlled change | Controls and readout | Decision rule |
| --- | --- | --- | --- |
| W9 storage | Swap only the checkpoint codec from the pinned candidate into the pinned baseline. | First run the baseline suite unmodified. Then apply the same challenge fixture to each codec. The baseline must report the specific missed refusal. The candidate must complete all strict-decoding challenges and the recovery suite. | Keep strict decoding if it refuses the challenge without changing the row and preserves known-version recovery. A different failure or a missing control makes the comparison inconclusive. |
| Unix archive checker | Swap the exact prior inline checker for the pinned extracted helper. | Apply the same synthetic CLI fixture to both. The baseline reaches the browser-refused case and fails the redaction criterion. The candidate must pass all seven cases. | Keep the helper if it preserves exit codes and emits only fixed diagnostics. Real extracted package smoke remains the separate platform gate. |

Run these batches as independent Ubuntu jobs on standard public GitHub Actions runners. Each job owns a fresh temporary worktree. Source revisions and fixture bytes are pinned. The archive job uses synthetic CLI output and the storage job uses synthetic SQLite state. Record exact experiment SHA, runner OS, job URL, and arm outcome. Report cancelled or unassigned jobs as missing.

These paired runs test deterministic mechanisms. Each arm has one execution per hosted job, with a fixed order. They do not estimate intermittent failure frequency or platform effects. For a native lifetime experiment, block on runtime version and Windows image, interleave stable-parent and detach conditions, and report controller creation outcome, fatal producer exit and observation completeness separately. Run only on an already qualified synthetic Windows venue. Define the repetition count and unstable-outcome acceptance rule before dispatch.
