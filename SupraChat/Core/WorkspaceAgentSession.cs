using System.Text.Json;

namespace SupraChat.Core;

public sealed record WorkspaceAgentBinding(string WorkspaceId, string SessionId, string WorkingDirectory);
public sealed record WorkspaceAgentMessage(string Id, string Role, string Text, bool Truncated = false);
public sealed record WorkspaceAgentActivity(long Sequence, string Method, string Detail);
public sealed record WorkspaceAgentQuestion(string Id, string Header, string Question, bool AllowOther,
    IReadOnlyList<WorkspaceAgentOption> Options);
public sealed record WorkspaceAgentOption(string Label, string Description);
public sealed record WorkspaceAgentRequest(Guid Token, string Id, string Method, string Kind,
    string ThreadId, string TurnId, string ItemId, string Summary, string Detail, bool CanAccept,
    IReadOnlyList<WorkspaceAgentQuestion> Questions, bool Responding = false)
{
    public bool IsBlocking { get; init; } = true;
}
public sealed record WorkspaceAgentSnapshot(Guid BindingEpoch, string WorkspaceId, string SessionId,
    string WorkingDirectory, string Engine, string Phase, string? ThreadId, string? TurnId,
    string? Model, string? ModelProvider, string? ServerUserAgent, IReadOnlyList<string> ObservedModelIds,
    bool Connected, bool HasActiveTurn, IReadOnlyList<WorkspaceAgentMessage> Messages,
    IReadOnlyList<WorkspaceAgentActivity> Activity, IReadOnlyList<WorkspaceAgentRequest> PendingRequests,
    IReadOnlyList<string> ProtocolFaults, long ObservedEventCount, long TrimmedMessageCharacters,
    long Revision, CodexProtocolHealth? ProtocolHealth, string Notice)
{
    public string? ApprovalPolicy { get; init; }
    public string? ApprovalReviewer { get; init; }
    public string? Sandbox { get; init; }
    public DateTimeOffset? ModelInventoryObservedAt { get; init; }
    public bool ModelInventoryCurrent { get; init; }
    public bool ModelAvailabilityPollingEnabled { get; init; }
    public bool ModelAvailabilityPollInFlight { get; init; }
    public DateTimeOffset? ModelAvailabilityNextCheckAt { get; init; }
}

/// <summary>
/// A bounded, in-process projection of one Codex-owned thread. It is neither a
/// second transcript database nor a cross-process/human identity authority.
/// Every mutation is scoped to an immutable workspace binding epoch. Codex owns
/// auth, model execution, sandboxing and durable native history.
/// </summary>
public sealed class WorkspaceAgentSession : IAsyncDisposable
{
    public const int MaximumPromptCharacters = 16384;
    public const int MaximumMessageCharacters = 16384;
    public const int MaximumTranscriptCharacters = 65536;
    public const int MaximumMessages = 64;
    public const int MaximumActivities = 96;
    public const int MaximumPendingRequests = 16;
    private readonly object _sync = new();
    private readonly SemaphoreSlim _operations = new(1, 1);
    private readonly SemaphoreSlim _eventGate = new(1, 1);
    private readonly SemaphoreSlim _modelInventoryGate = new(1, 1);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Func<CancellationToken, Task<CodexAppServerClient>> _start;
    private readonly Func<CancellationToken, Task> _waitForNextModelPoll;
    private readonly List<WorkspaceAgentMessage> _messages = new();
    private readonly List<WorkspaceAgentActivity> _activities = new();
    private readonly List<WorkspaceAgentRequest> _requests = new();
    private readonly List<string> _faults = new();
    private readonly Queue<CodexProtocolEvent> _earlyEvents = new();
    private readonly Dictionary<string, (string Detail, bool Complete)> _fileChanges = new(StringComparer.Ordinal);
    private CodexAppServerClient? _client;
    private CodexAppServerClient.CodexEventSubscription? _subscription;
    private Task _monitor = Task.CompletedTask;
    private Task _modelPoll = Task.CompletedTask;
    private Task _modelPollRetirements = Task.CompletedTask;
    private CancellationTokenSource? _modelPollCancellation;
    private long _modelPollGeneration;
    private bool _modelAvailabilityPollingEnabled;
    private bool _modelAvailabilityPollInFlight;
    private DateTimeOffset? _modelAvailabilityNextCheckAt;
    private Task? _closing;
    private string _phase = "disconnected";
    private string? _threadId, _turnId, _model, _modelProvider, _serverUserAgent;
    private string? _approvalPolicy, _approvalReviewer, _sandbox;
    private string[] _models = Array.Empty<string>();
    private DateTimeOffset? _modelInventoryObservedAt;
    private bool _modelInventoryCurrent;
    private string _notice = "Connect to Codex when ready. Native Codex sign-in and history remain separate from ChatGPT in the browser.";
    private long _revision, _eventCount, _trimmed, _activitySequence;
    private bool _awaitingTurn;
    private bool _closingRequested;

