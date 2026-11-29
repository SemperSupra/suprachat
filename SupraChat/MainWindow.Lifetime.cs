using System.Collections.Concurrent;
using System.Text.Json;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;

namespace SupraChat;

public partial class MainWindow
{
    private bool _applicationShutdownRequested;
    private bool _closeAttemptRunning;
    private bool _allowFinalClose;
    private bool _windowClosed;
    private readonly List<Task> _serviceStarts = new();
    private readonly HashSet<string> _serviceStartNames = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Func<Task>> _lateServiceCleanup = new();
    private readonly Dictionary<TextBox, string?> _initialLabInputs = new();
    private Task<IReadOnlyList<string>>? _applicationCleanup;
    private Task? _browserStop;
    private Task? _codexStop;
    private Task? _responsesStop;
    private Control? _focusBeforeClose;
    private PairedChatSession? _workspaceBeforeClose;
    private string? _titleBeforeClose;

    private void InitializeApplicationLifetime()
    {
        foreach (var input in new[] { PromptBox, RawResponsesBodyBox, ResponsesWebSocketEventBox })
            _initialLabInputs[input] = input.Text;
    }

    private bool HasTransientApplicationWork =>
        _pairedChatSessions.Any(session => session.Workbench.HasTransientWork) ||
        _attachments.Count > 0 || _serviceStarts.Count > 0 ||
        _browserSession is not null || _codex is not null || _responsesWebSocket is not null ||
        _trace.Controls.List().Count > 0 || _pendingServerRequests.Count > 0 ||
        _initialLabInputs.Any(input => !string.Equals(input.Key.Text, input.Value, StringComparison.Ordinal)) ||
        !string.IsNullOrEmpty(OutputBox.Text) || !string.IsNullOrEmpty(RawResponsesEventsBox.Text);

    private void ThrowIfApplicationClosing()
    {
        if (_applicationShutdownRequested || _windowClosed)
            throw new InvalidOperationException("SupraChat is closing. Wait for shutdown to finish before starting another operation.");
    }

    // A disconnect button and application shutdown can overlap. Share the exact
    // in-flight cleanup instead of disposing the same native service twice.
    private Task StopBrowserSessionAsync() => _browserStop is { IsCompleted: false }
        ? _browserStop : _browserStop = StopBrowserSessionCoreAsync();
    private Task StopCodexAsync() => _codexStop is { IsCompleted: false }
        ? _codexStop : _codexStop = StopCodexCoreAsync();
    private Task StopResponsesWebSocketAsync() => _responsesStop is { IsCompleted: false }
        ? _responsesStop : _responsesStop = StopResponsesWebSocketCoreAsync();

    // Keep an in-flight factory visible to shutdown even before it has assigned a
    // service field. A result arriving after close consent is cleaned up, never adopted.
    private async Task<T> TrackOwnedServiceStartAsync<T>(string name, Func<Task<T>> start,
        Action<T> adopt, Func<T, ValueTask> dispose) where T : class
    {
        ThrowIfApplicationClosing();
        if (!_serviceStartNames.Add(name))
            throw new InvalidOperationException("This service is already starting. Wait for the current connection attempt to finish before trying again.");
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _serviceStarts.Add(completion.Task);
        try
        {
            var service = await start();
            if (_applicationShutdownRequested || _windowClosed)
            {
                var cleanupName = name + " startup " + Guid.NewGuid().ToString("N")[..8];
                _lateServiceCleanup[cleanupName] = () => dispose(service).AsTask();
                throw new InvalidOperationException("The application began closing while this service was starting. The new service will be stopped.");
            }
            adopt(service);
            return service;
        }
        finally
        {
            _serviceStarts.Remove(completion.Task);
            _serviceStartNames.Remove(name);
            completion.TrySetResult();
        }
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        if (_previewMode || _allowFinalClose)
        {
            base.OnClosing(e);
            return;
        }

        e.Cancel = true;
        base.OnClosing(e);
        // The existing native metadata owner gate finalizes its child and retries
        // owner.Close. It remains authoritative; do not bypass or duplicate it.
        if (OperatingSystem.IsWindows() && _nativeMetadataOwnerLifetime?.IsClosing == true &&
            _nativeMetadataWindow is not null)
            return;
        if (_closeAttemptRunning) return;
        _closeAttemptRunning = true;
        Dispatcher.UIThread.Post(() => _ = RequestApplicationCloseAsync());
    }

