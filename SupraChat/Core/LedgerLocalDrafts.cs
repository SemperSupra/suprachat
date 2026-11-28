using System.Text;

namespace SupraChat.Core;

/// <summary>
/// Two-phase, UI-local text staging bound to the accepted W5 ledger's session IDs.
/// Does not create sessions, change session metadata, persist files, inspect a browser,
/// launch a terminal, send a ChatGPT turn, or expose a command execution API.
/// The optional text is user supplied; never put it in receipts or diagnostics.
/// </summary>
public sealed class LedgerLocalDrafts : IDisposable
{
    public const string Schema = "suprachat-ledger-local-draft/v1";
    public const int MaximumInputBytes = 16 * 1024;
    public static readonly TimeSpan MaximumReviewAge = TimeSpan.FromMinutes(2);

    private readonly SharedSessionLedger? _ledger;
    private readonly Func<string, ValueTask<SessionLedgerState?>>? _asyncLookup;
    private readonly Func<DateTimeOffset> _now;
    private readonly Dictionary<string, LedgerDraftBuffers> _drafts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, LedgerDraftEditorState> _editors = new(StringComparer.Ordinal);
    private string? _selectedId;
    private PendingReview? _pending;
    private int _selectionRequest;
    private int _draftOperation;
    private bool _disposed;

    public LedgerLocalDrafts(SharedSessionLedger ledger, Func<DateTimeOffset>? now = null)
    {
        _ledger = ledger ?? throw new ArgumentNullException(nameof(ledger));
        _now = now ?? (() => DateTimeOffset.UtcNow);
    }

    public LedgerLocalDrafts(IWorkbenchSessionAuthority authority, Func<DateTimeOffset>? now = null)
    {
        ArgumentNullException.ThrowIfNull(authority);
        _asyncLookup = id => authority.InspectAsync(id);
        _now = now ?? (() => DateTimeOffset.UtcNow);
    }

    public string? SelectedId => _selectedId;
    public bool HasContent => !_disposed && (_pending is not null ||
        _drafts.Values.Any(value => value.TerminalInput.Length > 0 || value.ChatInput.Length > 0) ||
        _editors.Values.Any(value => value.Input.Length > 0 || value.CommandInput.Length > 0));

    public void Select(string? sessionId)
    {
        ThrowIfDisposed();
        _selectionRequest++;
        if (sessionId is not null && Inspect(sessionId) is null)
        {
            _draftOperation++;
            _pending = null;
            _selectedId = null;
            throw new ArgumentException("UNKNOWN_LEDGER_SESSION", nameof(sessionId));
        }
        if (sessionId == _selectedId) return;
        _draftOperation++;
        _pending = null; // selection change invalidates approval, not existing drafts
        _selectedId = sessionId;
    }

    public async ValueTask SelectAsync(string? sessionId)
    {
        ThrowIfDisposed();
        var request = ++_selectionRequest;
        if (sessionId == _selectedId) return;
        // Selection is unavailable while the owner validates a different target.
        // In particular, a review for B must never be approved against the old A.
        _draftOperation++;
        _pending = null;
        _selectedId = null;
        if (sessionId is not null)
        {
            var state = await InspectAsync(sessionId);
            if (_disposed || request != _selectionRequest) return;
            if (state is null || state.Id != sessionId)
            {
                _draftOperation++;
                _pending = null;
                _selectedId = null;
                throw new ArgumentException("UNKNOWN_LEDGER_SESSION", nameof(sessionId));
            }
        }
        _draftOperation++;
        _pending = null;
        _selectedId = sessionId;
    }

    public LedgerDraftReview Prepare(string direction, string input)
    {
        ThrowIfDisposed();
        _draftOperation++;
        // Even a refused new review attempt invalidates the previous token.
        _pending = null;
        var state = RequireSelected();
        if (direction is not ("chat-to-terminal" or "terminal-to-chat"))
            throw new ArgumentException("INVALID_TRANSFER_DIRECTION", nameof(direction));
        if (string.IsNullOrWhiteSpace(input) || input.Contains('\0') ||
            Encoding.UTF8.GetByteCount(input) > MaximumInputBytes)
            throw new ArgumentException("INVALID_TRANSFER_TEXT", nameof(input));
        var now = _now();
        _pending = new(Guid.NewGuid().ToString("N"), state.Id, state.Version,
            direction, input, now);
        return new(Schema, _pending.ReviewId, state.Id, direction, input,
            Encoding.UTF8.GetByteCount(input), (int)MaximumReviewAge.TotalSeconds,
            Applied: false, ChatSubmitted: false, CommandExecuted: false);
    }

