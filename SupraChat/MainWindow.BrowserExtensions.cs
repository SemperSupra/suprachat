using System.Runtime.CompilerServices;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using SupraChat.Core;

namespace SupraChat;

public partial class MainWindow
{
    private BrowserPreferences _browserPreferences = new();
    private BrowserPreferences _startupBrowserPreferences = new();
    private Task<WindowsBrowserEnvironment>? _extensionEnvironmentTask;
    private WindowsBrowserEnvironment? _extensionEnvironment;
    private readonly CancellationTokenSource _extensionLifetime = new();
    private readonly HashSet<NativeWebView> _extensionViews = new();
    private readonly ConditionalWeakTable<NativeWebView, object> _knownExtensionViews = new();
    private readonly List<Window> _extensionDashboards = new();
    private bool _extensionOperationBusy;
    private bool _extensionShutdown;

    private void InitializeBrowserPreferences()
    {
        BrowserExtensionsEnabled.IsChecked = _browserPreferences.ExtensionsEnabled;
        BrowserDevToolsEnabled.IsChecked = _browserPreferences.DevToolsEnabled;
        BrowserExtensionsEnabled.IsEnabled = OperatingSystem.IsWindows() && !_previewMode;
        BrowserDevToolsEnabled.IsEnabled = !_previewMode;
        BrowserExtensionsEnabled.IsCheckedChanged += (_, _) => SaveBrowserPreferences();
        BrowserDevToolsEnabled.IsCheckedChanged += (_, _) => SaveBrowserPreferences();
        BrowserExtensionsStatus.Text = OperatingSystem.IsWindows()
            ? "Enable extensions and restart SupraChat, then install the pinned official Violentmonkey MV3 ZIP. Manage scripts and MCP consent in its own dashboard."
            : "This native browser engine does not host Chromium extensions. The page inspector is available; embedded Violentmonkey is currently a Windows integration.";
        UpdateExtensionControls();
    }