    public WorkspaceAgentSession(WorkspaceAgentBinding binding)
        : this(binding, token => CodexAppServerClient.StartNativeAsync(binding.WorkingDirectory, token)) { }

    internal WorkspaceAgentSession(WorkspaceAgentBinding binding,
        Func<CancellationToken, Task<CodexAppServerClient>> start,
        Func<CancellationToken, Task>? waitForNextModelPoll = null)
    {
        ArgumentNullException.ThrowIfNull(binding);
        if (string.IsNullOrWhiteSpace(binding.WorkspaceId) || string.IsNullOrWhiteSpace(binding.SessionId) ||
            !Path.IsPathFullyQualified(binding.WorkingDirectory))
            throw new ArgumentException("AGENT_BINDING_INVALID");
        Binding = binding with { WorkingDirectory = Path.GetFullPath(binding.WorkingDirectory) };
        _start = start;
        _waitForNextModelPoll = waitForNextModelPoll ?? (token => Task.Delay(TimeSpan.FromMinutes(2), token));
    }

    public WorkspaceAgentBinding Binding { get; }
    public Guid BindingEpoch { get; } = Guid.NewGuid();
    public event Action? Changed;
    public WorkspaceAgentSnapshot Snapshot
    {
        get
        {
            lock (_sync) return new(BindingEpoch, Binding.WorkspaceId, Binding.SessionId, Binding.WorkingDirectory,
                "codex-app-server", _phase, _threadId, _turnId, _model, _modelProvider, _serverUserAgent,
                _models.ToArray(), _client?.IsRunning == true, ActiveTurn, _messages.ToArray(), _activities.ToArray(),
                _requests.ToArray(), _faults.ToArray(), _eventCount, _trimmed, _revision,
                _client?.ProtocolHealth, _notice)
                { ApprovalPolicy = _approvalPolicy, ApprovalReviewer = _approvalReviewer, Sandbox = _sandbox,
                    ModelInventoryObservedAt = _modelInventoryObservedAt, ModelInventoryCurrent = _modelInventoryCurrent,
                    ModelAvailabilityPollingEnabled = _modelAvailabilityPollingEnabled,
                    ModelAvailabilityPollInFlight = _modelAvailabilityPollInFlight,
                    ModelAvailabilityNextCheckAt = _modelAvailabilityNextCheckAt };
        }
    }
    private bool ActiveTurn => _phase is "starting" or "running" or "waiting" or "interrupting";
    private bool HasBlockingRequests => _requests.Any(x => x.IsBlocking);

