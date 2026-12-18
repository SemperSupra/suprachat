using System.Security;
using System.Text.Json;
using Avalonia.Interactivity;
using Avalonia.Threading;
using SupraChat.Core;

namespace SupraChat;

public partial class WorkbenchView
{
    private WindowsLocalSessionsPipe? _localControl;
    private CancellationTokenSource? _enableLocalControl;
    private string? _terminalCommandSession;
    private string? _terminalCommandId;
    private string? _paneTextScope;
    private string _terminalDraftRevision = "";
    private long? _observedTerminalDraftVersion;
    internal Func<(bool Ready, bool Visible)>? ReadPairedWebUi { get; set; }
    internal Func<string?, string, string?, string?, CancellationToken, bool, Task<WindowsWebUiDraft.Result>>?
        RequestPairedWebUiText { get; set; }

    private void SelectLocalSession(string? session)
    {
        if (_selectedId != session) EndLocalControl();
        _selectedId = session;
        LocalControlButton.IsEnabled = session is not null;
        LocalControlTextAccess.IsEnabled = session is not null && _localControl is null;
    }

    private async void LocalControl_Click(object? sender, RoutedEventArgs e)
    {
        if (!OperatingSystem.IsWindows() || _selectedId is not { } target || !IsEffectivelyVisible) return;
        var wasEnablingOrListening = _enableLocalControl is not null || _localControl?.IsListening == true;
        var allowText = LocalControlTextAccess.IsChecked == true;
        EndLocalControl();
        if (wasEnablingOrListening) return;

        using var enable = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        _enableLocalControl = enable;
        try
        {
            var session = await _authority.InspectAsync(target, enable.Token);
            if (!ReferenceEquals(_enableLocalControl, enable) || _selectedId != target || !IsEffectivelyVisible)
                return;
            if (session is null || session.IsArchived)
            {
                LocalControlError.Text = "Local controls require an active session.";
                LocalControlError.IsVisible = true;
                return;
            }
            enable.Token.ThrowIfCancellationRequested();
            var consent = LocalControlRevision(session);
            WindowsLocalSessionsPipe? listener = null;
            listener = new WindowsLocalSessionsPipe(async (request, token) =>
                await (await Dispatcher.UIThread.InvokeAsync(
                    () => ApplyLocalControlAsync(listener, target, consent, request, token), DispatcherPriority.Normal, token)));
            _localControl = listener;
            _paneTextScope = allowText ? Guid.NewGuid().ToString("N") : null;
            LocalControlButton.Content = "Disable local controls";
            LocalControlTextAccess.IsChecked = allowText;
            LocalControlTextAccess.IsEnabled = false;
            LocalControlEndpoint.Text = listener.Endpoint;
            LocalControlEndpoint.IsVisible = true;
        }
        catch (Exception ex) when (IsSessionAuthorityFailure(ex) ||
                                   ex is OperationCanceledException or UnauthorizedAccessException or SecurityException)
        {
            if (ReferenceEquals(_enableLocalControl, enable))
            {
                LocalControlError.Text = "Could not enable local controls for this session.";
                LocalControlError.IsVisible = true;
            }
        }
        finally
        {
            if (ReferenceEquals(_enableLocalControl, enable))
                _enableLocalControl = null;
        }
    }

    internal void EndLocalControl() => ClearLocalControl(disconnect: true);

    private void ClearLocalControl(bool disconnect)
    {
        var previous = _localControl;
        var pending = _enableLocalControl;
        _localControl = null;
        _enableLocalControl = null;
        pending?.Cancel();
        _paneTextScope = null;
        _observedTerminalDraftVersion = null;
        if (disconnect && OperatingSystem.IsWindows()) previous?.Dispose();
        LocalControlButton.Content = "Enable local controls";
        LocalControlEndpoint.Text = null;
        LocalControlEndpoint.IsVisible = false;
        LocalControlError.IsVisible = false;
        LocalControlTextAccess.IsChecked = false;
        LocalControlTextAccess.IsEnabled = _selectedId is not null;
    }

