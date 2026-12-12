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

    internal WindowsWebUiDocument(CoreWebView2 core)
    {
        Core = core;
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
    internal DesktopRendererEvent LastRendererEvent { get; private set; }
    internal DesktopRendererObservation LastRendererObservation => LastRendererEvent.Kind;
    internal Guid? Generation => _ready && !_disposed ? _generation : null;

    private void NavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs args)
    {
        _navigation = args.NavigationId;
        LastRendererEvent = DesktopRendererEvent.Observe(DesktopRendererObservation.Navigating);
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
        LastRendererEvent = DesktopRendererEvent.Observe(args.IsSuccess
            ? DesktopRendererObservation.NavigationSucceeded : DesktopRendererObservation.NavigationFailed);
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
        LastRendererEvent = DesktopRendererEvent.Observe(renderer);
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