    private async Task RequestApplicationCloseAsync()
    {
        try
        {
            if (_applicationShutdownRequested)
            {
                await ShowCloseProblemAsync("Shutdown is still in progress",
                    "SupraChat is still waiting for an owned process or connection to stop. Your drafts are retained. The window stays open, and editing resumes when the outstanding shutdown finishes.");
                return;
            }
            _focusBeforeClose = FocusManager?.GetFocusedElement() as Control;
            _workspaceBeforeClose = _activeChatSession;
            if (HasTransientApplicationWork && !await ConfirmApplicationCloseAsync())
            {
                RestoreFocusAfterCancelledClose();
                return;
            }
            if (!SaveWorkspaceLayout())
            {
                await ShowCloseProblemAsync("Workspace settings could not be saved",
                    "SupraChat remains open, with your drafts retained. Check storage access, then close the app again to retry saving the workspace layout.");
                RestoreFocusAfterCancelledClose();
                return;
            }

            _applicationShutdownRequested = true;
            _paneFocusRequest++;
            _titleBeforeClose = Title;
            Title = "SupraChat — stopping local work…";
            if (Content is Control content) content.IsEnabled = false;
            WorkspaceStatus.Text = "Stopping local processes and connections. Your drafts are retained until shutdown completes.";
            var cleanup = _applicationCleanup = StopOwnedApplicationWorkAsync();
            IReadOnlyList<string> failures;
            try
            {
                failures = await cleanup.WaitAsync(TimeSpan.FromSeconds(10));
            }
            catch (TimeoutException)
            {
                await ShowCloseProblemAsync("Shutdown has not finished",
                    "An owned process or connection has not confirmed shutdown. SupraChat will stay open and retain your drafts. Editing is paused while shutdown continues. You can close the app again after it reports that local work has stopped.");
                _ = ObserveOutstandingShutdownAsync(cleanup);
                return;
            }

            if (failures.Count > 0)
            {
                ResumeAfterIncompleteClose();
                await ShowCloseProblemAsync("Some local work could not be stopped",
                    "SupraChat remains open and your drafts are retained. Check " + string.Join(", ", failures) +
                    ", then close the app again to retry. Remote provider processing may continue after a local connection closes.");
                RestoreFocusAfterCancelledClose();
                return;
            }

            // Only actual Closed clears draft buffers. Another native Closing gate
            // may still need the owner and dispatcher to remain alive.
            _allowFinalClose = true;
            Close();
        }
        catch (Exception)
        {
            if (!_windowClosed)
            {
                ResumeAfterIncompleteClose();
                await ShowCloseProblemAsync("SupraChat could not finish closing",
                    "The app remains open and drafts are retained. Close it again to retry after checking local processes and storage access.");
            }
        }
        finally { _closeAttemptRunning = false; }
    }

    private async Task<bool> ConfirmApplicationCloseAsync()
    {
        var close = new Button { Content = "Discard local drafts and close" };
        var cancel = new Button { Content = "Cancel", IsCancel = true };
        var message = new TextBlock
        {
            Text = "Closing SupraChat clears this app session's local drafts, undo history, terminal scrollback and unsaved lab inputs. Running local shells and app-owned browser and agent connections will stop. ChatGPT conversations and saved workspace settings remain. Remote provider processing may continue after local connections close.",
            TextWrapping = TextWrapping.Wrap
        };
        var dialog = CreateWorkspaceDialog("Close SupraChat?", message, DialogButtons(close, cancel));
        AutomationProperties.SetAutomationId(dialog, "Application.CloseConfirmation");
        AutomationProperties.SetAutomationId(close, "Application.ConfirmClose");
        AutomationProperties.SetAutomationId(cancel, "Application.CancelClose");
        dialog.Opened += (_, _) => cancel.Focus();
        close.Click += (_, _) => dialog.Close(true);
        cancel.Click += (_, _) => dialog.Close(false);
        return await dialog.ShowDialog<bool>(this);
    }