    public async Task ConnectAsync(Guid epoch, string? model = null, CancellationToken cancellationToken = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, cancellationToken);
        linked.CancelAfter(TimeSpan.FromSeconds(30));
        await _operations.WaitAsync(linked.Token).ConfigureAwait(false);
        var started = false;
        try
        {
            lock (_sync)
            {
                RequireEpoch(epoch);
                if (_phase != "disconnected") throw new InvalidOperationException("AGENT_ALREADY_CONNECTED_OR_CLOSED");
                if (!Directory.Exists(Binding.WorkingDirectory)) throw new InvalidOperationException("AGENT_WORKSPACE_UNAVAILABLE");
                if (model?.Length > 200) throw new ArgumentException("AGENT_MODEL_INVALID");
                _phase = "connecting";
                started = true;
                _notice = "Connecting to the installed Codex app-server using its native account.";
            }
            Publish();
            var client = await _start(linked.Token).ConfigureAwait(false);
            lock (_sync)
            {
                _client = client;
                RequireEpoch(epoch);
                _serverUserAgent = Limit(client.ServerUserAgent ?? "unknown", 256);
                _subscription = client.SubscribeEvents();
                _monitor = Task.Run(MonitorAsync);
            }
            var account = await client.RequestAsync("account/read", Json(new { refreshToken = false }), linked.Token).ConfigureAwait(false);
            if (Bool(account, "requiresOpenaiAuth") &&
                (!account.TryGetProperty("account", out var accountInfo) || accountInfo.ValueKind == JsonValueKind.Null))
                throw new InvalidOperationException("AGENT_NATIVE_SIGN_IN_REQUIRED");
            // Availability observation is explicit and bounded. A listed model is
            // not a successful invocation or owner-device qualification.
            var models = await client.RequestAsync("model/list", Json(new { limit = 64 }), linked.Token).ConfigureAwait(false);
            lock (_sync)
            {
                RequireEpoch(epoch);
                SetModelInventory(models);
            }
            var parameters = new Dictionary<string, object?>
            {
                ["cwd"] = Binding.WorkingDirectory,
                ["approvalPolicy"] = "on-request",
                ["sandbox"] = "workspace-write"
            };
            if (!string.IsNullOrWhiteSpace(model)) parameters["model"] = model.Trim();
            var response = await client.RequestAsync("thread/start", Json(parameters), linked.Token).ConfigureAwait(false);
            lock (_sync)
            {
                RequireEpoch(epoch);
                var actualDirectory = Required(response, "cwd");
                if (!Path.IsPathFullyQualified(actualDirectory) ||
                    !string.Equals(Path.GetFullPath(actualDirectory), Binding.WorkingDirectory,
                        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                    throw new CodexProtocolException("AGENT_WORKSPACE_MISMATCH");
                _approvalPolicy = Required(response, "approvalPolicy");
                _approvalReviewer = Required(response, "approvalsReviewer");
                _sandbox = Text(RequiredObject(response, "sandbox"), "type");
                if (_approvalPolicy != "on-request" || _sandbox != "workspaceWrite")
                    throw new CodexProtocolException("AGENT_EXECUTION_POLICY_MISMATCH");
                _threadId = Required(RequiredObject(response, "thread"), "id");
                _model = Text(response, "model");
                _modelProvider = Text(response, "modelProvider");
                _phase = "ready";
                _notice = "Native thread ready. Send starts a model turn with workspace-write sandbox and on-request approvals.";
                AddActivity("thread/start", "Native thread created; no model turn sent.");
                if (_modelAvailabilityPollingEnabled) StartModelPollLocked();
            }
            Publish();
        }
        catch (Exception error)
        {
            if (started) await FailAsync(ErrorCode(error)).ConfigureAwait(false);
            throw;
        }
        finally { _operations.Release(); }
    }

    public Task RefreshModelInventoryAsync(Guid epoch, CancellationToken cancellationToken = default) =>
        RefreshModelInventoryCoreAsync(epoch, null, cancellationToken);

    /// <summary>Controls only availability metadata polling. It never interrupts a model turn.</summary>
    public Task SetModelAvailabilityPollingAsync(Guid epoch, bool enabled)
    {
        Task stopped;
        lock (_sync)
        {
            RequireEpoch(epoch);
            if (_modelAvailabilityPollingEnabled == enabled) return _modelPollRetirements;
            _modelAvailabilityPollingEnabled = enabled;
            stopped = RetireModelPollLocked();
            if (enabled && _client?.IsRunning == true && _threadId is not null) StartModelPollLocked();
            AddActivity("model/list/watch", enabled
                ? "Periodic availability checks enabled locally; no model inference."
                : "Periodic availability checks paused; manual Refresh remains available.");
        }
        Publish();
        return stopped;
    }

    private void StartModelPollLocked()
    {
        var generation = ++_modelPollGeneration;
        var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _modelPollCancellation = cancellation;
        _modelPoll = Task.Run(() => PollModelInventoryAsync(generation, cancellation));
    }

    private Task RetireModelPollLocked()
    {
        _modelPollGeneration++;
        _modelPollCancellation?.Cancel();
        _modelPollCancellation = null;
        _modelAvailabilityPollInFlight = false;
        _modelAvailabilityNextCheckAt = null;
        if (!_modelPoll.IsCompleted)
            _modelPollRetirements = _modelPollRetirements.IsCompleted ? _modelPoll : Task.WhenAll(_modelPollRetirements, _modelPoll);
        _modelPoll = Task.CompletedTask;
        return _modelPollRetirements;
    }

    private async Task RefreshModelInventoryCoreAsync(Guid epoch, long? pollGeneration, CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, cancellationToken);
        linked.CancelAfter(TimeSpan.FromSeconds(15));
        // Metadata has its own single-flight gate. A slow model/list response must
        // not hold the turn/send/steer gate or interrupt the agent's work.
        await _modelInventoryGate.WaitAsync(linked.Token).ConfigureAwait(false);
        var observing = false;
        try
        {
            lock (_sync)
            {
                RequireEpoch(epoch);
                if (_client?.IsRunning != true || _threadId is null) throw new InvalidOperationException("AGENT_CONNECT_FIRST");
                if (pollGeneration is { } generation &&
                    (!_modelAvailabilityPollingEnabled || generation != _modelPollGeneration)) return;
                observing = true;
                if (pollGeneration is not null) _modelAvailabilityPollInFlight = true;
            }
            if (pollGeneration is not null) Publish();
            var models = await _client!.RequestAsync("model/list", Json(new { limit = 64 }), linked.Token).ConfigureAwait(false);
            lock (_sync)
            {
                RequireEpoch(epoch);
                if (pollGeneration is { } generation &&
                    (!_modelAvailabilityPollingEnabled || generation != _modelPollGeneration || linked.IsCancellationRequested)) return;
                SetModelInventory(models);
                AddActivity("model/list", "Native model availability observed. This is not a model behavior evaluation.");
            }
            Publish();
        }
        catch (Exception) when (observing && !_closingRequested)
        {
            var publishGap = false;
            lock (_sync)
            {
                // A local pause is not a failed observation. Ignore the fenced
                // response/gap of the cancelled generation, retaining its real
                // prior timestamp and the currently active turn.
                if (pollGeneration is null || (pollGeneration == _modelPollGeneration && !cancellationToken.IsCancellationRequested))
                {
                    _modelInventoryCurrent = false;
                    AddActivity("model/list", "Availability observation gap; previous inventory is retained as stale evidence.");
                    publishGap = true;
                }
            }
            if (publishGap) Publish();
            throw;
        }
        finally
        {
            lock (_sync)
                if (pollGeneration == _modelPollGeneration) _modelAvailabilityPollInFlight = false;
            _modelInventoryGate.Release();
        }
    }