    private bool IsLocalControlActive(WindowsLocalSessionsPipe? listener, string target, CancellationToken token) =>
        !token.IsCancellationRequested && listener is not null && ReferenceEquals(_localControl, listener) &&
        _selectedId == target && IsEffectivelyVisible;

    private static (long? LifecycleVersion, long? LegacyVersion) LocalControlRevision(SessionLedgerState session) =>
        (session.LifecycleVersion, session.LifecycleVersion is null ? session.Version : null);

    private static bool IsSessionAuthorityFailure(Exception error) =>
        error is HttpRequestException or IOException or InvalidDataException or JsonException ||
        error is InvalidOperationException { Message: "W6_SYNTHETIC_OWNER_UNAVAILABLE" };

    private async Task<LocalSessionsResponse> ApplyLocalControlAsync(WindowsLocalSessionsPipe? listener, string target,
        (long? LifecycleVersion, long? LegacyVersion) consent, LocalSessionsRequest request, CancellationToken token)
    {
        if (!IsLocalControlActive(listener, target, token))
            return new("SESSION_REVOKED");
        if (request.Session is { } requested && requested != target)
            return new("SESSION_MISMATCH");
        if (request.Operation != "terminal/output" && (request.CommandId is not null || request.Cursor is not null))
            return new("OPERATION_REFUSED");

        SessionLedgerState? session;
        try
        {
            session = await _authority.InspectAsync(target, token);
        }
        catch (Exception ex) when (IsSessionAuthorityFailure(ex))
        {
            return new("SESSION_AUTHORITY_UNAVAILABLE");
        }
        if (!IsLocalControlActive(listener, target, token))
            return new("SESSION_REVOKED");
        if (session is null || session.IsArchived || LocalControlRevision(session) != consent)
        {
            // The pipe sends this last refusal before closing the endpoint.
            ClearLocalControl(disconnect: false);
            return new("SESSION_REVOKED");
        }

        switch (request)
        {
            case { Operation: "read", Session: null, Pane: null, Revision: null, Text: null }:
                return new("OBSERVED", ReadLocalControlState(target));
            case { Operation: "show", Revision: null, Text: null }:
                if (request.Session != target) return new("SESSION_MISMATCH");
                if (request.Pane is not ("ledger" or "split" or "webui" or "terminal"))
                    return new("INVALID_PANE");
                if (request.Pane == "ledger")
                    PairedChatLayout.IsChecked = false;
                else
                {
                    PairedChatLayout.IsChecked = true;
                    PairedPaneView.SelectedIndex = request.Pane switch { "webui" => 1, "terminal" => 2, _ => 0 };
                }
                return new("APPLIED", ReadLocalControlState(target));
            case { Operation: "terminal/output", Pane: null, Revision: null, Text: null }:
                if (request.Session != target) return new("SESSION_MISMATCH");
                if (_paneTextScope is null) return new("TEXT_ACCESS_REQUIRED");
                if (request.Cursor is not long cursor || cursor < 0 || !Guid.TryParseExact(request.CommandId, "N", out _))
                    return new("INVALID_OUTPUT_REQUEST");
                if (_terminalCommandSession != target || _terminalCommandId != request.CommandId)
                    return new("COMMAND_MISMATCH");
                var (terminalStatus, output) = _terminalHost.ReadOutput(cursor);
                return output is null ? new("INVALID_OUTPUT_CURSOR") :
                    new("OBSERVED", ReadLocalControlState(target, terminalStatus), TerminalOutput: output);
            case { Operation: "panes/read" or "terminal/read" or "terminal/stage" or "webui/read" or "webui/stage" or "webui/diagnose", Pane: null }:
                if (request.Session != target) return new("SESSION_MISMATCH");
                var diagnosticOnly = request.Operation == "webui/diagnose";
                var paired = request.Operation == "panes/read";
                var scope = _paneTextScope;
                if (scope is null && !diagnosticOnly) return new("TEXT_ACCESS_REQUIRED");
                var stage = request.Operation.EndsWith("/stage", StringComparison.Ordinal);
                var webUi = paired || request.Operation.StartsWith("webui/", StringComparison.Ordinal);
                if (stage
                    ? !Guid.TryParse(request.Revision, out _) || !LocalSessionsControl.IsDraftText(request.Text, webUi)
                    : request.Text is not null || request.Revision is not null)
                    return new("INVALID_DRAFT_REQUEST");
                if (!webUi) return ApplyTerminalText(target, request, stage);
                var text = stage ? request.Text!.ReplaceLineEndings("\n") : null;
                var result = RequestPairedWebUiText is { } access
                    ? await access(session.ConversationUrl, scope ?? "", request.Revision, text, token, diagnosticOnly)
                    : new WindowsWebUiDraft.Result("WEBUI_UNAVAILABLE");
                if (!IsLocalControlActive(listener, target, token))
                    return new(stage ? "DRAFT_STATE_UNKNOWN" : "SESSION_REVOKED");
                if (paired)
                {
                    if (_drafts.SelectedId != target) return new("SESSION_REVOKED");
                    return new("OBSERVED", ReadLocalControlState(target), result.WebUi, ReadTerminalText(target),
                        WebUiStatus: result.Status);
                }
                var state = result.WebUi is null && result.Diagnostic is null ? null : ReadLocalControlState(target);
                return new(result.Status, state, result.WebUi, WebUiDiagnostic: result.Diagnostic);
            default:
                return new("OPERATION_REFUSED");
        }
    }

