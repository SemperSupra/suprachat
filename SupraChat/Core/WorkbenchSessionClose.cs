namespace SupraChat.Core;

/// <summary>
/// An in-memory archive/restore intent. Observation never dispatches a mutation;
/// only a separately labelled retry can reuse the retained operation identity.
/// </summary>
public sealed class WorkbenchSessionClose(IWorkbenchSessionAuthority authority)
    : WorkbenchSessionTransition(authority, archive: true);

public sealed class WorkbenchSessionRestore(IWorkbenchSessionAuthority authority)
    : WorkbenchSessionTransition(authority, archive: false);

public class WorkbenchSessionTransition(IWorkbenchSessionAuthority authority, bool archive)
{
    private readonly Dictionary<string, WorkbenchPendingSessionOperation> _unknown = new(StringComparer.Ordinal);
    private readonly HashSet<string> _inFlight = new(StringComparer.Ordinal);
    private string CompletedStatus => archive ? "ARCHIVED" : "RESTORED";
    public bool HasPendingWork => _unknown.Count > 0 || _inFlight.Count > 0;

    public string[] PendingSessions() => PendingRequests().Select(request => request.SessionId).ToArray();
    public WorkbenchPendingSessionOperation[] PendingRequests() =>
        _unknown.Values.Where(request => !_inFlight.Contains(request.SessionId)).ToArray();

    public bool ForgetPending(string sessionId) => !_inFlight.Contains(sessionId) && _unknown.Remove(sessionId);

    /// <summary>Read current state without replaying, retrying, cancelling or clearing the intent.</summary>
    public async ValueTask<WorkbenchCloseResult> ObserveAsync(string sessionId)
    {
        if (!_unknown.TryGetValue(sessionId, out var request)) return new("NO_PENDING_REQUEST");
        try
        {
            var observed = await authority.InspectAsync(sessionId);
            if (observed is null || observed.Id != sessionId) return new("SESSION_NOT_FOUND");
            if (observed.IsArchived == archive && observed.Version == request.Version + 1)
                return new(CompletedStatus + "_OBSERVED");
            if (observed.IsArchived != archive && observed.Version == request.Version)
                return new("NOT_APPLIED_OBSERVED");
            return new("SESSION_CHANGED_OBSERVED");
        }
        catch (Exception) { return new("OWNER_UNAVAILABLE"); }
    }

    public async ValueTask<WorkbenchCloseResult> ExecuteAsync(string sessionId, Func<bool> stillSelected,
        bool retryOnly = false)
    {
        if (!_inFlight.Add(sessionId)) return new(archive ? "CLOSE_PENDING" : "RESTORE_PENDING");
        try
        {
            if (!stillSelected()) return new("SESSION_SELECTION_STALE");
            var retry = _unknown.TryGetValue(sessionId, out var request);
            if (retry && !retryOnly) return new("PENDING_REQUEST_REQUIRES_EXPLICIT_RETRY");
            if (!retry || request is null)
            {
                if (retryOnly) return new(archive ? "NO_PENDING_CLOSE" : "NO_PENDING_RESTORE");
                SessionLedgerState? existing;
                try { existing = await authority.InspectAsync(sessionId); }
                catch (Exception) { return new("OWNER_UNAVAILABLE"); }
                if (!stillSelected() || existing is null || existing.Id != sessionId || existing.IsArchived == archive)
                    return new("SESSION_SELECTION_STALE");
                request = new(archive ? "Archive" : "Restore", sessionId, existing.Title,
                    "workbench-ui-" + Guid.NewGuid().ToString("N"), existing.Version);
            }

            // Persist in this workbench before dispatch so transport loss cannot generate a new key.
            _unknown[sessionId] = request;
            SessionLedgerResult outcome;
            try
            {
                outcome = archive
                    ? await authority.CloseAsync(request.OperationId, sessionId, request.Version)
                    : await authority.RestoreAsync(request.OperationId, sessionId, request.Version);
            }
            catch (Exception) { return new("OUTCOME_UNKNOWN"); }
            if (outcome.Schema != SharedSessionLedger.Schema ||
                (outcome.Session is { } returned && returned.Id != sessionId)) return new("OUTCOME_UNKNOWN");
            if (!outcome.Applied && outcome.Status is
                "VERSION_CONFLICT" or "SESSION_NOT_FOUND" or "IDEMPOTENCY_CAPACITY_REACHED" or
                "IDEMPOTENCY_KEY_PAYLOAD_CONFLICT" or "GRANT_REVOKED")
            {
                _unknown.Remove(sessionId);
                return new(outcome.Status);
            }
            if (!outcome.Applied || outcome.Status != "APPLIED" || outcome.Session is not { } transitioned ||
                transitioned.IsArchived != archive || transitioned.Version <= 0 ||
                transitioned.Version - 1 != request.Version) return new("OUTCOME_UNKNOWN");

            SessionLedgerState? observed;
            try { observed = await authority.InspectAsync(sessionId); }
            catch (Exception) { return new("OUTCOME_UNKNOWN"); }
            if (observed is null || observed.Id != sessionId) return new("OUTCOME_UNKNOWN");

            _unknown.Remove(sessionId);
            return observed.IsArchived == archive && observed.Version == transitioned.Version
                ? new(CompletedStatus, !retry && !outcome.IsReplay && stillSelected())
                : new(archive ? "ARCHIVE_SUPERSEDED" : "RESTORE_SUPERSEDED");
        }
        finally { _inFlight.Remove(sessionId); }
    }
}

public sealed record WorkbenchPendingSessionOperation(string Action, string SessionId, string Title,
    string OperationId, long Version)
{
    public string DisplayText => $"{Action}: {Title} · {SessionId} · revision {Version}";
}

public sealed record WorkbenchCloseResult(string Status, bool MayDiscardDrafts = false);
