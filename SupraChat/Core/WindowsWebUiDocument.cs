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
    internal Guid? Generation => _ready && !_disposed ? _generation : null;

    private void NavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs args)
    {
        _navigation = args.NavigationId;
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
    }

    private void ProcessFailed(object? sender, CoreWebView2ProcessFailedEventArgs args)
    {
        if (args.ProcessFailedKind is not (CoreWebView2ProcessFailedKind.BrowserProcessExited or
            CoreWebView2ProcessFailedKind.RenderProcessExited or CoreWebView2ProcessFailedKind.RenderProcessUnresponsive))
            return;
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