    public async ValueTask<LedgerDraftReview> PrepareAsync(string direction, string input)
        => await PrepareAsync(_selectedId ?? throw new InvalidOperationException("SESSION_SELECTION_REQUIRED"), direction, input);

    public async ValueTask<LedgerDraftReview> PrepareAsync(string expectedSessionId, string direction, string input)
    {
        ThrowIfDisposed();
        var operation = ++_draftOperation;
        _pending = null;
        if (_selectedId != expectedSessionId)
            throw new InvalidOperationException("SESSION_SELECTION_STALE");
        var state = await RequireSelectedAsync();
        RequireCurrentOperation(operation, state.Id);
        if (direction is not ("chat-to-terminal" or "terminal-to-chat"))
            throw new ArgumentException("INVALID_TRANSFER_DIRECTION", nameof(direction));
        if (string.IsNullOrWhiteSpace(input) || input.Contains('\0') ||
            Encoding.UTF8.GetByteCount(input) > MaximumInputBytes)
            throw new ArgumentException("INVALID_TRANSFER_TEXT", nameof(input));
        var now = _now();
        _pending = new(Guid.NewGuid().ToString("N"), state.Id, state.Version,
            direction, input, now);
        return new(Schema, _pending.ReviewId, state.Id, direction, input,
            Encoding.UTF8.GetByteCount(input), (int)MaximumReviewAge.TotalSeconds,
            Applied: false, ChatSubmitted: false, CommandExecuted: false);
    }

    public LedgerDraftStageReceipt StageReviewed(string reviewId, string stillVisibleText)
    {
        ThrowIfDisposed();
        _draftOperation++;
        // A review token may be exercised exactly once; consume before doing work.
        var pending = _pending;
        _pending = null;
        if (pending is null || pending.ReviewId != reviewId ||
            !string.Equals(_selectedId, pending.SessionId, StringComparison.Ordinal))
            throw new InvalidOperationException("STALE_OR_CHANGED_TRANSFER_REVIEW");
        var current = Inspect(pending.SessionId);
        if (current is null || current.Id != pending.SessionId || current.IsArchived || current.Version != pending.LedgerVersion)
            throw new InvalidOperationException("LEDGER_SESSION_CHANGED");
        var at = _now();
        if (at < pending.CreatedAt || at - pending.CreatedAt > MaximumReviewAge)
            throw new InvalidOperationException("TRANSFER_REVIEW_EXPIRED");
        if (!string.Equals(pending.Text, stillVisibleText, StringComparison.Ordinal))
            throw new InvalidOperationException("STALE_OR_CHANGED_TRANSFER_REVIEW");
        if (!_drafts.TryGetValue(pending.SessionId, out var old))
            old = new(string.Empty, string.Empty);
        _drafts[pending.SessionId] = pending.Direction == "chat-to-terminal"
            ? old with { TerminalInput = pending.Text }
            : old with { ChatInput = pending.Text };
        return new(Schema, pending.SessionId, pending.Direction,
            "LOCAL_DRAFT_ONLY", Staged: true, ChatSubmitted: false,
            CommandExecuted: false, RemoteRequestCreated: false);
    }

