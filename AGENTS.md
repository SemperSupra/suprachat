# SupraChat actor contract

This repository is the public product/source/CI authority for SupraChat.

First-class audiences:
- humans through native desktop and web-facing product surfaces;
- automation through stable CLI, lifecycle, diagnostics, and machine-readable receipts;
- agents through semantic JSON-RPC/app-server/protocol surfaces.

Do not make one audience depend on scraping or wrapping another audience's interface.

Working rules:
- preserve human UI/UX, automation DX, and agent DX together;
- preserve accessible semantic controls and credential boundaries;
- keep qualification on public/free GitHub Actions;
- never place credentials, cookies, authorization codes, or token material in repository state or CI artifacts;
- current concurrent-session mission: public issue #195; consult the live owner issue and acceptance gates for each bounded package in the private DLE;
- current private DLE/oracle/evidence continuation: SemperSupra/suprachat-private#2;
- closed public issues #4, #7, #19, #38, #39, and #51 and closed private migration issue #1 are historical references;
- start further product work as a new bounded mission rather than silently extending a closed one;
- use Agent Dispatch only as execution/orchestration substrate, not as product authority.

## R48 default execution and cold-start authority

Read [`docs/PARALLEL_WORKING.md`](docs/PARALLEL_WORKING.md) and the latest private [DLE #2](https://github.com/SemperSupra/suprachat-private/issues/2) before making a work plan. Select clean checkouts at the reconciled revisions and preserve existing worktrees. For manifest-dependent assignments, verify the optional private `worksets/active-parallel-workset.json` pointer against issue #2 on the exact referenced revision. If the pointer is unavailable, separately authorized READY work in issue #2 may continue. Prefer **two to four independent READY batches** per iteration with disjoint write paths, unique branches, separate oracles, and free public CI. Respect sequential admission and integration gates and the owner-reserved merge and release boundary. Distinguish public GitHub Actions matrix concurrency from independent workstreams.

Use small, bounded instructions for weaker local models; read the repository instructions and workset directly rather than relying on pasted chat context. Existing `tools/local/Enter-SupraChatCowork.ps1` emits the local baton. Every batch closes with exact PR/head/CI and evidence DLE reconciliation. An authenticated human session owner's intent and stop/pause request takes priority and fences affected actor work; a UI role label does not establish identity. Maintain all three audiences and accessible human interfaces against one canonical session.
