using System.Text.Json;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Threading;
using SupraChat.Core;

namespace SupraChat;

public partial class AgentWorkbenchView : UserControl
{
    private readonly Dictionary<WorkspaceAgentBinding, string> _drafts = new();
    private WorkspaceAgentSession? _session;
    private WorkspaceAgentBinding? _binding;
    private bool _current;
    private bool _closed;
    private bool _connectPending;
    private bool _availabilityPollingPreference;
    private int _refreshPosted;
    private long _promptRevision;
    private long _bindingRevision;
    private string _requestSignature = "";
    private readonly Dictionary<Guid, StackPanel> _requestViews = new();
    private Task _retirements = Task.CompletedTask;
    private string? _operationNotice;
    internal Func<WorkspaceAgentBinding, WorkspaceAgentSession> CreateSession { get; set; } = binding => new(binding);
    // Root composition can provide a drift evaluator without owning this view's
    // lifetime or gaining an automatic model-submission path.
    internal Func<WorkspaceAgentSnapshot, (string Summary, string? ReviewPacket)>? ObserveDrift { get; set; }
    private string? _reviewPacket;
    private Guid? _preparedDriftEpoch;
    private readonly WorkspaceAgentDriftTracker _driftTracker = new();

    public AgentWorkbenchView()
    {
        InitializeComponent();
        ObserveDrift = snapshot =>
        {
            var report = _driftTracker.Observe(snapshot);
            return (report.Summary, report.AdaptationRequest is null ? null : JsonSerializer.Serialize(report.AdaptationRequest,
                new JsonSerializerOptions { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower }));
        };
        AgentPromptInput.TextChanged += (_, _) => _promptRevision++;
        var shortcut = OperatingSystem.IsMacOS() ? "Command+Enter" : "Ctrl+Enter";
        AutomationProperties.SetAcceleratorKey(AgentSendButton, shortcut);
        AutomationProperties.SetHelpText(AgentPromptInput, shortcut + " sends a new turn. Enter inserts a line break. Use Steer for an active turn.");
        RefreshView();
    }

    internal WorkspaceAgentSnapshot? Snapshot => _session?.Snapshot;
    internal bool HasTransientWork => !string.IsNullOrEmpty(AgentPromptInput.Text) || _drafts.Values.Any(x => x.Length > 0) ||
        (_session?.Snapshot is { } snapshot && (snapshot.Connected || snapshot.HasActiveTurn || snapshot.PendingRequests.Count > 0));
    internal Task CloseCompletion => _retirements;
    internal void FocusInput() => AgentPromptInput.Focus();

    internal void Bind(WorkspaceAgentBinding binding)
    {
        if (_closed) return;
        binding = binding with { WorkingDirectory = Path.GetFullPath(binding.WorkingDirectory) };
        if (_current && _binding == binding) return;
        if (_binding is { } previous)
        {
            var text = AgentPromptInput.Text ?? "";
            if (text.Length == 0) _drafts.Remove(previous);
            else
            {
                if (!_drafts.ContainsKey(previous) && _drafts.Count >= 64)
                {
                    SuspendBinding();
                    _operationNotice = "Draft capacity reached. Copy or clear this retained draft, then refresh the workspace selection.";
                    RefreshView();
                    return;
                }
                _drafts[previous] = text;
            }
        }
        RetireSession();
        _bindingRevision++;
        _binding = binding;
        _current = true;
        _operationNotice = null;
        AgentPromptInput.Text = _drafts.GetValueOrDefault(binding, "");
        AgentDriftReview.Text = "";
        NewSession();
        RefreshView();
    }

    internal void SuspendBinding()
    {
        _current = false;
        _bindingRevision++;
        RetireSession();
        _operationNotice = "Workspace selection changed. The prior agent was closed; your draft is retained for its workspace.";
        RefreshView();
    }