    private void SaveBrowserPreferences()
    {
        if (_previewMode || _extensionShutdown) return;
        try
        {
            var next = _browserPreferences with { ExtensionsEnabled = BrowserExtensionsEnabled.IsChecked == true,
                DevToolsEnabled = BrowserDevToolsEnabled.IsChecked == true };
            next.Save(); _browserPreferences = next;
            BrowserExtensionsStatus.Text = "Browser settings saved. Restart SupraChat to apply extension or developer-tool changes.";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
        { BrowserExtensionsStatus.Text = "Browser settings could not be saved."; }
    }

    private void UpdateExtensionControls()
    {
        var available = !_previewMode && !_extensionShutdown && !_extensionOperationBusy &&
            OperatingSystem.IsWindows() && _extensionEnvironment is { ExtensionsEnabled: true };
        InstallViolentmonkey.IsEnabled = OpenViolentmonkey.IsEnabled = available;
    }

    private async Task ApplyBrowserEnvironmentAsync(NativeWebView? view, WebViewEnvironmentRequestedEventArgs request)
    {
        BrowserConfiguration.ApplyChatEnvironment(request);
        request.EnableDevTools = _startupBrowserPreferences.DevToolsEnabled;
        if (_previewMode || _extensionShutdown || !_startupBrowserPreferences.ExtensionsEnabled ||
            request is not WindowsWebView2EnvironmentRequestedEventArgs windows || view is null) return;
        using var deferral = request.GetDeferral();
        try
        {
            _extensionEnvironmentTask ??= WindowsBrowserEnvironment.CreateAsync(
                Path.Combine(AppState.DirectoryPath, "webview", "windows"), true, _extensionLifetime.Token);
            var environment = await _extensionEnvironmentTask;
            if (_extensionShutdown) { environment.Dispose(); return; }
            _extensionEnvironment = environment;
            _extensionViews.Add(view);
            if (!_knownExtensionViews.TryGetValue(view, out _))
            {
                _knownExtensionViews.Add(view, new object());
                view.AdapterDestroyed += (_, _) => ReleaseExtensionView(view);
                view.DetachedFromVisualTree += (_, _) => ReleaseExtensionView(view);
                view.AdapterCreated += (_, _) => UpdateExtensionControls();
            }
            windows.ExplicitEnvironment = environment.NativePointer;
            BrowserExtensionsStatus.Text = "Extension-enabled browser environment created. Install the official package to add Violentmonkey; registration and script execution are checked separately.";
            UpdateExtensionControls();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or
            System.Runtime.InteropServices.COMException or DllNotFoundException or EntryPointNotFoundException or
            BadImageFormatException or TimeoutException or OperationCanceledException)
        {
            if (!_extensionShutdown) BrowserExtensionsStatus.Text = "The extension-enabled browser could not be initialized. Extensions are unavailable in this session; restart after checking the WebView2 runtime.";
            UpdateExtensionControls();
        }
    }

    private void ReleaseExtensionView(NativeWebView view)
    {
        _extensionViews.Remove(view);
        if (_extensionShutdown && _extensionViews.Count == 0)
        { _extensionEnvironment?.Dispose(); _extensionEnvironment = null; }
    }

    private IntPtr ActiveExtensionCore()
    {
        if (_extensionShutdown || _extensionEnvironment is not { ExtensionsEnabled: true } ||
            _activeChatSession is not { } session || _closingWorkspaces.Contains(session.Settings.Id) ||
            session.WebView.TryGetPlatformHandle() is not IWindowsWebView2PlatformHandle handle || handle.CoreWebView2 == IntPtr.Zero)
            throw new InvalidOperationException("The embedded Windows browser is not ready for extensions.");
        return handle.CoreWebView2;
    }

    private async void InstallViolentmonkey_Click(object? sender, RoutedEventArgs e)
    {
        if (_extensionOperationBusy || _extensionShutdown || !StorageProvider.CanOpen) return;
        _extensionOperationBusy = true; UpdateExtensionControls();
        try
        {
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Select official " + WindowsBrowserExtensions.PackageFileName,
                AllowMultiple = false, FileTypeFilter = [new FilePickerFileType("Official Violentmonkey MV3 ZIP") { Patterns = ["*.zip"] }]
            });
            if (files.Count != 1 || _extensionShutdown) return;
            var archive = files[0].TryGetLocalPath();
            if (archive is null) throw new IOException("A local ZIP is required.");
            BrowserExtensionsStatus.Text = "Verifying the pinned upstream archive and preparing its application-owned directory…";
            var prepared = await WindowsBrowserExtensions.PreparePinnedAsync(archive,
                Path.Combine(AppState.DirectoryPath, "webview", "extensions"), _extensionLifetime.Token);
            var receipt = await WindowsBrowserExtensions.InstallAsync(ActiveExtensionCore(), prepared, _extensionLifetime.Token);
            if (_extensionShutdown) return;
            _browserPreferences = _browserPreferences with { ViolentmonkeyExtensionId = receipt.ExtensionId };
            _browserPreferences.Save();
            BrowserExtensionsStatus.Text = receipt.InventoryVerified && receipt.Enabled
                ? "Official Violentmonkey is registered and enabled. Open its dashboard to manage scripts and authorize its MCP connection. Individual script behavior still requires verification."
                : "Installation returned without verified enabled inventory. Review the dashboard before using scripts.";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or
            System.Runtime.InteropServices.COMException or TimeoutException or OperationCanceledException)
        { if (!_extensionShutdown) BrowserExtensionsStatus.Text = "Violentmonkey installation was not verified. Use the exact official " + WindowsBrowserExtensions.PackageFileName + " archive and an extension-enabled Windows browser."; }
        finally { _extensionOperationBusy = false; UpdateExtensionControls(); }
    }

    private async void OpenViolentmonkey_Click(object? sender, RoutedEventArgs e)
    {
        if (_extensionOperationBusy || _extensionShutdown) return;
        _extensionOperationBusy = true; UpdateExtensionControls();
        try
        {
            var inventory = await WindowsBrowserExtensions.InventoryAsync(ActiveExtensionCore(), _extensionLifetime.Token);
            var installed = inventory.SingleOrDefault(item => item.Id == _browserPreferences.ViolentmonkeyExtensionId && item.Enabled);
            if (installed is null) { BrowserExtensionsStatus.Text = "Install the pinned official package before opening its dashboard."; return; }
            if (_extensionShutdown) return;
            var view = new NativeWebView();
            view.EnvironmentRequested += ChatView_EnvironmentRequested;
            view.AdapterCreated += (_, _) =>
            {
                try
                {
                    if (!_extensionShutdown && view.TryGetPlatformHandle() is IWindowsWebView2PlatformHandle handle)
                        WindowsBrowserExtensions.OpenDashboard(handle.CoreWebView2, installed.Id);
                }
                catch (Exception error) when (error is InvalidOperationException or ArgumentException or System.Runtime.InteropServices.COMException)
                { if (!_extensionShutdown) BrowserExtensionsStatus.Text = "The extension dashboard navigation could not be requested."; }
            };
            var window = new Window { Title = "Violentmonkey — SupraChat browser profile", Width = 960, Height = 720,
                MinWidth = 360, MinHeight = 360, Content = view, WindowStartupLocation = WindowStartupLocation.CenterOwner };
            AutomationProperties.SetAutomationId(window, "Browser.ViolentmonkeyDashboard");
            AutomationProperties.SetName(view, "Official Violentmonkey dashboard");
            _extensionDashboards.Add(window);
            window.Closed += (_, _) => _extensionDashboards.Remove(window);
            window.Show(this);
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException or
            System.Runtime.InteropServices.COMException or TimeoutException or OperationCanceledException)
        { if (!_extensionShutdown) BrowserExtensionsStatus.Text = "The registered extension dashboard could not be opened."; }
        finally { _extensionOperationBusy = false; UpdateExtensionControls(); }
    }

    private void CloseBrowserExtensions()
    {
        _extensionShutdown = true; _extensionLifetime.Cancel();
        foreach (var window in _extensionDashboards.ToArray()) window.Close();
        if (_extensionViews.Count == 0) { _extensionEnvironment?.Dispose(); _extensionEnvironment = null; }
    }
}
