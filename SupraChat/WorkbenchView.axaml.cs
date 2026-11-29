using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using SupraChat.Core;

namespace SupraChat;

public partial class WorkbenchView : UserControl
{
    private readonly IWorkbenchSessionAuthority _authority;
    private readonly WorkbenchSessionClose _sessionClose;
    private readonly WorkbenchSessionRestore _sessionRestore;
    private readonly LedgerLocalDrafts _drafts;
    private readonly SessionTerminalHost _terminalHost = new();
    private InteractiveTerminalView? _interactiveTerminal;
    private AgentWorkbenchView? _agentWorkbench;
    private DriftWatchView? _driftWatchView;
    private LocalDriftWatchService? _driftWatchService;
    private bool _agentMode;
    private bool _driftWatchMode;
    private bool _terminalWasInteractive;
    private PairedWorkspaceSettings? _terminalSettings;
    internal Func<string?, string?, string?>? SaveTerminalProfileSelection { get; set; }
    private string? _w2ReviewId;
    private bool _refreshing;
    private string? _selectedId;
    private int _refreshGeneration;
    private int _previewGeneration;
    private int _selectionGeneration;
    private int _draftGeneration;
    private int _metadataGeneration;
    private int _archiveSelectionGeneration;
    private string? _requestedSelectedId;
    private string _editorTargetId = "__workspace__";
    private bool _selectionPending;
    private bool _restoringEditor;
    private bool _creating;
    private bool _commandRunning;
    private Task _commandCompletion = Task.CompletedTask;
    private bool _closed;
    private int _metadataMutations;
    private (string? Target, int SelectionGeneration, int DraftGeneration)? _terminalSelectionContext;
    private AccessibilityPreferences _accessibilityPreferences = AccessibilityPreferences.Default;
    private double _minimumTerminalHeight;
    private double _minimumTerminalWidth;
    private readonly Dictionary<string, LedgerDiscardedDrafts> _discardedDrafts = new(StringComparer.Ordinal);
    private IReadOnlyList<CodeSnippet> _extractedSnippets = Array.Empty<CodeSnippet>();

    public WorkbenchView() : this(CreateDefaultAuthority())
    {
    }

    public WorkbenchView(bool enableNativeTerminal) : this(CreateDefaultAuthority(), enableNativeTerminal)
    {
    }

    private static IWorkbenchSessionAuthority CreateDefaultAuthority()
    {
        var portText = Environment.GetEnvironmentVariable("SUPRACHAT_W6_GUI_PORT");
        if (portText is null)
            return new ExperimentalLocalWorkbenchSessionAuthority();
        if (Environment.GetEnvironmentVariable("SUPRACHAT_W6_DISPOSABLE_ONLY") != "yes" ||
            !int.TryParse(portText, out var port) || port is < 1024 or > 65535)
            throw new InvalidOperationException("W6_SYNTHETIC_GUI_PORT_ADMISSION_REFUSED");
        return new W6SyntheticWorkbenchSessionAuthority(port);
    }

    public WorkbenchView(IWorkbenchSessionAuthority authority, bool enableNativeTerminal = true)
    {
        _authority = authority ?? throw new ArgumentNullException(nameof(authority));
        _sessionClose = new WorkbenchSessionClose(_authority);
        _sessionRestore = new WorkbenchSessionRestore(_authority);
        _drafts = new LedgerLocalDrafts(_authority);
        InitializeComponent();
        var runShortcut = OperatingSystem.IsMacOS() ? "Command+Enter" : "Ctrl+Enter";
        ToolTip.SetTip(TerminalRunButton, "Run command (" + runShortcut + ")");
        Avalonia.Automation.AutomationProperties.SetAcceleratorKey(TerminalRunButton, runShortcut);
        Avalonia.Automation.AutomationProperties.SetHelpText(TerminalCommandInput,
            runShortcut + " runs the command. Enter inserts a line break. Review multiline text before running.");
        W0NewTitle.TextChanging += (_, _) => _metadataGeneration++;
        TerminalCommandInput.TextChanging += (_, _) =>
        {
            if (!_closed && !_restoringEditor) W2ClearReview();
            SaveCurrentEditor();
        };

        _terminalHost.OutputReceived += OnTerminalOutputReceived;
        _terminalHost.StateChanged += OnTerminalStateChanged;
        if (enableNativeTerminal && InteractiveTerminalFactory.Observe().Available)
        {
            TerminalModeButton.IsVisible = true;
            SetInteractiveMode(true);
        }

        _ = RefreshAsync();
    }

    internal void MoveTerminalTo(ContentControl? destination)
    {
        if (_closed) return;
        SessionTerminalDock.Content = null;
        (destination ?? SessionTerminalDock).Content = SessionTerminalPane;
        SplitPaneGrid.ColumnDefinitions = destination is null
            ? new ColumnDefinitions("*,*") : new ColumnDefinitions("*,0");
        SessionTerminalDock.IsVisible = destination is null;
    }

    internal double MinimumTerminalWidth
    {
        get
        {
            var required = _agentMode || _driftWatchMode ? 380 * _accessibilityPreferences.InterfaceScale : InteractiveTerminalHost.IsVisible && _interactiveTerminal is not null
                ? _interactiveTerminal.MinimumUsableWidth + 34
                : Math.Max(320, TerminalRunButton.DesiredSize.Width + 180 * _accessibilityPreferences.InterfaceScale + 40);
            return _minimumTerminalWidth = Math.Max(_minimumTerminalWidth, required);
        }
    }

    internal double MinimumTerminalHeight
    {
        get
        {
            var scale = _accessibilityPreferences.InterfaceScale;
            var header = Math.Max(TerminalHeader.Bounds.Height, 76 * scale) + 8;
            var body = _driftWatchMode ? 280 * scale : _agentMode ? 440 * scale : InteractiveTerminalHost.IsVisible && _interactiveTerminal is not null
                ? _interactiveTerminal.MinimumUsableHeight
                : Math.Max(TerminalCommandRow.Bounds.Height, 36 * scale) +
                    Math.Max(TerminalTransferExpander.Bounds.Height, 36 * scale) +
                    6 * 12 * scale * 1.5 + 34;
            // Retain the conservative size across side/single-pane reflow; a wider
            // compact pane must not trigger a split/compact oscillation.
            return _minimumTerminalHeight = Math.Max(_minimumTerminalHeight, header + body + 26);
        }
    }