    private void NewSession()
    {
        if (_binding is null || !_current || _closed) return;
        _session = CreateSession(_binding);
        // This is a per-view preference, not persisted task authority. Setting it
        // on a disconnected session does not start a process or a metadata read.
        _ = _session.SetModelAvailabilityPollingAsync(_session.BindingEpoch, _availabilityPollingPreference);
        _session.Changed += QueueRefresh;
        _requestSignature = "";
    }

    private void RetireSession()
    {
        if (_session is not { } previous) return;
        previous.Changed -= QueueRefresh;
        _session = null;
        var close = previous.CloseAsync();
        _retirements = _retirements.IsCompleted ? close : Task.WhenAll(_retirements, close);
        _requestSignature = "";
        _reviewPacket = null;
    }

    internal async Task StopAsync()
    {
        _bindingRevision++;
        RetireSession();
        RefreshView();
        await _retirements;
    }

    internal Task CloseAsync()
    {
        if (_closed) return _retirements;
        _closed = true;
        _current = false;
        RetireSession();
        IsEnabled = false;
        return _retirements;
    }

    private void QueueRefresh()
    {
        if (Interlocked.Exchange(ref _refreshPosted, 1) != 0) return;
        Dispatcher.UIThread.Post(() =>
        {
            Interlocked.Exchange(ref _refreshPosted, 0);
            if (!_closed) RefreshView();
        }, DispatcherPriority.Background);
    }

    private void RefreshView()
    {
        var state = _session?.Snapshot;
        AgentBindingText.Text = _binding is null ? "Waiting for a workspace selection." :
            "Workspace: " + _binding.WorkspaceId + " · Local session: " + _binding.SessionId + "\nDirectory: " + _binding.WorkingDirectory;
        AgentStatusText.Text = _operationNotice ?? state?.Notice ?? "Choose Connect Codex to start the native agent connection.";
        AgentIdentityText.Text = state is null ? "Engine: Codex app-server · No native thread" :
            $"Engine: Codex app-server · {state.Phase}\nModel: {state.Model ?? "native default"} · Provider: {state.ModelProvider ?? "native configuration"}\n" +
            $"Thread: {state.ThreadId ?? "none"} · Turn: {state.TurnId ?? "none"}" +
            (state.ApprovalReviewer is null ? "" : $"\nApprovals: {state.ApprovalPolicy} · Reviewer: {state.ApprovalReviewer} · Sandbox: {state.Sandbox}");
        var usable = !_closed && _current;
        var active = state?.HasActiveTurn == true;
        AgentConnectButton.IsEnabled = usable && !_connectPending && (state is null || state.Phase is "disconnected" or "closed" or "faulted");
        AgentDisconnectButton.IsEnabled = usable && state is not null && state.Phase is not ("closed" or "disconnected");
        AgentRefreshModelsButton.IsEnabled = usable && state?.Connected == true && state.ThreadId is not null;
        AgentAvailabilityPolling.IsChecked = _availabilityPollingPreference;
        AgentAvailabilityPolling.IsEnabled = usable;
        var availabilityNow = DateTimeOffset.UtcNow;
        var availabilityFresh = state is { ModelInventoryCurrent: true, ModelInventoryObservedAt: { } observed } &&
            observed <= availabilityNow && availabilityNow - observed <= TimeSpan.FromMinutes(3);
        AgentAvailabilityStatus.Text = (_availabilityPollingPreference
                ? state?.Connected != true ? "Availability watch enabled; waiting for a native connection."
                    : state.ModelAvailabilityPollInFlight ? "Checking native model availability…" : "Availability watch enabled."
                : "Availability watch paused. Manual Refresh is available while connected.") +
            "\nLast observation: " + (state?.ModelInventoryObservedAt?.ToLocalTime().ToString("g") ?? "none") +
            (state?.ModelAvailabilityNextCheckAt is { } next ? " · Next: " + next.ToLocalTime().ToString("g") : "") +
            (state?.ModelInventoryObservedAt is not null && !availabilityFresh ? " · Observation incomplete or stale." : "") +
            (!_availabilityPollingPreference && state?.ModelInventoryObservedAt is not null
                ? "\nPaused observations are historical metadata; use Refresh to check again." : "");
        AgentModelInput.IsEnabled = AgentConnectButton.IsEnabled;
        AgentSendButton.IsEnabled = usable && state?.Connected == true && !active && state.Phase is "ready" or "completed" or "interrupted" or "failed";
        AgentSteerButton.IsEnabled = usable && active && state?.TurnId is not null && state.Phase != "starting";
        AgentInterruptButton.IsEnabled = AgentSteerButton.IsEnabled;
        SetOutput(AgentMessagesText, state is null ? "" :
            (state.TrimmedMessageCharacters > 0 ? "[Older message text was trimmed; native Codex history remains authoritative.]\n\n" : "") +
            string.Join("\n\n", state.Messages.Select(x => (x.Role == "user" ? "You" : "Codex") +
                (x.Truncated ? " [tail retained]" : "") + ":\n" + x.Text)));
        SetOutput(AgentActivityText, state is null ? "" : string.Join("\n", state.Activity.Select(x => $"{x.Sequence}  {x.Method}  {x.Detail}")));
        if (state is not null && ObserveDrift is { } observer)
        {
            var drift = observer(state);
            AgentDriftText.Text = drift.Summary;
            _reviewPacket = drift.ReviewPacket;
        }
        else
        {
            AgentDriftText.Text = state?.ProtocolFaults.Count > 0
                ? "Harness drift: protocol fault observed. Model behavior remains unqualified."
                : "Harness drift: " + (state?.Connected == true ? "native connection observed" : "awaiting connection") + "; model behavior unqualified.";
        }
        RefreshRequests(state, usable);
    }