    public async ValueTask<LedgerDraftStageReceipt> StageReviewedAsync(string reviewId, string stillVisibleText)
    {
        ThrowIfDisposed();
        var operation = ++_draftOperation;
        var pending = _pending;
        _pending = null;
        if (pending is null || pending.ReviewId != reviewId ||
            !string.Equals(_selectedId, pending.SessionId, StringComparison.Ordinal))
            throw new InvalidOperationException("STALE_OR_CHANGED_TRANSFER_REVIEW");
        var current = await InspectAsync(pending.SessionId);
        RequireCurrentOperation(operation, pending.SessionId);
        if (current is null || current.Id != pending.SessionId || current.IsArchived || current.Version != pending.LedgerVersion)
            throw new InvalidOperationException("LEDGER_SESSION_CHANGED");
        var at = _now();
        if (at < pending.CreatedAt || at - pending.CreatedAt > MaximumReviewAge)
            throw new InvalidOperationException("TRANSFER_REVIEW_EXPIRED");
        if (!string.Equals(pending.Text, stillVisibleText, StringComparison.Ordinal))
            throw new InvalidOperationException("STALE_OR_CHANGED_TRANSFER_REVIEW");
        if (!_drafts.TryGetValue(pending.SessionId, out var old))
            old = new(string.Empty, string.Empty);
        _drafts[pending.SessionId] = pending.Direction == "chat-to-terminal"
            ? old with { TerminalInput = pending.Text }
            : old with { ChatInput = pending.Text };
        return new(Schema, pending.SessionId, pending.Direction,
            "LOCAL_DRAFT_ONLY", Staged: true, ChatSubmitted: false,
            CommandExecuted: false, RemoteRequestCreated: false);
    }

    public LedgerDraftBuffers ReadSelected()
    {
        ThrowIfDisposed();
        if (_selectedId is null)
            throw new InvalidOperationException("SESSION_SELECTION_REQUIRED");
        return _drafts.TryGetValue(_selectedId, out var buffers)
            ? buffers : new(string.Empty, string.Empty);
    }

    /// <summary>Target-bound unreviewed input. It is private, in-memory text, never diagnostic metadata.</summary>
    public LedgerDraftEditorState ReadEditor(string sessionId)
    {
        ThrowIfDisposed();
        return _editors.TryGetValue(sessionId, out var editor) ? editor : new(string.Empty, string.Empty);
    }

    public void SaveEditor(string sessionId, string input, string commandInput)
    {
        ThrowIfDisposed();
        var editor = new LedgerDraftEditorState(input, commandInput);
        if (ReadEditor(sessionId) == editor) return;
        _editors[sessionId] = editor;
        if (sessionId == _selectedId) DiscardPending();
    }

    /// <summary>Discard only this target, without a network lookup or an asynchronous reselection.</summary>
    public LedgerDiscardedDrafts DiscardSelected(string expectedSessionId)
    {
        ThrowIfDisposed();
        if (_selectedId != expectedSessionId)
            throw new InvalidOperationException("SESSION_SELECTION_STALE");
        var discarded = new LedgerDiscardedDrafts(expectedSessionId, ReadSelected(), ReadEditor(expectedSessionId));
        _drafts.Remove(expectedSessionId);
        _editors.Remove(expectedSessionId);
        DiscardPending();
        return discarded;
    }

    public void UndoDiscard(LedgerDiscardedDrafts discarded)
    {
        ThrowIfDisposed();
        if (_selectedId != discarded.SessionId)
            throw new InvalidOperationException("SESSION_SELECTION_STALE");
        var current = ReadSelected();
        var editor = ReadEditor(discarded.SessionId);
        if (current.TerminalInput.Length != 0 || current.ChatInput.Length != 0 ||
            editor.Input.Length != 0 || editor.CommandInput.Length != 0)
            throw new InvalidOperationException("NEW_DRAFTS_EXIST");
        _drafts[discarded.SessionId] = discarded.Buffers;
        _editors[discarded.SessionId] = discarded.Editor;
        DiscardPending();
    }

    public LedgerDraftSnapshot ExportSnapshot()
    {
        ThrowIfDisposed();
        LedgerDraftPendingReviewState? pendingState = _pending is null ? null :
            new(_pending.ReviewId, _pending.SessionId, _pending.LedgerVersion,
                _pending.Direction, _pending.Text, _pending.CreatedAt);
        return new LedgerDraftSnapshot(_selectedId, pendingState, new Dictionary<string, LedgerDraftBuffers>(_drafts),
            new Dictionary<string, LedgerDraftEditorState>(_editors));
    }