    internal void FocusDraftInput()
    {
        if (W2DraftInput.IsEffectivelyEnabled) W2DraftInput.Focus();
        else W0NewTitle.Focus();
    }
    internal void FocusSessionList()
    {
        if (W0Sessions.ItemCount > 0) W0Sessions.Focus();
        else W0NewTitle.Focus();
    }
    internal event Action<TerminalFocusRequest>? FocusRegionRequested;
    internal void ApplyAccessibilityPreferences(AccessibilityPreferences preferences)
    {
        if (_closed) return;
        if (_accessibilityPreferences.InterfaceScale != preferences.InterfaceScale)
            _minimumTerminalHeight = _minimumTerminalWidth = 0;
        _accessibilityPreferences = preferences;
        _interactiveTerminal?.ApplyAccessibilityPreferences(preferences);
    }
    internal void FocusCommandInput()
    {
        if (_driftWatchMode)
            _driftWatchView?.FocusPrimaryAction();
        else if (_agentMode)
            _agentWorkbench?.FocusInput();
        else if (InteractiveTerminalHost.IsVisible)
            _interactiveTerminal?.FocusInput();
        else
            TerminalCommandInput.Focus();
    }

    internal bool HasTransientWork => !_closed && (_drafts.HasContent || _creating || _metadataMutations > 0 ||
        _commandRunning || _sessionClose.HasPendingWork || _sessionRestore.HasPendingWork ||
        _discardedDrafts.Values.Any(value => value.Buffers.TerminalInput.Length > 0 || value.Buffers.ChatInput.Length > 0 ||
            value.Editor.Input.Length > 0 || value.Editor.CommandInput.Length > 0) ||
        (_interactiveTerminal?.HasTransientWork ?? false) || (_agentWorkbench?.HasTransientWork ?? false));

    internal Task CloseCompletion => Task.WhenAll(ObserveCommandStoppedAsync(),
        _interactiveTerminal?.CloseCompletion ?? Task.CompletedTask,
        _agentWorkbench?.CloseCompletion ?? Task.CompletedTask);

    internal Task StopForApplicationCloseAsync()
    {
        _terminalHost.Stop();
        var terminal = _interactiveTerminal?.StopAsync() ?? Task.CompletedTask;
        return Task.WhenAll(ObserveCommandStoppedAsync(), terminal, _agentWorkbench?.StopAsync() ?? Task.CompletedTask);
    }

    private async Task ObserveCommandStoppedAsync()
    {
        try { await _commandCompletion; }
        // A predispatch refusal is not a live process. Preserve real ownership
        // failures, but do not prevent closing after a previously failed command.
        catch (Exception) when (!_terminalHost.IsRunning) { }
    }

    /// <summary>Final workspace teardown; ordinary Stop remains a separate, reusable terminal action.</summary>
    internal void CloseWorkspace()
    {
        if (_closed) return;
        _closed = true;
        _refreshGeneration++;
        _selectionGeneration++;
        _draftGeneration++;
        _previewGeneration++;
        _archiveSelectionGeneration++;
        _terminalSelectionContext = null;
        _terminalHost.OutputReceived -= OnTerminalOutputReceived;
        _terminalHost.StateChanged -= OnTerminalStateChanged;
        if (_interactiveTerminal is not null)
        {
            _interactiveTerminal.SelectionForChat -= StageRequestedTerminalSelection;
            _interactiveTerminal.CloseShell();
        }
        _terminalHost.Dispose();
        _ = _agentWorkbench?.CloseAsync();
        _driftWatchView?.Attach(null);
        _driftWatchService = null;
        _drafts.Dispose();
        _discardedDrafts.Clear();
        _w2ReviewId = null;
        _extractedSnippets = Array.Empty<CodeSnippet>();
        _restoringEditor = true;
        try
        {
            W2DraftInput.Text = TerminalCommandInput.Text = W2ReviewOutput.Text = string.Empty;
            W2TerminalDraft.Text = W2ChatDraft.Text = W0Output.Text = TerminalConsoleOutput.Text = string.Empty;
            SnippetsList.ItemsSource = null;
            SnippetsContainer.IsVisible = false;
        }
        finally { _restoringEditor = false; }
    }

    internal void CloseTerminal() => CloseWorkspace();
    internal event Action? DraftReviewRequested;

    private void TerminalMode_Click(object? sender, RoutedEventArgs e) =>
        SetInteractiveMode(_agentMode || _driftWatchMode ? _terminalWasInteractive : !InteractiveTerminalHost.IsVisible);

    /// <summary>Attach the one application-owned runner; views never create or dispose it.</summary>
    internal void AttachDriftWatch(LocalDriftWatchService? service)
    {
        if (_closed) return;
        _driftWatchService = service;
        _driftWatchView?.Attach(service);
    }

    private void DriftWatchMode_Click(object? sender, RoutedEventArgs e)
    {
        if (_closed) return;
        if (_driftWatchMode) { SetInteractiveMode(_terminalWasInteractive); return; }
        if (!_agentMode) _terminalWasInteractive = InteractiveTerminalHost.IsVisible;
        _agentMode = false;
        _driftWatchMode = true;
        _minimumTerminalHeight = _minimumTerminalWidth = 0;
        if (_driftWatchView is null)
        {
            _driftWatchView = new DriftWatchView();
            _driftWatchView.Attach(_driftWatchService);
            DriftWatchHost.Content = _driftWatchView;
        }
        TerminalHeadingText.Text = "Local Drift Watch";
        AgentModeButton.Content = "Agent";
        DriftWatchModeButton.Content = "Terminal";
        TerminalStatusPill.IsVisible = TerminalWorkingDirectory.IsVisible = TerminalStopButton.IsVisible =
            TerminalClearButton.IsVisible = TerminalConsoleOutput.IsVisible = TerminalCommandRow.IsVisible =
            TerminalTransferControls.IsVisible = InteractiveTerminalHost.IsVisible = AgentWorkbenchHost.IsVisible = false;
        DriftWatchHost.IsVisible = true;
        _driftWatchView.FocusPrimaryAction();
    }

    private void AgentMode_Click(object? sender, RoutedEventArgs e)
    {
        if (_closed) return;
        if (_agentMode) { SetInteractiveMode(_terminalWasInteractive); return; }
        if (!_driftWatchMode) _terminalWasInteractive = InteractiveTerminalHost.IsVisible;
        _driftWatchMode = false;
        DriftWatchHost.IsVisible = false;
        DriftWatchModeButton.Content = "Drift Watch";
        _agentMode = true;
        _minimumTerminalHeight = _minimumTerminalWidth = 0;
        if (_agentWorkbench is null)
        {
            _agentWorkbench = new AgentWorkbenchView();
            AgentWorkbenchHost.Content = _agentWorkbench;
        }
        BindAgentSelection();
        TerminalHeadingText.Text = "Workspace agent";
        AgentModeButton.Content = "Terminal";
        TerminalStatusPill.IsVisible = TerminalWorkingDirectory.IsVisible = TerminalStopButton.IsVisible =
            TerminalClearButton.IsVisible = TerminalConsoleOutput.IsVisible = TerminalCommandRow.IsVisible =
            TerminalTransferControls.IsVisible = InteractiveTerminalHost.IsVisible = false;
        AgentWorkbenchHost.IsVisible = true;
        _agentWorkbench.FocusInput();
    }