    private static void SetOutput(TextBox box, string text)
    {
        if (box.Text == text) return;
        var start = box.SelectionStart; var end = box.SelectionEnd;
        var follow = start == end && box.CaretIndex >= (box.Text?.Length ?? 0);
        box.Text = text;
        if (follow) box.CaretIndex = text.Length;
        else
        {
            box.SelectionStart = Math.Min(start, text.Length);
            box.SelectionEnd = Math.Min(end, text.Length);
        }
    }

    private void RefreshRequests(WorkspaceAgentSnapshot? state, bool usable)
    {
        var requests = state?.PendingRequests ?? Array.Empty<WorkspaceAgentRequest>();
        var signature = (state?.BindingEpoch.ToString() ?? "") + ":" + usable + ":" + string.Join(",", requests.Select(x => x.Token + ":" + x.Responding));
        if (signature == _requestSignature) return; // Preserve answers while tokens/activity stream.
        _requestSignature = signature;
        var currentTokens = requests.Select(x => x.Token).ToHashSet();
        foreach (var obsolete in _requestViews.Keys.Where(x => !currentTokens.Contains(x)).ToArray())
        {
            AgentRequestsPanel.Children.Remove(_requestViews[obsolete]);
            _requestViews.Remove(obsolete);
        }
        AgentRequestBorder.IsVisible = requests.Count > 0;
        foreach (var request in requests)
        {
            if (_requestViews.TryGetValue(request.Token, out var existing))
            {
                existing.IsEnabled = usable && !request.Responding;
                continue;
            }
            var panel = new StackPanel { Spacing = 5, IsEnabled = usable && !request.Responding };
            panel.Children.Add(new TextBlock { Text = request.Summary, TextWrapping = Avalonia.Media.TextWrapping.Wrap });
            panel.Children.Add(new TextBox { Text = request.Detail, IsReadOnly = true, AcceptsReturn = true,
                TextWrapping = Avalonia.Media.TextWrapping.Wrap, MaxHeight = 130 });
            var answerReaders = new Dictionary<string, Func<string>>();
            foreach (var question in request.Questions)
            {
                panel.Children.Add(new TextBlock { Text = question.Header + ": " + question.Question,
                    TextWrapping = Avalonia.Media.TextWrapping.Wrap });
                if (question.Options.Count > 0)
                {
                    var options = new ComboBox { ItemsSource = question.Options.Select(x => x.Label).ToArray(),
                        HorizontalAlignment = HorizontalAlignment.Stretch, PlaceholderText = "Choose an answer" };
                    AutomationProperties.SetName(options, question.Question);
                    panel.Children.Add(options);
                    foreach (var option in question.Options)
                        panel.Children.Add(new TextBlock { Text = option.Label + ": " + option.Description,
                            TextWrapping = Avalonia.Media.TextWrapping.Wrap });
                    if (question.AllowOther)
                    {
                        var other = new TextBox { MaxLength = 4096, PlaceholderText = "Or enter another answer" };
                        AutomationProperties.SetName(other, "Other answer for " + question.Header);
                        panel.Children.Add(other);
                        answerReaders[question.Id] = () => !string.IsNullOrWhiteSpace(other.Text) ? other.Text : options.SelectedItem as string ?? "";
                    }
                    else answerReaders[question.Id] = () => options.SelectedItem as string ?? "";
                }
                else
                {
                    var answer = new TextBox { MaxLength = 4096, AcceptsReturn = true, MaxHeight = 100 };
                    AutomationProperties.SetName(answer, question.Question);
                    panel.Children.Add(answer);
                    answerReaders[question.Id] = () => answer.Text ?? "";
                }
            }
            var actions = new WrapPanel();
            var session = _session!;
            var epoch = state!.BindingEpoch;
            Button Action(string text, string decision, bool enabled = true)
            {
                var button = new Button { Content = text, Margin = new Thickness(0, 0, 6, 4), IsEnabled = enabled };
                AutomationProperties.SetName(button, text + ": " + request.Summary);
                button.Click += async (_, _) => await RunOperationAsync(session, () => session.RespondAsync(epoch, request.Token,
                    decision, answerReaders.ToDictionary(x => x.Key, x => x.Value())));
                return button;
            }
            if (request.Kind == "userInput") actions.Children.Add(Action("Send answers", "answer"));
            else
            {
                actions.Children.Add(Action("Approve once", "accept", request.CanAccept));
                actions.Children.Add(Action("Decline", "decline"));
            }
            actions.Children.Add(Action("Cancel request", "cancel"));
            panel.Children.Add(actions);
            AgentRequestsPanel.Children.Add(panel);
            _requestViews[request.Token] = panel;
        }
    }