    public void RestoreSnapshot(LedgerDraftSnapshot snapshot)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(snapshot);
        _selectionRequest++;
        _draftOperation++;
        _drafts.Clear();
        _editors.Clear();
        if (snapshot.Buffers is not null)
        {
            foreach (var (k, v) in snapshot.Buffers)
            {
                if (k is not null && v is not null)
                    _drafts[k] = v;
            }
        }
        if (snapshot.Editors is not null)
            foreach (var (id, editor) in snapshot.Editors)
                if (id is not null && editor is not null) _editors[id] = editor;
        _selectedId = snapshot.SelectedId;
        if (snapshot.PendingReview is not null)
        {
            _pending = new(
                snapshot.PendingReview.ReviewId,
                snapshot.PendingReview.SessionId,
                snapshot.PendingReview.LedgerVersion,
                snapshot.PendingReview.Direction,
                snapshot.PendingReview.Text,
                snapshot.PendingReview.CreatedAt);
        }
        else
        {
            _pending = null;
        }
    }

    public void DiscardPending()
    {
        _draftOperation++;
        _pending = null;
    }

    public void Forget(string sessionId)
    {
        ThrowIfDisposed();
        if (_selectedId == sessionId) Select(null);
        _drafts.Remove(sessionId);
        _editors.Remove(sessionId);
        if (_pending?.SessionId == sessionId) _pending = null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _pending = null;
        _selectedId = null;
        _drafts.Clear();
        _editors.Clear();
        _disposed = true;
    }

    private SessionLedgerState? Inspect(string sessionId)
    {
        if (_ledger is not null) return _ledger.Inspect(sessionId);
        if (_asyncLookup is not null) return _asyncLookup(sessionId).GetAwaiter().GetResult();
        return null;
    }

    private async ValueTask<SessionLedgerState?> InspectAsync(string sessionId)
    {
        if (_asyncLookup is not null) return await _asyncLookup(sessionId).ConfigureAwait(false);
        if (_ledger is not null) return _ledger.Inspect(sessionId);
        return null;
    }

    private SessionLedgerState RequireSelected()
    {
        if (_selectedId is null || Inspect(_selectedId) is not { } state || state.Id != _selectedId)
            throw new InvalidOperationException("SESSION_SELECTION_REQUIRED");
        if (state.IsArchived) throw new InvalidOperationException("SESSION_ARCHIVED");
        return state;
    }

    private async ValueTask<SessionLedgerState> RequireSelectedAsync()
    {
        var selectedId = _selectedId;
        if (selectedId is null || (await InspectAsync(selectedId).ConfigureAwait(false)) is not { } state || state.Id != selectedId)
            throw new InvalidOperationException("SESSION_SELECTION_REQUIRED");
        if (state.IsArchived) throw new InvalidOperationException("SESSION_ARCHIVED");
        return state;
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);

    private void RequireCurrentOperation(int operation, string sessionId)
    {
        ThrowIfDisposed();
        if (operation != _draftOperation || _selectedId != sessionId)
            throw new InvalidOperationException("STALE_OR_CHANGED_TRANSFER_REVIEW");
    }

    private sealed record PendingReview(string ReviewId, string SessionId, long LedgerVersion,
        string Direction, string Text, DateTimeOffset CreatedAt);
}

public sealed record LedgerDraftBuffers(string TerminalInput, string ChatInput);
public sealed record LedgerDraftEditorState(string Input, string CommandInput);
public sealed record LedgerDiscardedDrafts(string SessionId, LedgerDraftBuffers Buffers, LedgerDraftEditorState Editor);

/// <summary>Human-only review descriptor; never log PreviewText or serialize it to CI.</summary>
public sealed record LedgerDraftReview(
    string Schema, string ReviewId, string SessionId, string Direction,
    string PreviewText, int PreviewBytes, int ExpiresAfterSeconds,
    bool Applied, bool ChatSubmitted, bool CommandExecuted);

/// <summary>Safe structured receipt contains no draft text.</summary>
public sealed record LedgerDraftStageReceipt(
    string Schema, string SessionId, string Direction, string Destination,
    bool Staged, bool ChatSubmitted, bool CommandExecuted, bool RemoteRequestCreated);


public sealed record LedgerDraftPendingReviewState(
    string ReviewId, string SessionId, long LedgerVersion,
    string Direction, string Text, DateTimeOffset CreatedAt);

public sealed record LedgerDraftSnapshot(
    string? SelectedId,
    LedgerDraftPendingReviewState? PendingReview,
    IReadOnlyDictionary<string, LedgerDraftBuffers>? Buffers,
    IReadOnlyDictionary<string, LedgerDraftEditorState>? Editors = null);
