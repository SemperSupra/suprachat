using System.Security;
using Avalonia.Interactivity;
using Avalonia.Threading;
using SupraChat.Core;

namespace SupraChat;

public partial class WorkbenchView
{
    private WindowsLocalSessionsPipe? _localControl;
    private string? _terminalCommandSession;
    internal Func<(bool Ready, bool Visible)>? ReadPairedWebUi { get; set; }

    private void SelectLocalSession(string? session)
    {
        if (_selectedId != session) EndLocalControl();
        _selectedId = session;
        LocalControlButton.IsEnabled = session is not null;
    }

    private void LocalControl_Click(object? sender, RoutedEventArgs e)
    {
        if (!OperatingSystem.IsWindows() || _selectedId is not { } target || !IsEffectivelyVisible) return;
        var wasListening = _localControl?.IsListening == true;
        EndLocalControl();
        if (wasListening) return;

        try
        {
            WindowsLocalSessionsPipe? listener = null;
            listener = new WindowsLocalSessionsPipe(async (request, token) =>
                await Dispatcher.UIThread.InvokeAsync(() => ApplyLocalControl(listener, target, request, token),
                    DispatcherPriority.Normal, token));
            _localControl = listener;
            LocalControlButton.Content = "Disable local controls";
            LocalControlEndpoint.Text = listener.Endpoint;
            LocalControlEndpoint.IsVisible = true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
        {
            LocalControlError.Text = "Could not enable local controls for this Windows sign-in.";
            LocalControlError.IsVisible = true;
        }
    }

    internal void EndLocalControl()
    {
        var previous = _localControl;
        _localControl = null;
        if (OperatingSystem.IsWindows()) previous?.Dispose();
        LocalControlButton.Content = "Enable local controls";
        LocalControlEndpoint.Text = null;
        LocalControlEndpoint.IsVisible = false;
        LocalControlError.IsVisible = false;
    }

    private LocalSessionsResponse ApplyLocalControl(WindowsLocalSessionsPipe? listener, string target,
        LocalSessionsRequest request, CancellationToken token)
    {
        if (token.IsCancellationRequested || listener is null || !ReferenceEquals(_localControl, listener) ||
            _selectedId != target || !IsEffectivelyVisible)
            return new("SESSION_REVOKED");
        switch (request)
        {
            case { Operation: "read", Session: null, Pane: null }:
                return new("OBSERVED", ReadLocalControlState(target));
            case { Operation: "show" }:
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
            default:
                return new("OPERATION_REFUSED");
        }
    }

    private LocalSessionsState ReadLocalControlState(string session)
    {
        var pane = _paneLayout switch
        {
            PaneLayout.ChatOnly => "webui",
            PaneLayout.TerminalOnly => "terminal",
            PaneLayout.Ledger => "ledger",
            _ => "split"
        };
        var web = ReadPairedWebUi?.Invoke() ?? default;
        var terminal = _terminalHost.Status;
        var ownsCommand = _terminalCommandSession == session;
        var phase = ownsCommand ? terminal.Phase.ToString() : _terminalHost.IsRunning ? "Unbound" : "Ready";
        return new(session, pane, web.Ready, web.Visible, TerminalCommandInput.IsEffectivelyVisible,
            phase, ownsCommand ? terminal.ExitCode : null);
    }
}