    private async void Connect_Click(object? sender, RoutedEventArgs e)
    {
        if (!_current || _closed || _connectPending) return;
        _connectPending = true;
        var selected = _binding;
        var selectionRevision = _bindingRevision;
        RefreshView();
        try
        {
            // Rebinding invalidates the old owner synchronously; wait for its
            // owned process teardown before admitting a replacement connection.
            await _retirements;
            if (!_current || _closed || _binding != selected || _bindingRevision != selectionRevision) return;
            if (_session is null || _session.Snapshot.Phase is "faulted" or "closed")
            {
                RetireSession();
                await _retirements;
                if (!_current || _closed || _binding != selected || _bindingRevision != selectionRevision) return;
                NewSession();
            }
            if (_session is not { } session) return;
            var model = AgentModelInput.Text;
            await RunOperationAsync(session, () => session.ConnectAsync(session.BindingEpoch, model));
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        { _operationNotice = "The prior agent connection could not be closed. Review its process state before reconnecting."; }
        finally { _connectPending = false; if (!_closed) RefreshView(); }
    }
    private async void Disconnect_Click(object? sender, RoutedEventArgs e) => await StopAsync();
    private async void RefreshModels_Click(object? sender, RoutedEventArgs e)
    {
        if (_session is { } session) await RunOperationAsync(session, () => session.RefreshModelInventoryAsync(session.BindingEpoch));
    }
    private async void AvailabilityPolling_Click(object? sender, RoutedEventArgs e)
    {
        if (!_current || _closed) return;
        _availabilityPollingPreference = AgentAvailabilityPolling.IsChecked == true;
        if (_session is { } session)
        {
            var accepted = await RunOperationAsync(session,
                () => session.SetModelAvailabilityPollingAsync(session.BindingEpoch, _availabilityPollingPreference));
            if (!accepted && ReferenceEquals(_session, session))
                _availabilityPollingPreference = session.Snapshot.ModelAvailabilityPollingEnabled;
        }
        RefreshView();
    }
    private async void Send_Click(object? sender, RoutedEventArgs e) => await SendPromptAsync(false);
    private async void Steer_Click(object? sender, RoutedEventArgs e) => await SendPromptAsync(true);
    private async void Interrupt_Click(object? sender, RoutedEventArgs e)
    {
        if (_session is { } session) await RunOperationAsync(session, () => session.InterruptAsync(session.BindingEpoch));
    }
    private async void Prompt_KeyDown(object? sender, KeyEventArgs e)
    {
        var modifier = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
        if (e.Key == Key.Enter && e.KeyModifiers == modifier && AgentSendButton.IsEnabled)
        { e.Handled = true; await SendPromptAsync(false); }
    }
    private async Task SendPromptAsync(bool steer)
    {
        if (!_current || _closed || _session is not { } session) return;
        var text = AgentPromptInput.Text ?? "";
        var revision = _promptRevision;
        var accepted = await RunOperationAsync(session, () => session.SendAsync(session.BindingEpoch, text, steer));
        // Never erase human edits made while the request was in flight, or a
        // different workspace's restored draft.
        if (accepted && ReferenceEquals(_session, session) && revision == _promptRevision && AgentPromptInput.Text == text)
        {
            AgentPromptInput.Text = "";
            if (_binding is not null) _drafts.Remove(_binding);
        }
    }
    private async Task<bool> RunOperationAsync(WorkspaceAgentSession session, Func<Task> action)
    {
        if (!_current || _closed || !ReferenceEquals(session, _session)) return false;
        _operationNotice = null;
        try { await action(); return true; }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            if (ReferenceEquals(session, _session)) _operationNotice = session.Snapshot.Phase == "faulted"
                ? session.Snapshot.Notice : "Agent action refused or did not complete. Your input is retained; check the current thread and request state.";
            return false;
        }
        finally { if (!_closed) RefreshView(); }
    }
    private void PrepareDrift_Click(object? sender, RoutedEventArgs e)
    {
        _preparedDriftEpoch = _session?.BindingEpoch;
        AgentDriftReview.Text = _reviewPacket ?? JsonSerializer.Serialize(new
        {
            schema = "suprachat-agent-drift-review/v1",
            disposition = "UNKNOWN",
            notice = "No qualified drift assessment is available. Live model behavior has not been tested.",
            instruction = "Review before using as a work request; this packet grants no execution authority."
        }, new JsonSerializerOptions { WriteIndented = true });
    }

    private void StageDrift_Click(object? sender, RoutedEventArgs e)
    {
        if (!_current || _session is null || _preparedDriftEpoch != _session.BindingEpoch ||
            _reviewPacket is null || AgentDriftReview.Text != _reviewPacket)
        {
            _operationNotice = "Prepare and review the current drift packet before staging it.";
            RefreshView();
            return;
        }
        if (!string.IsNullOrWhiteSpace(AgentPromptInput.Text))
        {
            _operationNotice = "Your prompt draft already contains text. Edit or clear it before staging a drift review.";
            RefreshView();
            return;
        }
        var draft = "Review this SupraChat drift observation against the existing project requirements. " +
            "Propose a bounded adaptation with tests and evidence. This observation grants no additional authority.\n\n" + _reviewPacket;
        if (draft.Length > WorkspaceAgentSession.MaximumPromptCharacters)
        {
            _operationNotice = "This observation is too large for the prompt draft; review it separately.";
            RefreshView();
            return;
        }
        AgentPromptInput.Text = draft;
        _operationNotice = "Drift review staged in the prompt. Edit it and choose Send turn when ready.";
        RefreshView();
        AgentPromptInput.Focus();
    }
}
