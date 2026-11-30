namespace SupraChat.Core;

// Typed recovery metadata must be part of the existing W9 checkpoint under its
// single writer. This is a structural cross-check, NOT a new store, identity
// issuer, effect admission, or independent owner registry. The host supplies
// verified owner anchors and the validated ledger checkpoint under one gate.
public sealed record RecoveryOwnerAnchor(Guid SessionId, long SessionRevision,
    string OwnerActorId, long OwnerEpoch);
public sealed record RecoveryWorkspaceBinding(Guid SessionId, string OwnerActorId,
    long OwnerEpoch, WorkspaceRecoveryEntry Workspace);
public sealed record RecoveryAttemptBinding(Guid WorkspaceId, Guid? RuntimeBindingId,
    OperationLifecycleState Operation);
public sealed record RecoveryMetadataSnapshot(string Schema, long LedgerSequence,
    IReadOnlyList<RecoveryWorkspaceBinding> Workspaces,
    IReadOnlyList<RecoveryAttemptBinding> Attempts);
public enum RecoveryAttemptDisposition { HistoricalTerminal, ReconcileRequired }
public sealed record RecoveryAttemptView(Guid OperationId, Guid AttemptId,
    Guid WorkspaceId, RecoveryAttemptDisposition Disposition, bool StaleEpoch,
    bool EffectAdmitted = false, bool AutomaticReplay = false);
public sealed record RecoveryMetadataProjection(long LedgerSequence,
    IReadOnlyList<RecoveryAttemptView> Attempts, bool EffectAdmitted = false,
    bool AutomaticReplay = false);

public static class RecoveryMetadataBinding
{
    public const string Schema = "suprachat-typed-recovery-metadata/v1";
    public const int MaxAttempts = 256;