    private void SetModelInventory(JsonElement response)
    {
        var data = RequiredObject(response, "data");
        if (data.ValueKind != JsonValueKind.Array) throw new CodexProtocolException("AGENT_MODEL_INVENTORY_INVALID");
        _models = data.EnumerateArray().Select(x => Text(x, "id")).Where(x => x is { Length: > 0 and <= 200 })
            .Cast<string>().Distinct(StringComparer.Ordinal).Take(64).ToArray();
        _modelInventoryObservedAt = DateTimeOffset.UtcNow;
        // A bounded first page with more pages, or malformed identifiers, is an
        // incomplete inventory. Do not turn truncation into a complete baseline.
        _modelInventoryCurrent = !HasValue(response, "nextCursor") && data.GetArrayLength() <= 64 &&
            _models.Length == data.GetArrayLength();
    }

    private async Task PollModelInventoryAsync(long generation, CancellationTokenSource cancellation)
    {
        using var ownedCancellation = cancellation;
        var token = cancellation.Token;
        try
        {
            while (!token.IsCancellationRequested)
            {
                lock (_sync)
                {
                    if (generation != _modelPollGeneration || !_modelAvailabilityPollingEnabled) return;
                    _modelAvailabilityNextCheckAt = DateTimeOffset.UtcNow.AddMinutes(2);
                }
                Publish();
                await _waitForNextModelPoll(token).ConfigureAwait(false);
                lock (_sync)
                {
                    if (generation != _modelPollGeneration || !_modelAvailabilityPollingEnabled) return;
                    _modelAvailabilityNextCheckAt = null;
                }
                try { await RefreshModelInventoryCoreAsync(BindingEpoch, generation, token).ConfigureAwait(false); }
                catch (Exception) when (!token.IsCancellationRequested) { /* Gap is visible in the snapshot. */ }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception) when (token.IsCancellationRequested) { /* Native teardown may also close a pending read. */ }
        finally
        {
            lock (_sync)
            {
                if (generation == _modelPollGeneration)
                {
                    _modelPollCancellation = null;
                    _modelAvailabilityPollInFlight = false;
                    _modelAvailabilityNextCheckAt = null;
                }
            }
        }
    }

    public async Task SendAsync(Guid epoch, string text, bool steer = false, CancellationToken cancellationToken = default)
    {
        ValidatePrompt(text);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, cancellationToken);
        linked.CancelAfter(TimeSpan.FromSeconds(30));
        await _operations.WaitAsync(linked.Token).ConfigureAwait(false);
        string thread;
        string? turn;
        try
        {
            lock (_sync)
            {
                RequireEpoch(epoch);
                thread = _threadId ?? throw new InvalidOperationException("AGENT_CONNECT_FIRST");
                turn = _turnId;
                if (steer ? !ActiveTurn || _awaitingTurn || turn is null : ActiveTurn || _phase is not ("ready" or "completed" or "interrupted" or "failed"))
                    throw new InvalidOperationException("AGENT_TURN_STATE_CHANGED");
                if (!steer)
                {
                    _awaitingTurn = true;
                    _turnId = null;
                    _phase = "starting";
                    _fileChanges.Clear();
                    _requests.Clear();
                }
                _notice = steer ? "Sending steering input to the active turn." : "Submitting a turn; acceptance is not completion.";
            }
            Publish();
            var parameters = steer ? Json(new { threadId = thread, expectedTurnId = turn,
                input = new[] { new { type = "text", text } } }) : CodexAppServerClient.BuildTurnStartParams(thread, text);
            var response = await _client!.RequestAsync(steer ? "turn/steer" : "turn/start", parameters, linked.Token).ConfigureAwait(false);
            await _eventGate.WaitAsync(linked.Token).ConfigureAwait(false);
            try
            {
                lock (_sync)
                {
                    RequireEpoch(epoch);
                    if (!steer)
                    {
                        _turnId = Required(RequiredObject(response, "turn"), "id");
                        _awaitingTurn = false;
                        _phase = "running";
                    }
                    else if (Text(response, "turnId") is { } actual && actual != turn)
                        throw new CodexProtocolException("AGENT_STEER_ID_MISMATCH");
                    AddMessage(new(Guid.NewGuid().ToString("N"), "user", text));
                    _notice = steer ? "Steering input accepted; waiting for turn events." : "Turn accepted; waiting for native completion.";
                }
                while (true)
                {
                    CodexProtocolEvent? buffered;
                    lock (_sync) buffered = _earlyEvents.Count == 0 ? null : _earlyEvents.Dequeue();
                    if (buffered is null) break;
                    await HandleEventAsync(buffered, buffered: true).ConfigureAwait(false);
                }
            }
            finally { _eventGate.Release(); }
            Publish();
        }
        catch (InvalidOperationException error)
        {
            // Predispatch refusals must not kill a healthy existing turn.
            lock (_sync)
                if (!_awaitingTurn && error.Message.StartsWith("AGENT_", StringComparison.Ordinal)) throw;
            await FailAsync(ErrorCode(error)).ConfigureAwait(false);
            throw;
        }
        catch (CodexRpcException)
        {
            lock (_sync)
            {
                if (!_closingRequested)
                {
                    if (_awaitingTurn) { _awaitingTurn = false; _phase = "failed"; _earlyEvents.Clear(); }
                    _notice = "Codex refused the request. Your draft is retained; review account, model, policy or turn state.";
                    AddFault("AGENT_RPC_REFUSED");
                }
            }
            Publish();
            throw;
        }
        catch (Exception error) { await FailAsync(ErrorCode(error)).ConfigureAwait(false); throw; }
        finally { _operations.Release(); }
    }

