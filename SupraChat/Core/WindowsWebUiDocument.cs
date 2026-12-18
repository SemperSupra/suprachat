using System.Runtime.InteropServices;
using Microsoft.Web.WebView2.Core;

namespace SupraChat.Core;

// Owned by the desktop STA for the lifetime of one native WebView adapter.
internal sealed class WindowsWebUiDocument : IDisposable
{
    private ulong? _navigation;
    private Guid _generation = Guid.NewGuid();
    private bool _ready = true;
    private bool _disposed;
    private readonly Func<string, Task<string>> _executeScript;
    private Task? _draftExecution;

    internal WindowsWebUiDocument(CoreWebView2 core, Func<string, Task<string>>? executeScript = null)
    {
        Core = core;
        _executeScript = executeScript ?? core.ExecuteScriptAsync;
        try
        {
            core.NavigationStarting += NavigationStarting;
            core.SourceChanged += SourceChanged;
            core.NavigationCompleted += NavigationCompleted;
            core.ProcessFailed += ProcessFailed;
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    internal CoreWebView2 Core { get; }
    internal DesktopRendererObservation LastRendererObservation { get; private set; }
    internal Guid? Generation => _ready && !_disposed ? _generation : null;
    internal Guid DraftObservationEpoch { get; private set; } = Guid.NewGuid();
    internal bool DraftDispatchPending
    {
        get
        {
            if (_draftExecution is { IsCompleted: false }) return true;
            _draftExecution = null;
            return false;
        }
    }

    internal void InvalidateDraftObservations() => DraftObservationEpoch = Guid.NewGuid();

    internal Task<string> StartScript(string script, bool changesDraft)
    {
        var execution = _executeScript(script);
        if (changesDraft)
        {
            _draftExecution = execution;
            _ = ObserveSettlementAsync(execution);
        }
        return execution;
    }

    private static async Task ObserveSettlementAsync(Task execution)
    {
        // A cancelled caller must leave the native task observable until it settles.
        try { await execution.ConfigureAwait(false); }
        catch { /* The caller receives the typed uncertainty if it cannot read the result. */ }
    }

    private void NavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs args)
    {
        _navigation = args.NavigationId;
        LastRendererObservation = DesktopRendererObservation.Navigating;
        _ready = false;
        _generation = Guid.NewGuid();
    }

    private void SourceChanged(object? sender, CoreWebView2SourceChangedEventArgs args) =>
        _generation = Guid.NewGuid();

    private void NavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs args)
    {
        if (_navigation != args.NavigationId) return;
        _navigation = null;
        _ready = args.IsSuccess;
        LastRendererObservation = args.IsSuccess
            ? DesktopRendererObservation.NavigationSucceeded : DesktopRendererObservation.NavigationFailed;
    }

    private void ProcessFailed(object? sender, CoreWebView2ProcessFailedEventArgs args)
    {
        var renderer = args.ProcessFailedKind switch
        {
            CoreWebView2ProcessFailedKind.BrowserProcessExited => DesktopRendererObservation.BrowserExited,
            CoreWebView2ProcessFailedKind.RenderProcessExited => DesktopRendererObservation.RendererExited,
            CoreWebView2ProcessFailedKind.RenderProcessUnresponsive => DesktopRendererObservation.RendererUnresponsive,
            _ => DesktopRendererObservation.Unobserved
        };
        if (renderer == DesktopRendererObservation.Unobserved) return;
        LastRendererObservation = renderer;
        _navigation = null;
        _ready = false;
        _generation = Guid.NewGuid();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            Core.NavigationStarting -= NavigationStarting;
            Core.SourceChanged -= SourceChanged;
            Core.NavigationCompleted -= NavigationCompleted;
            Core.ProcessFailed -= ProcessFailed;
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException)
        {
            // A destroyed adapter has already retired its document.
        }
    }
}
