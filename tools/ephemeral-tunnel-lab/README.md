# Disposable public GHA × Cloudflare Quick Tunnel

Scope: cross-project, **synthetic-only** free public runner experiment. This is not a ChatGPT internal introspection tool, credential broker, Work bridge or production plugin.

## Acceptance

1. Start a Go Streamable HTTP (POST JSON-only) MCP server on `127.0.0.1:18761` inside a disposable public Linux runner.
2. Generate a fresh runner-local bearer token, download a fixed-checksum cloudflared binary, and establish a temporary HTTPS `trycloudflare.com` Quick Tunnel.
3. Make real client HTTPS requests through Cloudflare: `initialize`, `tools/list`, `lab.observe`, `lab.digest`. Verify remote and loopback nonce equivalence; verify SHA-256 challenge digest; enforce wrong-token 401, foreign-Origin 403, and unauthorized-tool refusal.
4. Upload only a sanitized evidence receipt and cleanly kill both processes even on failure.

## Protocol and security limits

Cloudflare Quick Tunnels currently **do not support Server-Sent Events**. This deliberately uses the JSON response branch of MCP Streamable HTTP POST with protocol version `2025-06-18`. No SSE, live ChatGPT access or comprehensive MCP compliance claim.

The random HTTPS hostname is public ingress, never an authorization secret. Bearer token is generated per job and never uploaded, echoed or used in an untrusted PR input. The listener binds loopback only and refuses browser Origin headers. The token and temporary URL remain runner-local; the Cloudflare log is never published.

The runner makes its external request to Cloudflare and observes the same live server nonce as its local request. This proves a public HTTPS ingress roundtrip but **does not prove an independent second runner**, and does not reveal ChatGPT's hidden runtime. For cross-runner testing, add an authenticated rendezvous with a distinct trust boundary.

Public PR workflow uses only public source, ephemeral random token, deterministic fixture methods and publicly available binary. No third-party account, provider APIs, private repo, work credentials, personal data, private GitHub Actions minutes, merge, release or production deployment.

Quick Tunnel hostnames rotate, no uptime guarantee, a 200 in-flight request limit, and interactive email authentication is unsuitable for noninteractive clients. For persistent production use, choose an approved stable authenticated tunnel or separate service gateway.

## Reuse in other public-runner projects

These components are self-contained: `mcp.go`, `cmd/lab-mcp`, `run-quick-tunnel.sh`, `verify_remote.py` and `.github/workflows/qualify-ephemeral-quick-tunnel.yml`. Qualify them here, then copy or make a pinned reusable action across other public, source-safe repositories. Keep a separate token, program allowlist and bounded lifetime for each job.

Locally: `go test ./...`; `go run ./cmd/lab-mcp` requires a 48+ character `OEC_LAB_TOKEN`. The network experiment is the Ubuntu public GHA `quick-tunnel-e2e` job.

## Custody and next gates

Public Git/CI hold only synthetic source and redacted receipts. Private DLE #2 owns decisions, evidence links and next baton. Other programs must independently admit a runner, fixed capabilities, source sanitation and credential boundaries. No general-purpose shell, private host, authenticated browser, dynamic plugin loader or production session exposed via Quick Tunnel.

## Conversation lifecycle R1 — additional synthetic-only tool pair

The ephemeral runner also supports `lab.turn.record` and `lab.turn.read`
for **two synthetic turn aliases A/B**. A separate runner-local
`OEC_LAB_HOST_TOKEN` gates synthetic `host.*` transitions; the original
bearer is limited to `ui.*` / `assistant.*` declarations. Host acceptance,
processing, generation completion, delivery and awaiting-user are distinct.
A UI-ready event or a model-authored reply-prepared event cannot manufacture
a host result. Each event has a bounded, per-role sequence and idempotent
event ID; conflicting IDs, missing sequence, unauthorized source, extra
fields, and more than 32 events per turn fail closed. No UI/host raw data
is accepted and the in-memory fixture vanishes with runner teardown.

The remote verifier uses real ephemeral HTTPS MCP calls to test the full
sequence, wrong-token/origin/tool denials, forged host event, late/duplicate
events and cross-turn isolation; the returned receipt contains classifications
only. A synthetic host token is **not** a host-hook credential and these
events are not about any user's ChatGPT session. No SSE, native browser,
authenticated provider state, permanent recorder, plugin account, logged-in
WebView, DLE acceptance or true post-reply ChatGPT event is demonstrated.
This is the R1 transport/interoperation proving step for P0 conversation
lifecycle: [SupraChat #321](https://github.com/SemperSupra/suprachat/pull/321),
[private DLE #2](https://github.com/SemperSupra/suprachat-private/issues/2).

## Public tunnel failure diagnostics and independent local process

The R1 first actual quick-tunnel run [47614726850](https://github.com/SemperSupra/suprachat/actions/runs/47614726850)
had 3/3 operating-system Go suites PASS, but the remote HTTPS job FAIL.
Its old deliberately minimal error handler suppressed the cause. The
subsequent version adds a strict *fixed safe classification* without
printing dynamic URLs, headers, tokens or exception bodies. Do not equate
a public tunnel failure with broken local MCP operation or ChatGPT denial.

A new separate public Ubuntu `loopback-conversation-mcp-e2e` starts the
actual Go service as a short-lived process with two fresh per-job tokens,
calls the same Python client through real loopback HTTP MCP for both A/B
synthetic turns, then kills the process on exit. This is a different
transport/evidence grade than Cloudflare HTTPS, not a bypass claiming
the hosted tunnel is qualified. Keep both receipts.
