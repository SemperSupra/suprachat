# Local actor coworking

SupraChat uses sibling public and private repositories so a local actor can work with product code and durable private context without mixing their authority.

## Workspace

Default root:

`$HOME/Projects/SemperSupra/SupraChat`

Everything SupraChat-specific lives below that root:

- `suprachat/` — primary checkout of the public product repository
- `suprachat-private/` — primary checkout of the private DLE and evidence repository
- `_suprachat-cowork-context/` — local exported issue context
- `_suprachat-cowork-context/SUPRACHAT-COWORK.md` — generated workspace receipt
- `_suprachat-cowork-context/SUPRACHAT-LOCAL-ACTOR.txt` — generated local-actor resume baton

## Prepare or reconcile

Windows PowerShell 5.1 or PowerShell 7:

```powershell
./tools/local/Enter-SupraChatCowork.ps1 -Mode Plan
./tools/local/Enter-SupraChatCowork.ps1 -Mode Apply
```

The script uses SSH Git remotes, preserves dirty or non-default existing worktrees, fetches current remote state, and exports durable issue context when GitHub CLI is available. It prints the generated paths and preserves existing handoff files at the workspace root.

It does not reset, clean, rebase, or force-check out local work.

## Actor start

Start from the latest reconciled checkpoint in [private DLE issue #2](https://github.com/SemperSupra/suprachat-private/issues/2). Verify live refs and select clean worktrees at the reconciled public and private revisions. Start the actor in the selected public worktree and read both repositories' `AGENTS.md` files at those revisions. The primary checkouts may be on other branches or hold local work.

Generated `_suprachat-cowork-context/SUPRACHAT-COWORK.md`, `_suprachat-cowork-context/SUPRACHAT-LOCAL-ACTOR.txt`, and JSON files are snapshots. Check their revisions and instructions against the live issue before using them to resume.

Human SIWC/OAuth approval remains a human boundary. Do not copy tokens, cookies, authorization codes, browser-profile secrets, or credential material into repository state, issue comments, or CI artifacts.

## Windows case-insensitive path collision

On Windows, `SupraChat` and `suprachat` resolve to the same filesystem path. If a legacy top-level checkout still exists at `$HOME/Projects/SemperSupra/suprachat`, rename or relocate it before creating the dedicated `$HOME/Projects/SemperSupra/SupraChat` workspace root.

The bootstrap scripts now refuse to continue when the intended workspace root itself contains a `.git` directory, preventing canonical repositories from being nested inside a legacy checkout.