    private LocalSessionsResponse ApplyTerminalText(string session, LocalSessionsRequest request, bool stage)
    {
        if (_drafts.SelectedId != session) return new("SESSION_REVOKED");
        var local = ReadTerminalText(session);
        if (!stage) return new("OBSERVED", ReadLocalControlState(session), Terminal: local);
        if (request.Revision != local.Draft.Revision) return new("STALE_DRAFT");
        if (!local.Draft.CanStage || !_drafts.TryStageEmptyTerminalDraft(session, request.Text!))
            return new("DRAFT_OCCUPIED");
        RefreshDraftFields();
        return new("STAGED", ReadLocalControlState(session), Terminal: ReadTerminalText(session));
    }

    private LocalTerminalText ReadTerminalText(string session)
    {
        var draft = _drafts.ReadSelected().TerminalInput;
        if (_observedTerminalDraftVersion != _drafts.TerminalDraftVersion)
        {
            _observedTerminalDraftVersion = _drafts.TerminalDraftVersion;
            _terminalDraftRevision = Guid.NewGuid().ToString("N");
        }
        var content = new LocalPaneText(draft[..Math.Min(draft.Length, LocalSessionsControl.DraftLimit)],
            draft.Length > LocalSessionsControl.DraftLimit);
        var output = _terminalCommandSession == session ? _terminalHost.LastOutput : null;
        var tail = output is null ? null : new LocalPaneText(
            output[Math.Max(output.Length - LocalSessionsControl.OutputLimit, 0)..],
            output.Length > LocalSessionsControl.OutputLimit);
        return new(new(_terminalDraftRevision, content, draft.Length == 0 && !_drafts.HasPendingReview), tail);
    }

    private LocalSessionsState ReadLocalControlState(string session, SessionTerminalHost.TerminalStatus? terminalSnapshot = null)
    {
        var pane = _paneLayout switch
        {
            PaneLayout.ChatOnly => "webui",
            PaneLayout.TerminalOnly => "terminal",
            PaneLayout.Ledger => "ledger",
            _ => "split"
        };
        var web = ReadPairedWebUi?.Invoke() ?? default;
        var terminal = terminalSnapshot ?? _terminalHost.Status;
        var ownsCommand = _terminalCommandSession == session;
        var phase = ownsCommand ? terminal.Phase.ToString() : _terminalHost.IsRunning ? "Unbound" : "Ready";
        return new(session, pane, web.Ready, web.Visible, TerminalCommandInput.IsEffectivelyVisible,
            phase, ownsCommand ? terminal.ExitCode : null, _paneTextScope is not null,
            ownsCommand ? _terminalCommandId : null, ownsCommand ? terminal.Observation : null);
    }
}