    private void BindAgentSelection()
    {
        if (_closed || _selectionPending || _agentWorkbench is null) return;
        _agentWorkbench.Bind(new WorkspaceAgentBinding(_terminalSettings?.Id.ToString("N") ?? "local-workspace",
            _selectedId ?? "workspace-draft", Path.GetFullPath(_terminalHost.StartupDirectory ?? _terminalHost.WorkingDirectory)));
    }

    private void SetInteractiveMode(bool interactive)
    {
        _agentMode = false;
        _driftWatchMode = false;
        DriftWatchHost.IsVisible = false;
        DriftWatchModeButton.Content = "Drift Watch";
        AgentWorkbenchHost.IsVisible = false;
        AgentModeButton.Content = "Agent";
        TerminalHeadingText.Text = "Workspace terminal";
        _minimumTerminalHeight = _minimumTerminalWidth = 0;
        if (interactive && _interactiveTerminal is null)
        {
            _interactiveTerminal = new InteractiveTerminalView
            {
                GetSettings = () =>
                {
                    return (_terminalHost.StartupDirectory, _terminalHost.EnvironmentOverrides);
                },
                SaveProfileSelection = (path, profile) => SaveTerminalProfileSelection?.Invoke(path, profile)
            };
            if (_terminalSettings is { } saved)
                _interactiveTerminal.ApplyProfileSettings(saved.TerminalSettingsPath, saved.TerminalProfileId);
            _interactiveTerminal.SelectionRequestStarted += () =>
            {
                if (!_closed) _terminalSelectionContext = (_selectedId, _selectionGeneration, _draftGeneration);
            };
            _interactiveTerminal.SelectionForChat += StageRequestedTerminalSelection;
            _interactiveTerminal.FocusRegionRequested += request =>
            {
                if (!_closed) FocusRegionRequested?.Invoke(request);
            };
            _interactiveTerminal.ApplyAccessibilityPreferences(_accessibilityPreferences);
            InteractiveTerminalHost.Content = _interactiveTerminal;
        }
        TerminalModeButton.Content = interactive ? "One-off commands" : "Interactive shell";
        TerminalStatusPill.IsVisible = !interactive;
        TerminalWorkingDirectory.IsVisible = !interactive;
        TerminalStopButton.IsVisible = !interactive;
        TerminalClearButton.IsVisible = !interactive;
        TerminalConsoleOutput.IsVisible = !interactive;
        TerminalCommandRow.IsVisible = !interactive;
        TerminalTransferControls.IsVisible = !interactive;
        InteractiveTerminalHost.IsVisible = interactive;
    }

    internal void ApplyTerminalSettings(PairedWorkspaceSettings settings)
    {
        _terminalSettings = settings;
        DraftWorkspaceName.Text = $"Drafts for workspace: {settings.Name}";
        _terminalHost.StartupDirectory = settings.StartupDirectory;
        _terminalHost.EnvironmentOverrides = settings.EnvironmentOverrides;
        _interactiveTerminal?.ApplyProfileSettings(settings.TerminalSettingsPath, settings.TerminalProfileId);
        UpdateTerminalDirectory();
        BindAgentSelection();
    }

    private void UpdateTerminalDirectory() =>
        TerminalWorkingDirectory.Text = "Command start directory: " + (_terminalHost.StartupDirectory ?? _terminalHost.WorkingDirectory);

    private void TerminalStageSelection_Click(object? sender, RoutedEventArgs e)
    {
        var selected = TerminalConsoleOutput.SelectedText;
        if (string.IsNullOrWhiteSpace(selected))
        {
            TerminalStatusText.Text = "Select terminal output first.";
            return;
        }
        StageTerminalSelectionAsync(selected);
    }

    private void StageRequestedTerminalSelection(string text)
    {
        if (_closed) return;
        var context = _terminalSelectionContext;
        _terminalSelectionContext = null;
        if (context is null || _selectionPending || context.Value.Target != _selectedId ||
            context.Value.SelectionGeneration != _selectionGeneration || context.Value.DraftGeneration != _draftGeneration)
        {
            TerminalStatusText.Text = "The session or draft changed while reading the selection. Select the output again.";
            return;
        }
        StageTerminalSelectionAsync(text);
    }

    private async void StageTerminalSelectionAsync(string text)
    {
        if (!TryFillReviewInput(text)) return;
        DraftReviewRequested?.Invoke();
        await W2PrepareAsync("terminal-to-chat");
    }