    public static RecoveryMetadataProjection ValidateAndProject(
        SessionLedgerCheckpoint ledger, RecoveryMetadataSnapshot snapshot,
        IReadOnlyList<RecoveryOwnerAnchor> hostAnchors)
    {
        ArgumentNullException.ThrowIfNull(ledger);
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(hostAnchors);
        // The caller MUST hold the owning checkpoint/admission gate and must
        // not permit concurrent mutation of the supplied collections.
        if (ledger.Sequence < 0 || snapshot.Schema != Schema ||
            snapshot.LedgerSequence != ledger.Sequence || snapshot.Workspaces is null ||
            snapshot.Attempts is null || snapshot.Workspaces.Count > WorkspaceRecoveryPolicy.MaximumEntries ||
            snapshot.Attempts.Count > MaxAttempts || hostAnchors.Count != snapshot.Workspaces.Count ||
            ledger.Sessions is null || ledger.Sessions.Length > SharedSessionLedger.MaxSessions)
            throw new InvalidDataException("RECOVERY_SNAPSHOT_BINDING_INVALID");
        var sessions = new Dictionary<Guid, SessionLedgerState>();
        foreach (var session in ledger.Sessions)
            if (session is null || !Guid.TryParseExact(session.Id, "N", out var id) ||
                id == Guid.Empty || session.Version < 0 || session.ChatSubmissionAllowed ||
                session.TerminalExecutionAllowed || !sessions.TryAdd(id, session))
                throw new InvalidDataException("RECOVERY_LEDGER_SESSION_INVALID");
        var anchors = new Dictionary<Guid, RecoveryOwnerAnchor>();
        foreach (var anchor in hostAnchors)
            if (anchor is null || anchor.SessionId == Guid.Empty ||
                anchor.SessionRevision < 0 || anchor.OwnerEpoch < 0 ||
                !ValidActor(anchor.OwnerActorId) || !anchors.TryAdd(anchor.SessionId, anchor))
                throw new InvalidDataException("RECOVERY_HOST_ANCHOR_INVALID");

        var workspaces = new Dictionary<Guid, RecoveryWorkspaceBinding>();
        var boundSessions = new HashSet<Guid>();
        foreach (var binding in snapshot.Workspaces)
        {
            if (binding is null || binding.Workspace is null ||
                !sessions.TryGetValue(binding.SessionId, out var session) ||
                !anchors.TryGetValue(binding.SessionId, out var anchor) ||
                !boundSessions.Add(binding.SessionId) ||
                !workspaces.TryAdd(binding.Workspace.WorkspaceId, binding) ||
                binding.Workspace.SessionRevision != session.Version ||
                anchor.SessionRevision != session.Version ||
                binding.OwnerActorId != anchor.OwnerActorId || binding.OwnerEpoch != anchor.OwnerEpoch ||
                !OptionalDigest(binding.Workspace.DraftDigest) ||
                !OptionalDigest(binding.Workspace.CheckpointDigest))
                throw new InvalidDataException("RECOVERY_WORKSPACE_AUTHORITY_MISMATCH");
        }
        WorkspaceRecoveryPolicy.ValidateSnapshot(new(WorkspaceRecoveryPolicy.Schema,
            snapshot.LedgerSequence, snapshot.Workspaces.Select(x => x.Workspace).ToArray()));

        var attempts = new Dictionary<Guid, RecoveryAttemptBinding>();
        var operationGroups = new Dictionary<Guid,(Guid TaskId, Guid SessionId, Guid WorkspaceId)>();
        var nonterminal = new HashSet<Guid>();
        var runtimeOwners = new Dictionary<Guid, Guid>();
        var views = new List<RecoveryAttemptView>();
        foreach (var entry in snapshot.Attempts)
        {
            if (entry is null || !OperationLifecycle.IsValidState(entry.Operation) ||
                !workspaces.TryGetValue(entry.WorkspaceId, out var workspace) ||
                entry.RuntimeBindingId == Guid.Empty)
                throw new InvalidDataException("RECOVERY_ATTEMPT_INVALID");
            var op = entry.Operation;
            var b = op.Binding;
            if (b.SessionId != workspace.SessionId || b.ControlEpoch > workspace.OwnerEpoch ||
                !attempts.TryAdd(b.AttemptId, entry))
                throw new InvalidDataException("RECOVERY_ATTEMPT_AUTHORITY_MISMATCH");
            var identity = (b.TaskId, b.SessionId, entry.WorkspaceId);
            if (operationGroups.TryGetValue(b.OperationId, out var prior) && prior != identity)
                throw new InvalidDataException("RECOVERY_OPERATION_IDENTITY_CONFLICT");
            operationGroups[b.OperationId] = identity;
            bool terminal = op.Phase is OperationPhase.Completed or OperationPhase.Failed or OperationPhase.Cancelled;
            // A new attempt cannot hide an unresolved older attempt, even
            // across epochs. Retain every historical terminal attempt.
            if (!terminal && !nonterminal.Add(b.OperationId))
                throw new InvalidDataException("RECOVERY_MULTIPLE_UNRESOLVED_ATTEMPTS");
            if (entry.RuntimeBindingId is { } runtime)
            {
                if (runtimeOwners.TryGetValue(runtime, out var owner) && owner != entry.WorkspaceId)
                    throw new InvalidDataException("RECOVERY_RUNTIME_CROSS_WORKSPACE");
                runtimeOwners[runtime] = entry.WorkspaceId;
            }
            views.Add(new(b.OperationId,b.AttemptId,entry.WorkspaceId,
                terminal ? RecoveryAttemptDisposition.HistoricalTerminal : RecoveryAttemptDisposition.ReconcileRequired,
                b.ControlEpoch != workspace.OwnerEpoch));
        }
        foreach (var entry in workspaces.Values)
        {
            var w=entry.Workspace;
            if (w.RuntimeBindingId is { } runtime)
            {
                if (w.AttemptId is not { } attempt || !attempts.TryGetValue(attempt, out var bound) ||
                    bound.WorkspaceId != w.WorkspaceId || bound.RuntimeBindingId != runtime ||
                    (w.CheckpointDigest is not null && bound.Operation.CheckpointSha256 != w.CheckpointDigest))
                    throw new InvalidDataException("RECOVERY_RUNTIME_ATTEMPT_MISMATCH");
            }
        }
        // No effect authority, even for exact-current-epoch records. A live
        // supervisor/observer must independently reconcile after restart.
        return new(snapshot.LedgerSequence, views.OrderBy(v=>v.OperationId)
            .ThenBy(v=>v.AttemptId).ToArray());
    }

    private static bool ValidActor(string? s) => s is {Length: >0 and <=80} &&
        s.All(c=>char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
    private static bool OptionalDigest(string? s) => s is null ||
        (s.Length==64 && s.All(c=>c is >= '0' and <= '9' or >= 'a' and <= 'f'));
}