    private async Task ShowCloseProblemAsync(string title, string message)
    {
        var keepOpen = new Button { Content = "Keep app open", IsCancel = true };
        var text = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap };
        AutomationProperties.SetLiveSetting(text, AutomationLiveSetting.Polite);
        var buttons = new StackPanel { Children = { keepOpen } };
        var dialog = CreateWorkspaceDialog(title, text, buttons);
        AutomationProperties.SetAutomationId(dialog, "Application.CloseStatus");
        keepOpen.Click += (_, _) => dialog.Close();
        dialog.Opened += (_, _) => keepOpen.Focus();
        await dialog.ShowDialog(this);
    }

    private async Task<IReadOnlyList<string>> StopOwnedApplicationWorkAsync()
    {
        // Starts admitted before close consent must settle before the final service
        // inventory is stopped. A late result queues cleanup instead of assigning UI state.
        await Task.WhenAll(_serviceStarts.ToArray());
        var failures = new ConcurrentBag<string>();
        async Task Stop(string name, Func<Task> stop)
        {
            try { await stop(); }
            catch (Exception) { failures.Add(name); }
        }
        var stops = new List<Task>
        {
            Stop("browser", StopBrowserSessionAsync),
            Stop("agent connection", StopCodexAsync),
            Stop("Responses connection", StopResponsesWebSocketAsync),
            Stop("local response streams", StopOwnedStreamsForCloseAsync),
            Stop("local drift watch", StopLocalDriftWatchAsync)
        };
        foreach (var session in _pairedChatSessions)
            stops.Add(Stop("workspace terminal", session.Workbench.StopForApplicationCloseAsync));
        foreach (var (name, stop) in _lateServiceCleanup.ToArray())
            stops.Add(Stop(name, async () => { await stop(); _lateServiceCleanup.Remove(name); }));
        stops.Add(Stop("pending preferences", async () =>
        {
            await _preferenceGate.WaitAsync();
            _preferenceGate.Release();
        }));
        await Task.WhenAll(stops);
        return failures.Distinct(StringComparer.Ordinal).ToArray();
    }

    private async Task StopOwnedStreamsForCloseAsync()
    {
        foreach (var stream in _trace.Controls.List())
        {
            if (stream.CancellationRequested) continue;
            var plan = _trace.Execute("control/preview", JsonSerializer.SerializeToElement(new
            {
                stream_id = stream.StreamId, action = "cancel", expected_revision = stream.Revision,
                action_key = Guid.NewGuid()
            }));
            if (plan.GetProperty("outcome").GetString() != "REQUESTED")
            {
                if (_trace.Controls.List().Any(current => current.StreamId == stream.StreamId))
                    throw new InvalidOperationException("Local stream cancellation was not admitted.");
                continue; // It completed concurrently with the close request.
            }
            var receipt = _trace.Execute("control/apply", JsonSerializer.SerializeToElement(new
            {
                plan_id = plan.GetProperty("plan_id").GetGuid(),
                expected_revision = plan.GetProperty("expected_revision").GetInt64(),
                action_key = plan.GetProperty("action_key").GetGuid(), confirmed = true
            }));
            if (receipt.GetProperty("outcome").GetString() == "REFUSED" &&
                _trace.Controls.List().Any(current => current.StreamId == stream.StreamId))
                throw new InvalidOperationException("Local stream cancellation was refused.");
        }
        while (_trace.Controls.List().Count != 0)
            await Task.Delay(100);
    }

    private async Task ObserveOutstandingShutdownAsync(Task<IReadOnlyList<string>> cleanup)
    {
        IReadOnlyList<string> failures;
        try { failures = await cleanup; }
        catch (Exception) { failures = ["owned services"]; }
        if (_windowClosed) return;
        ResumeAfterIncompleteClose();
        WorkspaceStatus.Text = failures.Count == 0
            ? "Local work has stopped. Your drafts are retained. Close SupraChat again when you are ready to discard them and exit."
            : "Shutdown remains incomplete for " + string.Join(", ", failures) + ". Your drafts are retained; close again to retry.";
        RestoreFocusAfterCancelledClose();
    }

    private void ResumeAfterIncompleteClose()
    {
        _applicationShutdownRequested = false;
        _applicationCleanup = null;
        if (Content is Control content) content.IsEnabled = true;
        if (_titleBeforeClose is not null) Title = _titleBeforeClose;
        ResumeLocalDriftWatchAfterIncompleteClose();
    }

    private void RestoreFocusAfterCancelledClose()
    {
        if (ReferenceEquals(_activeChatSession, _workspaceBeforeClose) && _focusBeforeClose is { IsEffectivelyVisible: true, IsEnabled: true } prior &&
            ReferenceEquals(TopLevel.GetTopLevel(prior), this))
            prior.Focus();
        else NavigationRailToggle.Focus();
    }

    protected override void OnClosed(EventArgs e)
    {
        _windowClosed = true;
        _applicationShutdownRequested = true;
        try
        {
            _ = StopLocalDriftWatchAsync();
            CloseBrowserExtensions();
            foreach (var session in _pairedChatSessions)
            {
                ClosePageInspector(session);
                session.Workbench.CloseWorkspace();
            }
            _windowsCompanionHotkey?.Dispose();
            _windowsCompanionHotkey = null;
            _trace.Dispose();
        }
        finally { base.OnClosed(e); }
    }
}