    private async void TerminalPasteClipboard_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (TopLevel.GetTopLevel(SessionTerminalPane)?.Clipboard is not { } clipboard)
                return;
            var selectionGeneration = _selectionGeneration;
            var selected = _selectedId;
            var text = await clipboard.TryGetTextAsync();
            if (_closed || _selectionPending || _selectionGeneration != selectionGeneration || _selectedId != selected) return;
            if (string.IsNullOrWhiteSpace(text) || Encoding.UTF8.GetByteCount(text) > 16 * 1024)
            {
                TerminalStatusText.Text = "Copy text up to 16 KiB first.";
                return;
            }
            if (!string.IsNullOrWhiteSpace(TerminalCommandInput.Text))
            {
                TerminalStatusText.Text = "Clear the current command draft before pasting.";
                return;
            }
            if (!SessionTerminalPane.IsEffectivelyVisible)
                return;
            TerminalCommandInput.Text = text;
            TerminalStatusText.Text = "Pasted into command draft. Review before running.";
            FocusCommandInput();
        }
        catch (InvalidOperationException)
        {
            TerminalStatusText.Text = "Clipboard unavailable.";
        }
    }

    private async void TerminalCopyChatDraft_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            var chatDraft = _drafts.ReadSelected().ChatInput;
            if (string.IsNullOrWhiteSpace(chatDraft))
            {
                TerminalStatusText.Text = "Review and stage a chat draft first.";
                return;
            }
            if (TopLevel.GetTopLevel(SessionTerminalPane)?.Clipboard is not { } clipboard)
            {
                TerminalStatusText.Text = "Clipboard unavailable.";
                return;
            }
            await clipboard.SetTextAsync(chatDraft);
            if (_closed) return;
            TerminalStatusText.Text = "Copied draft. Paste into ChatGPT to review and send.";
        }
        catch (InvalidOperationException)
        {
            TerminalStatusText.Text = "No current session draft to copy.";
        }
    }

    private void OnTerminalOutputReceived(string line)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_closed) return;
            if (line == "\x1Bc")
            {
                TerminalConsoleOutput.Text = string.Empty;
                return;
            }
            var selectionStart = TerminalConsoleOutput.SelectionStart;
            var selectionEnd = TerminalConsoleOutput.SelectionEnd;
            var preserveSelection = selectionStart != selectionEnd;
            TerminalConsoleOutput.Text += line + Environment.NewLine;
            if (preserveSelection)
            {
                TerminalConsoleOutput.SelectionStart = selectionStart;
                TerminalConsoleOutput.SelectionEnd = selectionEnd;
            }
            else
                TerminalConsoleOutput.CaretIndex = TerminalConsoleOutput.Text?.Length ?? 0;
        });
    }

    private void OnTerminalStateChanged(bool isRunning)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_closed) return;
            TerminalRunButton.IsEnabled = !isRunning;
            TerminalStopButton.IsEnabled = isRunning;
            TerminalStatusText.Text = isRunning ? "Running..." : "Shell Ready";
        });
    }

    // A remote owner may reply asynchronously. Never block the Avalonia UI thread
    // or apply an older response after another selection/refresh has begun.
    private async Task RefreshAsync(string? notice = null)
    {
        if (_closed) return;
        var generation = ++_refreshGeneration;
        var selectionGeneration = _selectionGeneration;
        LedgerWorkbenchReadReceipt receipt;
        try
        {
            receipt = await _authority.ReadAsync(_selectionPending ? _requestedSelectedId : _selectedId);
        }
        catch (Exception)
        {
            if (generation == _refreshGeneration)
            {
                W0Status.Text = "Session owner unavailable. Your drafts are retained. Use Refresh sessions to reconnect.";
            }
            return;
        }

        if (generation != _refreshGeneration) return;
        if (receipt.Snapshot is null)
        {
            W0Status.Text = "Session view refused: " + receipt.Status + ". Your drafts are retained.";
            W0CollisionBorder.IsVisible = false;
            return;
        }
        var nextId = receipt.Snapshot.ActiveSessionId;
        if (_drafts.SelectedId != nextId)
        {
            SetSelectionPending(true);
            try { await _drafts.SelectAsync(nextId); }
            catch (Exception)
            {
                if (generation == _refreshGeneration && selectionGeneration == _selectionGeneration)
                    W0Status.Text = "The selected session could not be loaded. Drafts are retained; refresh the session list to reconnect.";
                return;
            }
            if (generation != _refreshGeneration || selectionGeneration != _selectionGeneration) return;
            if (_drafts.SelectedId != nextId) return;
        }
        _selectedId = nextId;
        _requestedSelectedId = null;
        SetSelectionPending(false);
        ShowEditor(nextId);
        RefreshDraftFields();
        RefreshPendingOperations();
        _refreshing = true;
        try
        {
            var archivedSelection = (W0ArchivedSessions.SelectedItem as WorkbenchSession)?.Id;
            W0ArchivedSessions.ItemsSource = receipt.Snapshot.ArchivedSessions;
            W0ArchivedSessions.SelectedItem = receipt.Snapshot.ArchivedSessions
                ?.FirstOrDefault(session => session.Id == archivedSelection);
            W0Sessions.ItemsSource = receipt.Snapshot.Sessions;
            var active = receipt.Snapshot.Sessions.FirstOrDefault(s => s.Id == _selectedId);
            W0Sessions.SelectedItem = active;

            // Bind terminal working directory to active session workspace if available
            if (active is not null && !string.IsNullOrWhiteSpace(active.WorkspaceKey))
            {
                _terminalHost.WorkingDirectory = active.WorkspaceKey;
                UpdateTerminalDirectory();
                WorkbenchPairStatusText.Text = $"Session: {active.Title}";
            }
            else
            {
                _terminalHost.WorkingDirectory = Directory.GetCurrentDirectory();
                UpdateTerminalDirectory();
                WorkbenchPairStatusText.Text = "Local session records";
            }
        }
        finally { _refreshing = false; }

        BindAgentSelection();

        if (receipt.Snapshot.Collisions.Count > 0)
        {
            var collisionLines = receipt.Snapshot.Collisions.Select(c =>
                $"{c.Type}: {c.LeftSessionId} ↔ {c.RightSessionId}" +
                (string.IsNullOrWhiteSpace(c.Detail) ? "" : $" ({c.Detail})"));
            W0CollisionText.Text = "Collision alerts detected:\n" + string.Join("\n", collisionLines);
            W0CollisionBorder.IsVisible = true;
        }
        else
        {
            W0CollisionText.Text = string.Empty;
            W0CollisionBorder.IsVisible = false;
        }

        W0Status.Text = (notice ?? receipt.Status) +
            $"; sessions={receipt.Snapshot.Sessions.Count}/{receipt.Snapshot.MaxSessions}" +
            $"; collision warnings={receipt.Snapshot.Collisions.Count}." +
            " Local records are kept only for this app session.";
    }

    private async void W0Refresh_Click(object? sender, RoutedEventArgs e) => await RefreshAsync();

    private async void W0Sessions_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_refreshing || W0Sessions.SelectedItem is not WorkbenchSession item) return;
        SaveCurrentEditor();
        _selectionGeneration++;
        _requestedSelectedId = item.Id;
        SetSelectionPending(true);
        W2ClearReview();
        W0Output.Text = string.Empty;
        await RefreshAsync("Selected session");
    }

    private void SetSelectionPending(bool pending)
    {
        _selectionPending = pending;
        if (pending) _agentWorkbench?.SuspendBinding();
        DraftReviewPanel.IsEnabled = !pending && _selectedId is not null;
        TerminalCommandInput.IsEnabled = !pending;
        if (pending) W2Status.Text = "Loading the selected session. Your drafts are retained.";
    }

    private void SaveCurrentEditor()
    {
        if (_closed || _restoringEditor) return;
        _drafts.SaveEditor(_editorTargetId, W2DraftInput.Text ?? string.Empty,
            TerminalCommandInput.Text ?? string.Empty);
    }

    private void ShowEditor(string? selectedId)
    {
        var targetId = selectedId ?? "__workspace__";
        if (_editorTargetId == targetId) return;
        SaveCurrentEditor();
        _editorTargetId = targetId;
        var editor = _drafts.ReadEditor(targetId);
        _restoringEditor = true;
        try
        {
            W2ClearReview();
            W2DraftInput.Text = editor.Input;
            TerminalCommandInput.Text = editor.CommandInput;
            _extractedSnippets = Array.Empty<CodeSnippet>();
            SnippetsList.ItemsSource = null;
            SnippetsContainer.IsVisible = false;
            W2Status.Text = selectedId is null ? "Select or create a session to review drafts."
                : "Draft restored for the selected session. Create a fresh review before staging.";
        }
        finally { _restoringEditor = false; }
    }

    private async void W0Create_Click(object? sender, RoutedEventArgs e)
    {
        if (_closed || _creating) return;
        _creating = true;
        var selectionGeneration = _selectionGeneration;
        var title = W0NewTitle.Text;
        var conversation = W0Conversation.Text;
        var workspace = W0Workspace.Text;
        try
        {
            var view = await _authority.ReadAsync();
            if (_closed) return;
            if (view.Status != "OBSERVED" || view.Snapshot is null)
            {
                W0Status.Text = "Create refused: " + view.Status;
                return;
            }
            if (view.Snapshot.Sessions.Count >= SessionWorkbench.MaximumSessions)
            {
                W0Status.Text = "The session limit has been reached. Archive an unused session first.";
                return;
            }
            title = string.IsNullOrWhiteSpace(title) ? "Local session " + (view.Snapshot.Sessions.Count + 1) : title;
            var outcome = await _authority.CreateAsync("workbench-ui-" + Guid.NewGuid().ToString("N"),
                title!, conversation, workspace);
            if (_closed) return;
            if (outcome.Applied && outcome.Session is not null)
            {
                if (selectionGeneration == _selectionGeneration)
                {
                    _selectionGeneration++;
                    _requestedSelectedId = outcome.Session.Id;
                    SetSelectionPending(true);
                    W2ClearReview();
                    W0Output.Text = string.Empty;
                }
                await RefreshAsync("Local session record created");
            }
            else await RefreshAsync("Create refused: " + outcome.Status);
        }
        catch (ArgumentException) { if (!_closed) W0Status.Text = "Check the session title and references. Nothing was created."; }
        catch (Exception) { if (!_closed) W0Status.Text = "Create outcome unknown. Refresh before trying again; a session may already exist."; }
        finally { _creating = false; }
    }

    private async void W0Rename_Click(object? sender, RoutedEventArgs e)
    {
        var selected = _selectedId;
        if (selected is null || _selectionPending)
        {
            W0Status.Text = "Select a session before renaming it.";
            return;
        }
        var selectionGeneration = _selectionGeneration;
        var metadataGeneration = _metadataGeneration;
        var title = W0NewTitle.Text ?? string.Empty;
        bool StillCurrent() => !_closed && !_selectionPending && _selectedId == selected &&
            _selectionGeneration == selectionGeneration;
        _metadataMutations++;
        try
        {
            var existing = await _authority.InspectAsync(selected);
            if (existing is null || existing.IsArchived || !StillCurrent() || metadataGeneration != _metadataGeneration)
            {
                if (StillCurrent()) W0Status.Text = "The title or session changed. Review the new value and rename again.";
                return;
            }
            W2ClearReview();
            var outcome = await _authority.RenameAsync("workbench-ui-" + Guid.NewGuid().ToString("N"),
                existing.Id, existing.Version, title);
            if (!StillCurrent()) return;
            W0Output.Text = string.Empty;
            await RefreshAsync(outcome.Applied ? "Session renamed" : "Rename refused: " + outcome.Status);
        }
        catch (ArgumentException) { if (StillCurrent()) W0Status.Text = "Enter a valid session title. No change was made."; }
        catch (Exception) { if (StillCurrent()) W0Status.Text = "Rename outcome unknown. Refresh to check the title before retrying."; }
        finally { _metadataMutations--; }
    }

    private async void W0Close_Click(object? sender, RoutedEventArgs e)
    {
        var selected = _selectedId;
        if (selected is null || _selectionPending)
        {
            W0Status.Text = "Select a session to archive.";
            return;
        }
        SaveCurrentEditor();
        var selectionGeneration = _selectionGeneration;
        bool StillSelected() => !_closed && !_selectionPending && _selectedId == selected && _selectionGeneration == selectionGeneration;
        var outcome = await _sessionClose.ExecuteAsync(selected, StillSelected);
        RefreshPendingOperations();
        if (!StillSelected()) return;
        if (outcome.Status != "ARCHIVED")
        {
            W0Status.Text = outcome.Status == "OUTCOME_UNKNOWN"
                ? "Archive outcome unknown. Drafts are retained. Select the pending request to check its state or explicitly retry it."
                : "Archive: " + outcome.Status + ". Drafts are retained.";
            return;
        }
        W2ClearReview();
        W0Output.Text = string.Empty;
        _selectionGeneration++;
        _requestedSelectedId = null;
        SetSelectionPending(true);
        await RefreshAsync("Session archived. Restore it to recover its drafts during this app session.");
    }

    private WorkbenchSessionTransition PendingAuthority(WorkbenchPendingSessionOperation request) =>
        request.Action == "Archive" ? _sessionClose : _sessionRestore;

    private void RefreshPendingOperations()
    {
        if (_closed) return;
        var selected = W0PendingOperations.SelectedItem as WorkbenchPendingSessionOperation;
        var pending = _sessionClose.PendingRequests().Concat(_sessionRestore.PendingRequests()).ToArray();
        W0PendingOperations.ItemsSource = pending;
        W0PendingOperations.SelectedItem = pending.FirstOrDefault(request => request.OperationId == selected?.OperationId);
        W0PendingPanel.IsVisible = pending.Length > 0;
    }

    private async void W0ReconcileClose_Click(object? sender, RoutedEventArgs e)
    {
        if (W0PendingOperations.SelectedItem is not WorkbenchPendingSessionOperation request)
        {
            W0Status.Text = "Select one pending archive or restore request to check.";
            return;
        }
        var result = await PendingAuthority(request).ObserveAsync(request.SessionId);
        if (_closed) return;
        if ((W0PendingOperations.SelectedItem as WorkbenchPendingSessionOperation)?.OperationId != request.OperationId) return;
        await RefreshAsync($"Checked {request.Action.ToLowerInvariant()} for {request.Title}: {result.Status}. No request was retried. Drafts are retained.");
    }

    private async void W0RetryPending_Click(object? sender, RoutedEventArgs e)
    {
        if (W0PendingOperations.SelectedItem is not WorkbenchPendingSessionOperation request)
        {
            W0Status.Text = "Select the exact request you want to retry.";
            return;
        }
        bool StillSelected() => (W0PendingOperations.SelectedItem as WorkbenchPendingSessionOperation)?.OperationId == request.OperationId;
        var result = await PendingAuthority(request).ExecuteAsync(request.SessionId, StillSelected, retryOnly: true);
        await RefreshAsync($"{request.Action} retry for {request.Title}: {result.Status}. Drafts are retained.");
    }

    private void W0ForgetPending_Click(object? sender, RoutedEventArgs e)
    {
        if (W0PendingOperations.SelectedItem is not WorkbenchPendingSessionOperation request) return;
        if (PendingAuthority(request).ForgetPending(request.SessionId))
        {
            RefreshPendingOperations();
            W0Status.Text = $"Forgot the pending {request.Action.ToLowerInvariant()} request for {request.Title}. This does not cancel or undo an operation at its owner.";
        }
    }

    private void W0ArchivedSessions_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (!_refreshing) _archiveSelectionGeneration++;
    }

    private async void W0Restore_Click(object? sender, RoutedEventArgs e)
    {
        if (W0ArchivedSessions.SelectedItem is not WorkbenchSession toRestore)
        {
            W0Status.Text = "Select an archived session to restore.";
            return;
        }
        var selectionGeneration = _selectionGeneration;
        var archiveGeneration = _archiveSelectionGeneration;
        bool StillSelected() => !_closed && archiveGeneration == _archiveSelectionGeneration &&
            W0ArchivedSessions.SelectedItem is WorkbenchSession current && current.Id == toRestore.Id;
        var outcome = await _sessionRestore.ExecuteAsync(toRestore.Id, StillSelected);
        RefreshPendingOperations();
        if (!StillSelected()) return;
        if (outcome.Status == "RESTORED")
        {
            if (_selectionGeneration == selectionGeneration)
            {
                _selectionGeneration++;
                _requestedSelectedId = toRestore.Id;
                SetSelectionPending(true);
            }
            await RefreshAsync("Session restored with its retained local drafts");
        }
        else W0Status.Text = outcome.Status == "OUTCOME_UNKNOWN"
            ? "Restore outcome unknown. Select the retained request to check its state or explicitly retry it."
            : "Restore refused: " + outcome.Status;
    }

    private async Task PreviewAsync(string format)
    {
        var selectionGeneration = _selectionGeneration;
        var previewGeneration = ++_previewGeneration;
        var selected = _selectedId;
        bool StillCurrent() => !_closed && previewGeneration == _previewGeneration && selectionGeneration == _selectionGeneration &&
            selected == _selectedId && !_selectionPending;
        try
        {
            var receipt = await _authority.ReadAsync(selected);
            if (!StillCurrent()) return;
            if (receipt.Status != "OBSERVED" || receipt.Snapshot is null)
            {
                W0Output.Text = string.Empty;
                W0Status.Text = "Preview refused: " + receipt.Status;
                return;
            }
            var preview = WorkbenchMetadataExport.Prepare(receipt.Snapshot, format);
            W0Output.Text = preview.Content;
            W0Status.Text = "Unsaved metadata preview. Titles, URLs and workspaces may contain sensitive details.";
        }
        catch (Exception)
        {
            if (!StillCurrent()) return;
            W0Output.Text = string.Empty;
            W0Status.Text = "Session owner unavailable. Preview could not be loaded.";
        }
    }

    private async void W0PreviewJson_Click(object? sender, RoutedEventArgs e) => await PreviewAsync("json");
    private async void W0PreviewMarkdown_Click(object? sender, RoutedEventArgs e) => await PreviewAsync("markdown");

    private async Task ExportFileAsync(string format)
    {
        try
        {
            var receipt = await _authority.ReadAsync(_selectedId);
            if (receipt.Status != "OBSERVED" || receipt.Snapshot is null)
            {
                W0Status.Text = "Export refused: " + receipt.Status;
                return;
            }
            var preview = WorkbenchMetadataExport.Prepare(receipt.Snapshot, format);
            var top = TopLevel.GetTopLevel(this);
            if (top?.StorageProvider is null)
            {
                W0Status.Text = "Storage provider unavailable for file export.";
                return;
            }
            var ext = format == "json" ? "json" : "md";
            var file = await top.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = $"Export SupraChat session metadata ({format.ToUpperInvariant()})",
                SuggestedFileName = $"suprachat-workbench-{DateTime.UtcNow:yyyyMMddTHHmmssZ}.{ext}",
                DefaultExtension = ext
            });
            if (_closed || file is null) return;
            await using var stream = await file.OpenWriteAsync();
            if (stream.CanSeek) stream.SetLength(0);
            await using var writer = new StreamWriter(stream, Encoding.UTF8);
            await writer.WriteAsync(preview.Content);
            await writer.FlushAsync();
            if (_closed) return;
            W0Status.Text = $"Exported metadata ({format}) to {file.Name}. Contains no transcripts, credentials, or terminal output.";
        }
        catch (Exception ex)
        {
            W0Status.Text = $"Export failed: {ex.Message}";
        }
    }

    private async void W0ExportJsonFile_Click(object? sender, RoutedEventArgs e) => await ExportFileAsync("json");
    private async void W0ExportMarkdownFile_Click(object? sender, RoutedEventArgs e) => await ExportFileAsync("markdown");

    private void W2ClearReview()
    {
        _draftGeneration++;
        _w2ReviewId = null;
        _drafts.DiscardPending();
        W2ReviewOutput.Text = string.Empty;
    }

    private void RefreshDraftFields()
    {
        if (_drafts.SelectedId is null)
        {
            W2TerminalDraft.Text = string.Empty;
            W2ChatDraft.Text = string.Empty;
            return;
        }
        try
        {
            var buffers = _drafts.ReadSelected();
            W2TerminalDraft.Text = buffers.TerminalInput;
            W2ChatDraft.Text = buffers.ChatInput;
        }
        catch (InvalidOperationException)
        {
            W2TerminalDraft.Text = string.Empty;
            W2ChatDraft.Text = string.Empty;
        }
    }

    private void W2DraftInput_TextChanging(object? sender, TextChangingEventArgs e)
    {
        if (!_closed && !_restoringEditor)
        {
            W2ClearReview();
            SaveCurrentEditor();
            _extractedSnippets = Array.Empty<CodeSnippet>();
            SnippetsList.ItemsSource = null;
            SnippetsContainer.IsVisible = false;
        }
        var hasSensitive = TerminalTransferBridge.ContainsSensitiveTokens(W2DraftInput.Text ?? string.Empty);
        DraftSafetyText.Text = hasSensitive ? "Possible secret detected" : "No known secret pattern found";
        if (this.FindResource(hasSensitive ? "IconWarning" : "IconInfo") is Geometry geom)
            DraftSafetyIcon.Data = geom;
    }

    private void ExtractSnippets_Click(object? sender, RoutedEventArgs e)
    {
        var text = W2DraftInput.Text ?? string.Empty;
        _extractedSnippets = TerminalTransferBridge.ExtractCodeSnippets(text);
        if (_extractedSnippets.Count == 0)
        {
            SnippetsContainer.IsVisible = false;
            W2Status.Text = "No markdown code snippets found (use ```lang ... ``` blocks).";
            return;
        }

        SnippetsList.ItemsSource = _extractedSnippets.Select((s, i) =>
            $"Snippet #{i + 1} [{s.Language}]: {s.Lines.Count} line(s) - \"{s.Lines.FirstOrDefault() ?? ""}\"").ToList();
        SnippetsContainer.IsVisible = true;
        W2Status.Text = $"Extracted {_extractedSnippets.Count} code snippet block(s). Select to inject or copy.";
    }

    private void SnippetsList_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        // Selection updated
    }

    private void InjectSnippetToTerminal_Click(object? sender, RoutedEventArgs e)
    {
        var idx = SnippetsList.SelectedIndex;
        if (idx < 0 || idx >= _extractedSnippets.Count)
        {
            W2Status.Text = "Select a code snippet first.";
            return;
        }
        var snippet = _extractedSnippets[idx];
        if (!TryFillCommandDraft(snippet.Content)) return;
        W2Status.Text = $"Copied snippet {idx + 1} into the command draft with its line breaks preserved. Review before running.";
    }

    private async void CopySnippet_Click(object? sender, RoutedEventArgs e)
    {
        var idx = SnippetsList.SelectedIndex;
        if (idx < 0 || idx >= _extractedSnippets.Count)
        {
            W2Status.Text = "Select a code snippet first.";
            return;
        }
        var snippet = _extractedSnippets[idx];
        var top = TopLevel.GetTopLevel(this);
        if (top?.Clipboard is not null)
        {
            await top.Clipboard.SetTextAsync(snippet.Content);
            if (_closed) return;
            W2Status.Text = $"Copied Snippet #{idx + 1} to clipboard.";
        }
    }

    private async Task<string?> W2PrepareAsync(string direction, Func<bool>? sourceStillCurrent = null)
    {
        W2ClearReview();
        var selected = _selectedId;
        var generation = _draftGeneration;
        var selectionGeneration = _selectionGeneration;
        bool StillCurrent() => !_closed && !_selectionPending && selected is not null && selected == _selectedId &&
            selected == _drafts.SelectedId && generation == _draftGeneration && selectionGeneration == _selectionGeneration &&
            (sourceStillCurrent?.Invoke() ?? true);
        if (!StillCurrent())
        {
            W2Status.Text = "Select an active session and wait for its drafts to load.";
            return null;
        }
        try
        {
            var rawText = W2DraftInput.Text ?? string.Empty;
            var sanitized = TerminalTransferBridge.StripAnsi(rawText);
            if (TerminalTransferBridge.ContainsSensitiveTokens(sanitized))
                sanitized = TerminalTransferBridge.RedactSensitiveTokens(sanitized);
            var review = await _drafts.PrepareAsync(selected!, direction, sanitized);
            if (!StillCurrent() || review.SessionId != selected) return null;
            _w2ReviewId = review.ReviewId;
            W2ReviewOutput.Text = review.PreviewText;
            W2Status.Text = "Review the text, including any automatic redactions. This review is valid for two minutes and one use in the selected session. Nothing has been sent or run.";
            return review.ReviewId;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            if (StillCurrent()) W2Status.Text = "Review unavailable. Select an active session and enter up to 16 KiB of text, then try again.";
        }
        catch (Exception)
        {
            if (StillCurrent()) W2Status.Text = "Could not contact the session owner. Your text is retained; reconnect and create a fresh review.";
        }
        return null;
    }

    private async void W2ReviewToTerminal_Click(object? sender, RoutedEventArgs e) =>
        await W2PrepareAsync("chat-to-terminal");

    private async void W2ReviewToChat_Click(object? sender, RoutedEventArgs e) =>
        await W2PrepareAsync("terminal-to-chat");

    private async void W2Stage_Click(object? sender, RoutedEventArgs e)
    {
        var selected = _selectedId;
        var selectionGeneration = _selectionGeneration;
        var generation = ++_draftGeneration;
        var id = _w2ReviewId;
        _w2ReviewId = null;
        bool StillCurrent() => !_closed && !_selectionPending && _selectedId == selected && _drafts.SelectedId == selected &&
            _selectionGeneration == selectionGeneration && generation == _draftGeneration;
        if (id is null || selected is null || !StillCurrent())
        {
            W2Status.Text = "Create and inspect a fresh review before staging.";
            return;
        }
        try
        {
            var receipt = await _drafts.StageReviewedAsync(id, W2ReviewOutput.Text ?? string.Empty);
            if (!StillCurrent() || receipt.SessionId != selected) return;
            // Keep the editor text for correction or reuse; staging never erases unreviewed edits.
            W2ClearReview();
            RefreshDraftFields();
            W2Status.Text = receipt.Staged
                ? "Staged in this session's local draft buffer. The editor text is retained. Nothing was sent or run."
                : "Stage refused.";
        }
        catch (InvalidOperationException)
        {
            if (!StillCurrent()) return;
            W2ClearReview();
            W2Status.Text = "Review expired or the text or session changed. Create a new review; your text is retained.";
        }
        catch (Exception)
        {
            if (!StillCurrent()) return;
            W2ClearReview();
            W2Status.Text = "Could not verify the session. Your text is retained; reconnect and create a fresh review.";
        }
    }

    private void W2Discard_Click(object? sender, RoutedEventArgs e)
    {
        var selected = _selectedId;
        if (selected is null || _selectionPending || _drafts.SelectedId != selected)
        {
            W2Status.Text = "Select an active session before discarding its drafts.";
            return;
        }
        SaveCurrentEditor();
        _discardedDrafts[selected] = _drafts.DiscardSelected(selected);
        W2ClearReview();
        W2DraftInput.Text = string.Empty;
        TerminalCommandInput.Text = string.Empty;
        RefreshDraftFields();
        W2Status.Text = "Discarded this session's editor, command and staged drafts. Use Undo discard to recover them before writing new drafts.";
    }

    private void W2UndoDiscard_Click(object? sender, RoutedEventArgs e)
    {
        var selected = _selectedId;
        if (selected is null || _selectionPending || !_discardedDrafts.TryGetValue(selected, out var discarded))
        {
            W2Status.Text = "No discarded drafts are available for this session.";
            return;
        }
        try
        {
            _drafts.UndoDiscard(discarded);
            _discardedDrafts.Remove(selected);
            _restoringEditor = true;
            try
            {
                W2ClearReview();
                W2DraftInput.Text = discarded.Editor.Input;
                TerminalCommandInput.Text = discarded.Editor.CommandInput;
            }
            finally { _restoringEditor = false; }
            RefreshDraftFields();
            W2Status.Text = "Drafts recovered. Create a fresh review before staging.";
        }
        catch (InvalidOperationException)
        {
            W2Status.Text = "Undo would replace newer drafts. Keep or clear the current drafts first.";
        }
    }

    private bool TryFillReviewInput(string text)
    {
        if (_closed || _selectionPending || _selectedId is null)
        {
            TerminalStatusText.Text = "Select an active session in Draft review first.";
            DraftReviewRequested?.Invoke();
            return false;
        }
        if (!string.IsNullOrWhiteSpace(W2DraftInput.Text))
        {
            W2Status.Text = "The review editor already contains text. Edit or clear it before adding terminal output.";
            DraftReviewRequested?.Invoke();
            return false;
        }
        W2DraftInput.Text = text;
        return true;
    }

    internal async Task<bool> ReviewObservedPageTextAsync(string text, Func<bool>? sourceStillCurrent = null)
    {
        if (!(sourceStillCurrent?.Invoke() ?? true)) return false;
        if (!TryFillReviewInput(text)) return false;
        DraftReviewRequested?.Invoke();
        var reviewId = await W2PrepareAsync("chat-to-terminal", sourceStillCurrent);
        return reviewId is not null && _w2ReviewId == reviewId && (sourceStillCurrent?.Invoke() ?? true);
    }

    internal BrowserPromptDraft? ReadPagePromptDraft()
    {
        if (_closed || _selectionPending || _selectedId is not { } selected || _drafts.SelectedId != selected) return null;
        try
        {
            var text = _drafts.ReadSelected().ChatInput;
            var generation = _draftGeneration;
            return string.IsNullOrWhiteSpace(text) ? null : new BrowserPromptDraft(text,
                () => !_closed && !_selectionPending && _selectedId == selected && _drafts.SelectedId == selected &&
                    generation == _draftGeneration && _drafts.ReadSelected().ChatInput == text);
        }
        catch (InvalidOperationException) { return null; }
    }

    private bool TryFillCommandDraft(string text)
    {
        if (_selectionPending)
        {
            TerminalStatusText.Text = "Wait for the selected session to finish loading.";
            return false;
        }
        if (!string.IsNullOrWhiteSpace(TerminalCommandInput.Text))
        {
            TerminalStatusText.Text = "The command draft already contains text. Edit or clear it before adding another draft.";
            W2Status.Text = TerminalStatusText.Text;
            return false;
        }
        TerminalCommandInput.Text = text;
        FocusCommandInput();
        return true;
    }

    // ================= PAIRED TERMINAL ACTIONS =================

    private async void TerminalRun_Click(object? sender, RoutedEventArgs e)
    {
        await ExecuteTerminalCommandAsync();
    }

    private async void TerminalCommandInput_KeyDown(object? sender, KeyEventArgs e)
    {
        var runModifier = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
        if (e.Key == Key.Enter && e.KeyModifiers == runModifier)
        {
            e.Handled = true;
            await ExecuteTerminalCommandAsync();
        }
    }

    private async Task ExecuteTerminalCommandAsync()
    {
        if (_closed || _selectionPending || _commandRunning) return;
        var originalText = TerminalCommandInput.Text ?? string.Empty;
        var cmd = originalText.Trim();
        if (string.IsNullOrWhiteSpace(cmd)) return;
        var targetId = _editorTargetId;
        _commandRunning = true;
        TerminalCommandInput.Text = string.Empty;
        try
        {
            var command = _terminalHost.ExecuteCommandAsync(cmd);
            _commandCompletion = command;
            var exitCode = await command;
            if (_closed) return;
            TerminalStatusText.Text = $"Exit: {exitCode}";
        }
        catch (Exception ex)
        {
            if (_closed) return;
            // Predispatch refusal must not eat a user's unsent command or replace
            // a new draft typed while the asynchronous command was finishing.
            var editor = _drafts.ReadEditor(targetId);
            if (editor.CommandInput.Length == 0)
            {
                _drafts.SaveEditor(targetId, editor.Input, originalText);
                if (_editorTargetId == targetId && string.IsNullOrEmpty(TerminalCommandInput.Text))
                    TerminalCommandInput.Text = originalText;
            }
            TerminalStatusText.Text = "Command did not finish normally. Check its state before running again: " + ex.Message;
        }
        finally { _commandRunning = false; }
    }

    private void TerminalStop_Click(object? sender, RoutedEventArgs e)
    {
        _terminalHost.Stop();
        TerminalStatusText.Text = "Stopped by operator";
    }

    private void TerminalClear_Click(object? sender, RoutedEventArgs e)
    {
        _terminalHost.ClearScrollback();
    }

    private void TerminalPasteDraft_Click(object? sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(W2TerminalDraft.Text))
        {
            if (TryFillCommandDraft(W2TerminalDraft.Text))
                TerminalStatusText.Text = "Pasted staged text into the command draft. Review before running.";
        }
        else
        {
            TerminalStatusText.Text = "No staged terminal draft to paste.";
        }
    }

    private void TerminalSendLastOutput_Click(object? sender, RoutedEventArgs e)
    {
        var last = _terminalHost.LastOutput;
        if (string.IsNullOrWhiteSpace(last))
        {
            W2Status.Text = "No command output to transfer.";
            return;
        }

        var clean = TerminalTransferBridge.ExtractCleanLastCommandOutput(last);
        clean = TerminalTransferBridge.StripAnsi(clean);
        if (TerminalTransferBridge.ContainsSensitiveTokens(clean))
        {
            clean = TerminalTransferBridge.RedactSensitiveTokens(clean);
        }

        var formatted = TerminalTransferBridge.FormatTerminalOutputForChat(_terminalHost.LastCommand ?? "shell", clean);
        if (!TryFillReviewInput(formatted)) return;
        W2Status.Text = "Transferred clean last command output to draft input for chat review.";
    }

    private void TerminalSendErrorTrace_Click(object? sender, RoutedEventArgs e)
    {
        var last = _terminalHost.LastOutput;
        if (string.IsNullOrWhiteSpace(last))
        {
            W2Status.Text = "No command output to extract error trace from.";
            return;
        }

        var errorTrace = TerminalTransferBridge.ExtractErrorTrace(last);
        if (string.IsNullOrWhiteSpace(errorTrace))
        {
            W2Status.Text = "No error trace patterns detected in last output.";
            return;
        }

        errorTrace = TerminalTransferBridge.StripAnsi(errorTrace);
        var sb = new StringBuilder();
        sb.AppendLine($"Error trace from command `{_terminalHost.LastCommand}`:");
        sb.AppendLine("```");
        sb.AppendLine(errorTrace);
        sb.AppendLine("```");
        sb.AppendLine("Please diagnose this error trace and provide a fix.");

        if (!TryFillReviewInput(sb.ToString())) return;
        W2Status.Text = "Extracted error trace and formatted for ChatGPT debugging draft.";
    }
}
