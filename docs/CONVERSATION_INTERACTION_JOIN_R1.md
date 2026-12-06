# P0 joined conversation/DOM state — R1

Source: [P0 state machine draft #321](https://github.com/SemperSupra/suprachat/pull/321), [existing UI×trace correlation draft #318](https://github.com/SemperSupra/suprachat/pull/318), [owning private DLE](https://github.com/SemperSupra/suprachat-private/issues/2). This branch composes both source-owned *read-only* projections without creating a third event store or session writer. Both source candidates remain OPEN/DRAFT and their independent evidence is preserved until review/acceptance.

`ConversationInteractionJoin.Project` enforces identical session and turn identity, retains source-specific uncertainty (UI composer ready is a browser observation, NOT host delivered/awaiting), and presents one versioned machine JSON shape suitable for accessible human UI, automation CLI and agent JSON-RPC later. It does not authenticate the caller, a browser or host; matching event GUIDs alone never grants authority. Browser time/DOM silence cannot prove hidden model work or host state. An event emitted by an assistant before returning control can only claim `reply.prepared`, not post-turn delivery.

The two independent tracks have different scopes:
- `ConversationLifecycleProjection` has host/assistant/browser declarations and per-producer sequence, missingness and uncertain timestamp attribution. Host source binding MUST be provided by a separately trusted runtime.
- `InteractionCorrelation` consumes existing `TracePage` and `OperationLifecycleState` (external job results/acceptance remain separate) and typed content-free UI observations. It distinguishes exact local source references from temporal-only candidates and retains stale/missing/gap states.
- This join does not promote `HostDeliveryConfirmed` flags in the legacy UI-only projector; it retains the host-track declared phase and the fact that its authentication is not yet demonstrated.

The new deterministic synthetic test exercises joint UI-ready/host-unknown, host-delivered/not-awaiting, host-awaiting/UI-ready, host-awaiting/UI-absent, wrong session/turn and capture gap. It is wired to the existing public tri-OS product contract executable; it is **not** authenticated ChatGPT HIL, real DOM, live MCP, post-turn host hook or product release. This is compatible with BrowserParity #73/#109 consent and selected-tab gates.

Next integration boundary: real approved existing-tab read-only BrowserParity sensor; a qualified host/client event source (when platform supplies it), and a bounded MCP ingress/query consumer. Synthetic free cloud may use disposable/constructed DOM and deliberately simulated host events, but never a logged-in user account.
