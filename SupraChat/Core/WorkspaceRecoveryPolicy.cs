namespace SupraChat.Core;

// Pure W9 recovery admission policy, not a store or an execution authority.
// The existing single writer must validate/checkpoint atomically before effect.
// Only host-verified runtime observations are eligible for reconciliation.
public enum WorkspaceRetention { Ephemeral, Recoverable, Persistent }
public enum WorkspaceExecutionLifetime { Attached, Detached, Checkpoint }
public enum RuntimeRecoveryObservation { Unknown, LiveMatching, ExitedMatching, MissingVerified, Conflict }
public enum WorkspaceRecoveryAction { RestorePresentationOnly, ReattachReadOnly,
    ReconcileRequired, CheckpointResumeRequiresAdmission }

public sealed record WorkspaceRecoveryEntry(Guid WorkspaceId, long SessionRevision,
    int TabOrder, WorkspaceRetention Retention, WorkspaceExecutionLifetime Lifetime,
    Guid? RuntimeBindingId = null, Guid? AttemptId = null,
    string? DraftDigest = null, string? CheckpointDigest = null);

public sealed record WorkspaceRecoverySnapshot(string Schema, long Revision,
    IReadOnlyList<WorkspaceRecoveryEntry> Workspaces);

public sealed record WorkspaceRuntimeEvidence(Guid WorkspaceId, long SessionRevision,
    Guid? RuntimeBindingId, Guid? AttemptId, RuntimeRecoveryObservation Observation,
    bool NativeCheckpointResumeSupported);

public sealed record WorkspaceRecoveryDecision(Guid WorkspaceId, WorkspaceRecoveryAction Action,
    string Reason, bool RestorePresentation, bool AutoReplayEffects = false,
    bool ExecutionAdmitted = false);

public static class WorkspaceRecoveryPolicy
{
    public const string Schema = "suprachat-workspace-recovery/v1";
    public const int MaximumEntries = 32;

    public static void ValidateSnapshot(WorkspaceRecoverySnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (snapshot.Schema != Schema || snapshot.Revision < 0 ||
            snapshot.Workspaces is null || snapshot.Workspaces.Count > MaximumEntries)
            throw new InvalidDataException("INVALID_WORKSPACE_SNAPSHOT");
        var ids = new HashSet<Guid>();
        var orders = new HashSet<int>();
        foreach (var entry in snapshot.Workspaces)
        {
            ValidateEntry(entry);
            if (entry.Retention == WorkspaceRetention.Ephemeral ||
                !ids.Add(entry.WorkspaceId) || !orders.Add(entry.TabOrder))
                throw new InvalidDataException("EPHEMERAL_OR_DUPLICATE_WORKSPACE");
        }
    }

    // Retention downgrade must use an explicit separately admitted purge, not
    // implicit omission during checkpoint generation.
    public static bool CanPersistTransition(WorkspaceRecoveryEntry? prior, WorkspaceRecoveryEntry next)
    {
        ValidateEntry(next);
        if (prior is not null)
        {
            ValidateEntry(prior);
            if (prior.WorkspaceId != next.WorkspaceId || next.SessionRevision <= prior.SessionRevision)
                return false;
            if (prior.Retention != WorkspaceRetention.Ephemeral && next.Retention == WorkspaceRetention.Ephemeral)
                return false;
        }
        return next.Retention != WorkspaceRetention.Ephemeral;
    }

    public static WorkspaceRecoveryDecision Decide(WorkspaceRecoveryEntry entry, WorkspaceRuntimeEvidence? evidence)
    {
        ValidateEntry(entry);
        WorkspaceRecoveryDecision Result(WorkspaceRecoveryAction action, string reason, bool restore=true) =>
            new(entry.WorkspaceId, action, reason, restore);
        if (entry.Retention == WorkspaceRetention.Ephemeral)
            return Result(WorkspaceRecoveryAction.RestorePresentationOnly,"EPHEMERAL_NOT_RESTORED",false);
        if (entry.RuntimeBindingId is null)
            return Result(WorkspaceRecoveryAction.RestorePresentationOnly,"NO_RUNTIME_BINDING");
        if (evidence is null || evidence.WorkspaceId != entry.WorkspaceId ||
            evidence.SessionRevision != entry.SessionRevision ||
            evidence.RuntimeBindingId != entry.RuntimeBindingId || evidence.AttemptId != entry.AttemptId ||
            !Enum.IsDefined(evidence.Observation))
            return Result(WorkspaceRecoveryAction.ReconcileRequired,"NO_EXACT_RUNTIME_EVIDENCE");
        if (evidence.Observation == RuntimeRecoveryObservation.LiveMatching)
            return Result(WorkspaceRecoveryAction.ReattachReadOnly,"LIVE_BINDING_OBSERVED_NO_EFFECT_AUTHORITY");
        if (evidence.Observation is RuntimeRecoveryObservation.ExitedMatching or RuntimeRecoveryObservation.MissingVerified)
        {
            if (entry.Lifetime == WorkspaceExecutionLifetime.Checkpoint &&
                entry.CheckpointDigest is not null && evidence.NativeCheckpointResumeSupported)
                return Result(WorkspaceRecoveryAction.CheckpointResumeRequiresAdmission,"EXPLICIT_NEW_ATTEMPT_REQUIRED");
            return Result(WorkspaceRecoveryAction.RestorePresentationOnly,"RUNTIME_ENDED_OR_ABSENT");
        }
        return Result(WorkspaceRecoveryAction.ReconcileRequired,"RUNTIME_STATE_UNKNOWN_OR_CONFLICT");
    }

    private static void ValidateEntry(WorkspaceRecoveryEntry entry)
    {
        if (entry is null || entry.WorkspaceId == Guid.Empty || entry.SessionRevision < 0 ||
            entry.TabOrder < 0 || entry.TabOrder >= MaximumEntries ||
            !Enum.IsDefined(entry.Retention) || !Enum.IsDefined(entry.Lifetime) ||
            (entry.RuntimeBindingId is null) != (entry.AttemptId is null) ||
            entry.RuntimeBindingId == Guid.Empty || entry.AttemptId == Guid.Empty ||
            (entry.CheckpointDigest is not null && entry.RuntimeBindingId is null) ||
            !ValidOptionalDigest(entry.DraftDigest) || !ValidOptionalDigest(entry.CheckpointDigest))
            throw new InvalidDataException("INVALID_WORKSPACE_RECOVERY_ENTRY");
    }

    private static bool ValidOptionalDigest(string? s) => s is null ||
        (s.Length == 64 && s.All(c => char.IsAsciiHexDigit(c)));
}