    public async Task InterruptAsync(Guid epoch, CancellationToken cancellationToken = default)
    {
        string thread, turn;
        lock (_sync)
        {
            RequireEpoch(epoch);
            if (!ActiveTurn || _awaitingTurn || _threadId is null || _turnId is null)
                throw new InvalidOperationException("AGENT_NO_KNOWN_ACTIVE_TURN");
            thread = _threadId; turn = _turnId;
            _phase = "interrupting";
            _notice = "Interrupt requested. Waiting for Codex to report the turn's outcome.";
        }
        Publish();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, cancellationToken);
        linked.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            await _client!.RequestAsync("turn/interrupt", Json(new { threadId = thread, turnId = turn }), linked.Token).ConfigureAwait(false);
            lock (_sync) AddActivity("turn/interrupt", "Request acknowledged; completion is still determined by native events.");
            Publish();
        }
        catch (Exception error) { await FailAsync(ErrorCode(error)).ConfigureAwait(false); throw; }
    }

    public async Task RespondAsync(Guid epoch, Guid requestToken, string decision,
        IReadOnlyDictionary<string, string>? answers = null, CancellationToken cancellationToken = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, cancellationToken);
        linked.CancelAfter(TimeSpan.FromSeconds(10));
        await _operations.WaitAsync(linked.Token).ConfigureAwait(false);
        WorkspaceAgentRequest request;
        JsonElement result = default;
        var reject = false;
        try
        {
            lock (_sync)
            {
                RequireEpoch(epoch);
                request = _requests.FirstOrDefault(x => x.Token == requestToken)
                    ?? throw new InvalidOperationException("AGENT_REQUEST_STALE");
                if (!ActiveTurn || request.ThreadId != _threadId || request.TurnId != _turnId || request.Responding)
                    throw new InvalidOperationException("AGENT_REQUEST_STALE");
                if (request.Kind == "userInput")
                {
                    if (decision == "cancel") reject = true;
                    else
                    {
                        if (decision != "answer" || answers is null || answers.Count != request.Questions.Count)
                            throw new ArgumentException("AGENT_ANSWERS_INVALID");
                        var mapped = new Dictionary<string, object>();
                        foreach (var question in request.Questions)
                        {
                            if (!answers.TryGetValue(question.Id, out var answer) || string.IsNullOrWhiteSpace(answer) || answer.Length > 4096 ||
                                (!question.AllowOther && question.Options.Count > 0 && !question.Options.Any(o => o.Label == answer)))
                                throw new ArgumentException("AGENT_ANSWERS_INVALID");
                            mapped[question.Id] = new { answers = new[] { answer } };
                        }
                        result = Json(new { answers = mapped });
                    }
                }
                else
                {
                    if (decision is not ("accept" or "decline" or "cancel") || (decision == "accept" && !request.CanAccept))
                        throw new ArgumentException("AGENT_DECISION_UNSUPPORTED");
                    result = Json(new { decision });
                }
                _requests[_requests.IndexOf(request)] = request with { Responding = true };
            }
            Publish();
            if (reject) await _client!.RespondErrorAsync(request.Id, -32000, "Request cancelled by local operator.", linked.Token).ConfigureAwait(false);
            else await _client!.RespondAsync(request.Id, result, linked.Token).ConfigureAwait(false);
            lock (_sync)
            {
                _requests.RemoveAll(x => x.Token == requestToken);
                if (_phase == "waiting" && !HasBlockingRequests) _phase = "running";
                AddActivity(request.Method, "Operator response sent; awaiting native item/turn outcome.");
            }
            Publish();
        }
        catch (InvalidOperationException error) when (error.Message == "CODEX_SERVER_REQUEST_STALE")
        {
            lock (_sync)
            {
                _requests.RemoveAll(x => x.Token == requestToken);
                if (_phase == "waiting" && !HasBlockingRequests) _phase = "running";
            }
            Publish();
            throw;
        }
        catch (Exception error) when (error is IOException or OperationCanceledException)
        {
            await FailAsync(ErrorCode(error)).ConfigureAwait(false);
            throw;
        }
        finally { _operations.Release(); }
    }

    private async Task MonitorAsync()
    {
        try
        {
            await foreach (var evt in _subscription!.Reader.ReadAllAsync(_lifetime.Token).ConfigureAwait(false))
            {
                await _eventGate.WaitAsync(_lifetime.Token).ConfigureAwait(false);
                try { await HandleEventAsync(evt).ConfigureAwait(false); }
                finally { _eventGate.Release(); }
            }
            if (!_closingRequested) await FailAsync("AGENT_EVENT_STREAM_CLOSED").ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception error) { if (!_closingRequested) await FailAsync(ErrorCode(error)).ConfigureAwait(false); }
    }

    private async Task HandleEventAsync(CodexProtocolEvent evt, bool buffered = false)
    {
        string? refusal = null;
        lock (_sync)
        {
            if (_closingRequested) return;
            if (!buffered) _eventCount++;
            var p = evt.Payload;
            if (_awaitingTurn && Text(p, "threadId") == _threadId)
            {
                if (_earlyEvents.Count == 64) throw new CodexProtocolException("AGENT_EARLY_EVENT_OVERFLOW");
                _earlyEvents.Enqueue(evt);
                return;
            }
            if (evt.Kind == "server-request")
            {
                if (!ActiveTurn || Text(p, "threadId") != _threadId || Text(p, "turnId") != _turnId)
                    refusal = "AGENT_REQUEST_WRONG_CONTEXT";
                else if (_requests.Count >= MaximumPendingRequests)
                    refusal = "AGENT_REQUEST_LIMIT";
                else
                {
                    try
                    {
                        var request = ParseRequest(evt);
                        _requests.Add(request);
                        if (request.IsBlocking) _phase = "waiting";
                        _notice = request.IsBlocking ? "Codex is waiting for an operator response to a typed request." :
                            "Codex requested input; this nonblocking request allows the turn to continue.";
                    }
                    catch (Exception error) when (error is InvalidOperationException or JsonException or ArgumentException)
                    { refusal = "AGENT_REQUEST_UNSUPPORTED"; }
                }
                if (refusal is not null) { AddFault(refusal); AddActivity(Limit(evt.Method ?? "unknown", 120), refusal); }
            }
            else if (evt.Kind == "notification" && Text(p, "threadId") == _threadId)
            {
                if (evt.Method == "serverRequest/resolved")
                {
                    var resolved = p.TryGetProperty("requestId", out var id) ? (id.ValueKind == JsonValueKind.String ? id.GetString() : id.GetRawText()) : null;
                    _requests.RemoveAll(x => x.Id == resolved);
                    if (_phase == "waiting" && !HasBlockingRequests) _phase = "running";
                }
                else if (evt.Method == "turn/completed" && p.TryGetProperty("turn", out var completed) && Text(completed, "id") == _turnId)
                {
                    var status = Text(completed, "status");
                    _phase = status is "completed" or "interrupted" or "failed" ? status : "faulted";
                    if (_phase == "faulted") AddFault("AGENT_UNKNOWN_TURN_STATUS");
                    _requests.Clear();
                    _notice = "Codex reported turn " + _phase + ". Workspace acceptance still requires review of the resulting work.";
                    AddActivity("turn/completed", _phase);
                }
                else if (Text(p, "turnId") == _turnId && _turnId is not null)
                {
                    if (evt.Method == "item/agentMessage/delta")
                    {
                        var itemId = Required(p, "itemId");
                        var delta = Required(p, "delta");
                        var index = _messages.FindIndex(x => x.Id == itemId && x.Role == "assistant");
                        var prior = index >= 0 ? _messages[index] : new WorkspaceAgentMessage(itemId, "assistant", "");
                        var message = prior with { Text = prior.Text + delta };
                        if (index >= 0) _messages.RemoveAt(index);
                        AddMessage(message);
                    }
                    else if (evt.Method is "item/started" or "item/completed")
                    {
                        var item = RequiredObject(p, "item");
                        var type = Required(item, "type");
                        var itemId = Required(item, "id");
                        if (type == "agentMessage" && evt.Method == "item/completed" && Text(item, "text") is { } final)
                        {
                            _messages.RemoveAll(x => x.Id == itemId && x.Role == "assistant");
                            AddMessage(new(itemId, "assistant", final));
                        }
                        else if (type == "fileChange" && item.TryGetProperty("changes", out var changes))
                        {
                            var raw = changes.GetRawText();
                            if (_fileChanges.Count >= 16) _fileChanges.Remove(_fileChanges.Keys.First());
                            _fileChanges[itemId] = (Limit(raw, 16384), raw.Length <= 16384);
                        }
                        AddActivity(evt.Method, Limit(type + " " + (Text(item, "status") ?? ""), 160));
                    }
                    else if (evt.Method == "error")
                    {
                        AddFault("AGENT_NATIVE_TURN_ERROR");
                        AddActivity("error", "Codex reported an error; completion status remains native-owned.");
                    }
                    else if (evt.Method is "item/commandExecution/outputDelta" or "item/fileChange/outputDelta")
                    {
                        AddActivity(evt.Method, Limit(Text(p, "delta") ?? "", 1024));
                    }
                    else AddActivity(Limit(evt.Method ?? "unknown", 120), "Observed native event.");
                }
            }
        }
        if (refusal is not null && evt.Id is { } requestId)
        {
            try { await _client!.RespondErrorAsync(requestId, -32601, refusal, _lifetime.Token).ConfigureAwait(false); }
            catch (InvalidOperationException error) when (error.Message == "CODEX_SERVER_REQUEST_STALE") { }
        }
        Publish();
    }

    private WorkspaceAgentRequest ParseRequest(CodexProtocolEvent evt)
    {
        var p = evt.Payload;
        var thread = Required(p, "threadId"); var turn = Required(p, "turnId"); var item = Required(p, "itemId");
        var summary = ""; var detail = ""; var canAccept = false; var kind = "";
        var questions = new List<WorkspaceAgentQuestion>();
        if (evt.Method == "item/commandExecution/requestApproval")
        {
            kind = "command";
            var command = Text(p, "command"); var cwd = Text(p, "cwd");
            var actionKind = Text(p, "kind") ?? "command";
            // Network-only, stdin, remote-environment and expanded permission
            // requests need dedicated reviews; never mislabel them as a command.
            canAccept = actionKind == "command" && !string.IsNullOrEmpty(command) && command.Length <= 8192 &&
                !string.IsNullOrEmpty(cwd) && cwd.Length <= 4096 && !HasValue(p, "networkApprovalContext") &&
                !HasValue(p, "environmentId") && !HasValue(p, "additionalPermissions") &&
                (Text(p, "reason")?.Length ?? 0) <= 4096 &&
                OnlyFields(p, "kind", "threadId", "turnId", "itemId", "startedAtMs", "approvalId", "environmentId",
                    "reason", "networkApprovalContext", "command", "cwd", "commandActions", "proposedExecpolicyAmendment", "proposedNetworkPolicyAmendments");
            summary = "Command approval — this request only";
            detail = "Kind: " + actionKind + "\nDirectory: " + cwd + "\nCommand:\n" + command + "\nReason: " + Text(p, "reason");
            if (!canAccept) detail += "\nThis request needs a review surface not supported here. Decline or cancel it.";
        }
        else if (evt.Method == "item/fileChange/requestApproval")
        {
            kind = "fileChange";
            summary = "File change approval — this request only";
            var preview = _fileChanges.GetValueOrDefault(item);
            canAccept = preview.Complete && !HasValue(p, "grantRoot") && (Text(p, "reason")?.Length ?? 0) <= 2000 &&
                OnlyFields(p, "threadId", "turnId", "itemId", "startedAtMs", "reason", "grantRoot");
            detail = "Reason: " + Text(p, "reason") + "\nProposed changes:\n" + (preview.Detail ?? "No complete file-change preview available.");
            if (!canAccept) detail += "\nAcceptance is unavailable for incomplete previews or session-wide grantRoot requests.";
        }
        else if (evt.Method == "item/tool/requestUserInput")
        {
            kind = "userInput"; summary = "Codex requests your input";
            var values = RequiredObject(p, "questions");
            if (values.ValueKind != JsonValueKind.Array || values.GetArrayLength() is < 1 or > 3)
                throw new InvalidOperationException("AGENT_QUESTIONS_UNSUPPORTED");
            foreach (var q in values.EnumerateArray())
            {
                if (Bool(q, "isSecret")) throw new InvalidOperationException("AGENT_SECRET_INPUT_UNSUPPORTED");
                var options = new List<WorkspaceAgentOption>();
                if (q.TryGetProperty("options", out var opts) && opts.ValueKind == JsonValueKind.Array)
                {
                    if (opts.GetArrayLength() > 12) throw new InvalidOperationException("AGENT_OPTIONS_LIMIT");
                    foreach (var option in opts.EnumerateArray())
                        options.Add(new(RequiredBounded(option, "label", 200), RequiredBounded(option, "description", 2000)));
                }
                var id = RequiredBounded(q, "id", 200);
                if (questions.Any(x => x.Id == id)) throw new InvalidOperationException("AGENT_QUESTION_COLLISION");
                questions.Add(new(id, RequiredBounded(q, "header", 200), RequiredBounded(q, "question", 4000),
                    Bool(q, "isOther") || options.Count == 0, options));
            }
            canAccept = true;
        }
        else throw new InvalidOperationException("AGENT_REQUEST_UNSUPPORTED");
        return new(Guid.NewGuid(), evt.Id!, evt.Method!, kind, thread, turn, item,
            summary, Limit(detail, 20000), canAccept, questions)
            { IsBlocking = kind != "userInput" || Bool(p, "isBlocking") };
    }

    private void AddMessage(WorkspaceAgentMessage message)
    {
        if (message.Text.Length > MaximumMessageCharacters)
        {
            _trimmed += message.Text.Length - MaximumMessageCharacters;
            message = message with { Text = message.Text[^MaximumMessageCharacters..], Truncated = true };
        }
        _messages.Add(message);
        while (_messages.Count > MaximumMessages || _messages.Sum(x => x.Text.Length) > MaximumTranscriptCharacters)
        { _trimmed += _messages[0].Text.Length; _messages.RemoveAt(0); }
    }
    private void AddActivity(string method, string detail)
    {
        _activities.Add(new(++_activitySequence, Limit(method, 120), Limit(detail, 1024)));
        if (_activities.Count > MaximumActivities) _activities.RemoveAt(0);
    }
    private void AddFault(string code)
    {
        if (_faults.Count == 16) _faults.RemoveAt(0);
        _faults.Add(code);
    }
    private void RequireEpoch(Guid epoch)
    {
        if (epoch != BindingEpoch || _closingRequested || _phase is "closed" or "faulted")
            throw new InvalidOperationException("AGENT_BINDING_STALE");
    }
    private void Publish()
    {
        lock (_sync) _revision++;
        Changed?.Invoke();
    }
    private async Task FailAsync(string code)
    {
        lock (_sync)
        {
            if (_closingRequested) return;
            _phase = "faulted"; _awaitingTurn = false; _earlyEvents.Clear(); _requests.Clear();
            _modelInventoryCurrent = false;
            RetireModelPollLocked();
            AddFault(code);
            _notice = code == "AGENT_NATIVE_SIGN_IN_REQUIRED"
                ? "Sign in using the installed Codex CLI, then reconnect here. Browser sign-in is a separate account session."
                : "Agent stopped: " + code + ". Completion is unverified. Your draft remains available; reconnect explicitly.";
        }
        Publish();
        _lifetime.Cancel();
        if (_client is { } client) await client.DisposeAsync().ConfigureAwait(false);
    }
    public Task CloseAsync()
    {
        lock (_sync)
        {
            if (_closing is not null) return _closing;
            _closingRequested = true;
            _phase = "closing";
            _requests.Clear(); _earlyEvents.Clear();
            RetireModelPollLocked();
            _notice = "Closing the owned app-server. No provider completion is inferred.";
            _lifetime.Cancel();
            return _closing = CloseCoreAsync();
        }
    }
    private async Task CloseCoreAsync()
    {
        // Connect may still be returning an owned process. Wait for its bounded
        // operation to unwind, then dispose the latest assigned client.
        await _operations.WaitAsync().ConfigureAwait(false);
        await _modelInventoryGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_subscription is not null) await _subscription.DisposeAsync().ConfigureAwait(false);
            if (_client is not null) await _client.DisposeAsync().ConfigureAwait(false);
        }
        finally { _modelInventoryGate.Release(); _operations.Release(); }
        try { await Task.WhenAll(_monitor, _modelPoll, _modelPollRetirements).ConfigureAwait(false); } catch (OperationCanceledException) { }
        lock (_sync) { _phase = "closed"; _notice = "Owned app-server closed. Native history remains with Codex."; }
        Publish();
    }
    public ValueTask DisposeAsync() => new(CloseAsync());
    public static JsonElement Json<T>(T value) => JsonSerializer.SerializeToElement(value);
    private static string? Text(JsonElement value, string property) => value.ValueKind == JsonValueKind.Object &&
        value.TryGetProperty(property, out var part) && part.ValueKind == JsonValueKind.String ? part.GetString() : null;
    private static bool Bool(JsonElement value, string property) => value.ValueKind == JsonValueKind.Object &&
        value.TryGetProperty(property, out var part) && part.ValueKind == JsonValueKind.True;
    private static bool HasValue(JsonElement value, string property) => value.TryGetProperty(property, out var part) &&
        part.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined);
    private static bool OnlyFields(JsonElement value, params string[] fields) => value.EnumerateObject().All(x => fields.Contains(x.Name, StringComparer.Ordinal));
    private static JsonElement RequiredObject(JsonElement value, string property) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(property, out var part) ? part
        : throw new CodexProtocolException("AGENT_REQUIRED_FIELD_MISSING");
    private static string Required(JsonElement value, string property) => Text(value, property)
        ?? throw new CodexProtocolException("AGENT_REQUIRED_FIELD_MISSING");
    private static string RequiredBounded(JsonElement value, string property, int max)
    {
        var text = Required(value, property);
        return text.Length <= max ? text : throw new InvalidOperationException("AGENT_REQUEST_FIELD_TOO_LARGE");
    }
    private static string Limit(string text, int max) => text.Length <= max ? text : text[..max] + "…";
    private static void ValidatePrompt(string text)
    { if (string.IsNullOrWhiteSpace(text) || text.Length > MaximumPromptCharacters) throw new ArgumentException("AGENT_PROMPT_INVALID"); }
    private static string ErrorCode(Exception error) => error switch
    {
        CodexProtocolException protocol => protocol.Code,
        CodexRpcException => "AGENT_RPC_REFUSED",
        OperationCanceledException => "AGENT_REQUEST_CANCELLED_OR_TIMED_OUT",
        InvalidOperationException when error.Message.StartsWith("AGENT_", StringComparison.Ordinal) => error.Message,
        _ => "AGENT_CONNECTION_FAILED"
    };
}
