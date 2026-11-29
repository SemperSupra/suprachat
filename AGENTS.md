# SupraChat actor contract

This repository is the public product/source/CI authority for SupraChat.

First-class audiences:
- humans through native desktop and web-facing product surfaces;
- automation through stable CLI, lifecycle, diagnostics, and machine-readable receipts;
- agents through semantic JSON-RPC/app-server/protocol surfaces.

Do not make one audience depend on scraping or wrapping another audience's interface.

Working rules:
- follow the canonical [SemperSupra Way of Working](https://github.com/SemperSupra/engineering-governance-private/blob/main/WAY_OF_WORKING.md) and the active project acceptance gates;
- preserve human UI/UX, automation DX, and agent DX together;
- preserve accessible semantic controls and credential boundaries;
- keep qualification on public/free GitHub Actions;
- never place credentials, cookies, authorization codes, or token material in repository state or CI artifacts;
- current bounded architecture/credential-portability mission: public issue #7;
- current Windows release gate: #152; current workspace corrective work: #206; authenticated human priority and preemption: #195;
- terminal profile parity and truthful browser/DOM configuration: #211; see docs/BROWSER_TERMINAL_CAPABILITIES_2026_11_28.md for implemented behavior and remaining native acceptance;
- runtime drift and native Agent workbench: #215; Drift Watch is locally controlled through the application or foreground CLI, not a hosted ChatGPT task; see docs/RUNTIME_DRIFT_AND_AGENT_WORKBENCH.md for interfaces, evidence limits and ownership;
- closed #19 (workbench), #38/#39 (durability and authenticated control), and #51 (session-scoped observability/control) retain their accepted invariants and historical evidence; they are not active source assignments or permission to reopen scope;
- current private DLE/oracle/evidence continuation: SemperSupra/suprachat-private#2;
- closed public dogfood issue #4 and closed private issue #1 are provenance, not active authority;
- start further product work as a new bounded mission rather than silently extending a closed one;
- use Agent Dispatch only as execution/orchestration substrate, not as product authority.
