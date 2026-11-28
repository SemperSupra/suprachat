using System.ComponentModel;
using System.Text;
using System.Text.Json;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using SupraChat.Core;

namespace SupraChat;

internal enum TerminalFocusRequest
{
    NextRegion,
    PreviousRegion
}

public partial class InteractiveTerminalView : UserControl
{
    private const int BufferLimit = 256 * 1024;
    private static readonly Lazy<string> TerminalDocument = new(() =>
        ReadAsset("terminal.html")
            .Replace("/* XTERM_CSS */", ReadAsset("xterm.css"), StringComparison.Ordinal)
            .Replace("/* XTERM_JS */", ReadAsset("xterm.js"), StringComparison.Ordinal)
            .Replace("/* FIT_JS */", ReadAsset("addon-fit.js"), StringComparison.Ordinal));
    private readonly object _outputGate = new();
    private readonly StringBuilder _history = new();
    private readonly StringBuilder _pending = new();
    private readonly DispatcherTimer _renderTimer;
    private IInteractiveTerminal? _shell;
    private string _documentToken = string.Empty;
    private Uri? _documentAddress;
    private bool _ready;
    private bool _rendering;
    private bool _resizing;
    private bool _starting;
    private bool _closing;
    private bool _stopWhenStarted;
    private TaskCompletionSource? _shellCompletion;
    private string? _selectionRequest;
    private AccessibilityPreferences _preferences = AccessibilityPreferences.Default;
    private Window? _outputReader;
    private TextBox? _outputReaderText;
    private TextBlock? _outputReaderStatus;
    private string? _snapshotRequest;
    private int _columns = 80;
    private int _rows = 24;

    internal Func<(string? Directory, IReadOnlyDictionary<string, string>? Environment)>? GetSettings { get; set; }
    internal event Action<string>? SelectionForChat;
    internal event Action? SelectionRequestStarted;
    internal event Action<TerminalFocusRequest>? FocusRegionRequested;
    internal Task CloseCompletion => _shellCompletion?.Task ?? Task.CompletedTask;
    internal bool HasTransientWork
    {
        get
        {
            lock (_outputGate)
                return _starting || _shell is not null || _selectionRequest is not null || _history.Length > 0;
        }
    }
    internal double MinimumUsableWidth => Math.Max(260 * _preferences.InterfaceScale,
        ShellChoice.DesiredSize.Width + 12);
    internal double MinimumUsableHeight =>
        Math.Max(TerminalControls.Bounds.Height, 36 * _preferences.InterfaceScale) + TerminalControls.Margin.Top + TerminalControls.Margin.Bottom +
        Math.Max(InteractiveStatus.Bounds.Height, 32 * _preferences.InterfaceScale) + InteractiveStatus.Margin.Top + InteractiveStatus.Margin.Bottom +
        6 * Math.Ceiling(14 * _preferences.InterfaceScale * 1.3) + 10;

    public InteractiveTerminalView()
    {
        InitializeComponent();
        InitializeProfiles();
        _renderTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(30) };
        _renderTimer.Tick += (_, _) => _ = RenderOutputAsync();
        TerminalView.EnvironmentRequested += (_, args) =>
        {
            args.EnableDevTools = false;
            if (args is Avalonia.Platform.WindowsWebView2EnvironmentRequestedEventArgs windows)
            {
                windows.UserDataFolder = Path.Combine(AppState.DirectoryPath, "terminal-webview");
                windows.ProfileName = "SupraChatTerminal";
                windows.IsInPrivateModeEnabled = true;
            }
        };
        TerminalView.NavigationStarted += (_, args) =>
        {
            if (args.Request != _documentAddress && args.Request != new Uri("about:blank"))
                args.Cancel = true;
        };
        TerminalView.NewWindowRequested += (_, args) => args.Handled = true;
        TerminalView.AdapterDestroyed += (_, _) =>
        {
            _ready = false;
            _selectionRequest = null;
            _snapshotRequest = null;
            StartShell.IsEnabled = false;
            _renderTimer.Stop();
        };
        TerminalView.Loaded += (_, _) =>
        {
            if (!_closing && !_ready)
                LoadTerminalDocument();
        };
        TerminalView.NavigationCompleted += (_, args) =>
        {
            if (!args.IsSuccess && !_closing && !_ready)
                InteractiveStatus.Text = "Terminal view failed to load. Select Retry terminal view.";
        };
        TerminalView.WebMessageReceived += (_, args) => ReceiveMessage(args.Body);
    }

    private async void LoadTerminalDocument()
    {
        _ready = false;
        _selectionRequest = null;
        _snapshotRequest = null;
        StartShell.IsEnabled = false;
        _renderTimer.Stop();
        InteractiveStatus.Text = "Loading interactive terminal…";
        var token = Guid.NewGuid().ToString("N");
        var previous = _documentAddress;
        try
        {
            var directory = Path.Combine(Path.GetTempPath(), "SupraChat-Terminal");
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, token + ".html");
            File.WriteAllText(path, TerminalDocument.Value.Replace("TERMINAL_DOCUMENT_TOKEN", token, StringComparison.Ordinal));
            _documentAddress = new Uri(path);
            _documentToken = token;
            TerminalView.Source = _documentAddress;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            InteractiveStatus.Text = "Could not create the local terminal view.";
            return;
        }
        DeleteTerminalDocument(previous);
        await Task.Delay(TimeSpan.FromSeconds(8));
        if (!_closing && !_ready && _documentToken == token)
            InteractiveStatus.Text = "Terminal view did not connect. Select Retry terminal view.";
    }

    private void RetryView_Click(object? sender, RoutedEventArgs e) => LoadTerminalDocument();

    internal void CloseShell()
    {
        if (_closing) return;
        _closing = true;
        _stopWhenStarted = true;
        _ready = false;
        _documentToken = string.Empty;
        _selectionRequest = _snapshotRequest = null;
        _renderTimer.Stop();
        _shell?.Stop();
        _outputReader?.Close();
        _profileDetails?.Close();
        _programDialog?.Close();
        lock (_outputGate)
        {
            _history.Clear();
            _pending.Clear();
        }
        DeleteTerminalDocument(_documentAddress);
    }

    internal Task StopAsync()
    {
        _stopWhenStarted = true;
        _shell?.Stop();
        return CloseCompletion;
    }

    private static void DeleteTerminalDocument(Uri? document)
    {
        if (document is null)
            return;
        try
        {
            File.Delete(document.LocalPath);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // A renderer that is closing can still hold the file open.
        }
    }

    internal void FocusInput()
    {
        if (!_ready || _shell is null)
        {
            if (StartShell.IsEnabled)
                StartShell.Focus();
            else if (ShellChoice.IsEnabled)
                ShellChoice.Focus();
            else
                ReadOutputButton.Focus();
            return;
        }
        TerminalView.Focus();
        _ = SendToViewAsync(_documentToken, "focus");
    }

    internal void ApplyAccessibilityPreferences(AccessibilityPreferences preferences)
    {
        _preferences = AccessibilityPreferencesStore.Normalize(preferences);
        if (_outputReader is not null)
            _outputReader.FontSize = 14 * _preferences.InterfaceScale;
        if (_ready)
            _ = SendPreferencesAsync();
    }

    private Task<bool> SendPreferencesAsync() => SendToViewAsync(_documentToken, "preferences", new
    {
        fontSize = 14 * _preferences.InterfaceScale,
        reducedMotion = _preferences.ReducedMotion,
        appearance = _preferences.Appearance
    });

    private void FocusTerminal_Click(object? sender, RoutedEventArgs e)
    {
        TerminalActionsButton.Flyout?.Hide();
        Dispatcher.UIThread.Post(() =>
        {
            if (!_closing && IsEffectivelyVisible)
                FocusInput();
        });
    }

    private void ReceiveMessage(string? message)
    {
        if (_closing || string.IsNullOrEmpty(_documentToken) || string.IsNullOrEmpty(message) || message.Length > 110_000)
            return;
        try
        {
            using var document = JsonDocument.Parse(message);
            var data = document.RootElement;
            if (data.GetProperty("token").GetString() != _documentToken)
                return;
            switch (data.GetProperty("kind").GetString())
            {
                case "ready" when !_ready:
                    ReadSize(data);
                    lock (_outputGate)
                    {
                        _pending.Clear();
                        _pending.Append(_history);
                    }
                    _ready = true;
                    _ = SendPreferencesAsync();
                    _renderTimer.Start();
                    UpdateStartAvailability();
                    if (_shell is null) ShowProfileStatus();
                    else InteractiveStatus.Text = "Shell running. F6 moves between workspace regions.";
                    break;
                case "focus-region" when _ready:
                    if (data.GetProperty("direction").GetString() is "next")
                        FocusRegionRequested?.Invoke(TerminalFocusRequest.NextRegion);
                    else if (data.GetProperty("direction").GetString() is "previous")
                        FocusRegionRequested?.Invoke(TerminalFocusRequest.PreviousRegion);
                    break;
                case "snapshot" when _ready && _outputReader is not null && _snapshotRequest is not null:
                    if (data.GetProperty("requestId").GetString() == _snapshotRequest &&
                        data.GetProperty("text").GetString() is { } snapshot &&
                        Encoding.UTF8.GetByteCount(snapshot) <= 16 * 1024)
                    {
                        _snapshotRequest = null;
                        _outputReaderText!.Text = snapshot;
                        _outputReaderStatus!.Text = string.IsNullOrEmpty(snapshot)
                            ? "The terminal buffer is empty. Refresh after the shell produces output."
                            : "Snapshot refreshed. The shell keeps running; refresh when you want newer output.";
                    }
                    break;
                case "input" when _ready && _shell is not null:
                    if (data.GetProperty("text").GetString() is { Length: > 0 and <= 16384 } input &&
                        !_shell.Send(input))
                        InteractiveStatus.Text = "Terminal input queue is full or the shell has stopped.";
                    break;
                case "resize" when _ready:
                    ReadSize(data);
                    break;
                case "selection" when _ready && _selectionRequest is not null:
                    if (data.GetProperty("requestId").GetString() != _selectionRequest)
                        break;
                    _selectionRequest = null;
                    if (data.GetProperty("text").GetString() is { Length: > 0 } selection &&
                        Encoding.UTF8.GetByteCount(selection) <= 16 * 1024)
                        SelectionForChat?.Invoke(selection);
                    else
                        InteractiveStatus.Text = "Select up to 16 KiB of terminal text to review.";
                    break;
            }
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
        {
            // Ignore incomplete messages from a terminal page that is being detached.
        }
    }

    private void ReadSize(JsonElement data)
    {
        _columns = data.GetProperty("cols").GetInt32();
        _rows = data.GetProperty("rows").GetInt32();
        if (_shell is { } shell && !_resizing)
            _ = ResizeShellAsync(shell);
    }

    private async Task ResizeShellAsync(IInteractiveTerminal shell)
    {
        _resizing = true;
        try
        {
            (int Columns, int Rows) size;
            do
            {
                size = (_columns, _rows);
                await Task.Run(() => shell.Resize(size.Columns, size.Rows));
            } while (ReferenceEquals(_shell, shell) && size != (_columns, _rows));
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or Win32Exception)
        {
            if (!_closing && ReferenceEquals(_shell, shell))
                InteractiveStatus.Text = "The terminal size could not be updated. The running program may have exited.";
        }
        finally
        {
            _resizing = false;
        }
    }

    private async void StartShell_Click(object? sender, RoutedEventArgs e)
    {
        await StartSelectedProfileAsync(elevated: false);
    }

    private async Task StartSelectedProfileAsync(bool elevated)
    {
        if (_closing || _starting || _shell is not null || GetSettings is null ||
            ShellChoice.SelectedItem is not TerminalLaunchProfile profile) return;
        var (directory, variables) = GetSettings();
        var environment = variables?.ToDictionary(pair => pair.Key, pair => pair.Value,
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        await StartLaunchAsync(() => TerminalLaunchPlanner.PlanProfile(profile, directory, environment, elevated), profile.Name);
    }

    private async Task StartLaunchAsync(Func<TerminalLaunchPlan> prepare, string label)
    {
        if (_closing || _starting || _shell is not null) return;
        _starting = true;
        _stopWhenStarted = false;
        var completion = _shellCompletion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        StartShell.IsEnabled = false;
        ShellChoice.IsEnabled = false;
        UpdateStartAvailability();
        var ownedShellCreated = false;
        try
        {
            InteractiveStatus.Text = "Checking this launch against the current runtime…";
            var plan = await Task.Run(prepare);
            if (_closing || _stopWhenStarted) return;
            if (plan.CanHandoffElevated)
            {
                InteractiveStatus.Text = "Opening an elevated terminal in a separate native window. Windows controls administrator consent.";
                var receipt = await Task.Run(() => TerminalNativeElevation.Launch(plan));
                if (!_closing)
                    InteractiveStatus.Text = receipt.Launched
                        ? "The elevated terminal launch was handed to Windows. Its separate window owns the session."
                        : $"Elevated terminal was not opened: {receipt.Outcome}.";
                return;
            }
            if (!plan.CanStartEmbedded)
                throw new InvalidOperationException(plan.BlockingReason ?? "This launch is unavailable on the current runtime.");
            if (!_ready) throw new InvalidOperationException("The terminal view is not ready. Retry terminal view, then start again.");
            lock (_outputGate)
            {
                _history.Clear();
                _pending.Clear();
            }
            await SendToViewAsync(_documentToken, "reset");
            var (columns, rows) = (_columns, _rows);
            var shell = await Task.Run(() =>
            {
                // A WSL/UNC startup directory may take time to become available.
                // Resolve the captured launch settings away from the UI thread.
                return InteractiveTerminalFactory.Start(plan.Spec!, columns, rows, AppendOutput);
            });
            ownedShellCreated = true;
            _starting = false;
            if (_closing || _stopWhenStarted)
                shell.Stop();
            else
            {
                _shell = shell;
                if ((columns, rows) != (_columns, _rows) && !_resizing)
                    _ = ResizeShellAsync(shell);
                StopShell.IsEnabled = true;
                InteractiveStatus.Text = $"{label} is running. Input goes to the selected program. F6 moves between workspace regions.";
                FocusInput();
            }
            var exitCode = await shell.Completion;
            if (!_closing)
                InteractiveStatus.Text = $"Shell exited ({exitCode}).";
        }
        catch (Exception error) when (error is Win32Exception or System.Runtime.InteropServices.COMException
            or IOException or InvalidOperationException or ArgumentException or DllNotFoundException
            or BadImageFormatException or EntryPointNotFoundException)
        {
            if (ownedShellCreated) completion.TrySetException(error);
            if (!_closing)
                InteractiveStatus.Text = $"Interactive shell unavailable. {error.Message}";
        }
        finally
        {
            _starting = false;
            _shell = null;
            if (!_closing)
            {
                UpdateStartAvailability();
                ShellChoice.IsEnabled = true;
                StopShell.IsEnabled = false;
            }
            completion.TrySetResult();
        }
    }

    private void StopShell_Click(object? sender, RoutedEventArgs e)
    {
        StopShell.IsEnabled = false;
        InteractiveStatus.Text = "Stopping shell…";
        _shell?.Stop();
    }

    private async void StageSelection_Click(object? sender, RoutedEventArgs e)
    {
        if (!_ready || _selectionRequest is not null)
            return;
        var request = _selectionRequest = Guid.NewGuid().ToString("N");
        SelectionRequestStarted?.Invoke();
        if (!await SendToViewAsync(_documentToken, "selection", request))
        {
            if (_selectionRequest == request)
            {
                _selectionRequest = null;
                InteractiveStatus.Text = "Could not read selected terminal text. Try Stage selection for chat again.";
            }
            return;
        }
        await Task.Delay(TimeSpan.FromSeconds(5));
        if (_selectionRequest == request)
        {
            _selectionRequest = null;
            InteractiveStatus.Text = "The terminal did not return selected text. Try Stage selection for chat again.";
        }
    }

    private async void ReadOutput_Click(object? sender, RoutedEventArgs e)
    {
        if (_outputReader is not null)
        {
            _outputReader.Activate();
            _outputReaderText?.Focus();
            return;
        }
        if (TopLevel.GetTopLevel(this) is not Window owner)
            return;

        var text = new TextBox
        {
            IsReadOnly = true,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            FontFamily = new FontFamily("Consolas, Menlo, monospace"),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch
        };
        AutomationProperties.SetAutomationId(text, "Terminal.OutputSnapshot");
        AutomationProperties.SetName(text, "Recent terminal output, read only");
        AutomationProperties.SetHelpText(text,
            "A snapshot of up to 16 KiB of recent terminal text. Select and copy text with standard keyboard commands. Refresh to update; this view does not accept shell commands.");
        var status = new TextBlock { Text = "Loading recent terminal output…", TextWrapping = TextWrapping.Wrap };
        AutomationProperties.SetAutomationId(status, "Terminal.OutputSnapshotStatus");
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        var refresh = new Button { Content = "Refresh output" };
        AutomationProperties.SetAutomationId(refresh, "Terminal.RefreshOutputSnapshot");
        AutomationProperties.SetName(refresh, "Refresh terminal output snapshot");
        refresh.Click += async (_, _) => await RefreshOutputSnapshotAsync();
        var close = new Button { Content = "Close", IsCancel = true };
        var actions = new WrapPanel
        {
            HorizontalAlignment = HorizontalAlignment.Right,
            ItemSpacing = 8,
            LineSpacing = 6,
            Children = { refresh, close }
        };
        var content = new Grid
        {
            Margin = new Thickness(16),
            RowDefinitions = new RowDefinitions("Auto,*,Auto,Auto"),
            RowSpacing = 10
        };
        KeyboardNavigation.SetTabNavigation(content, KeyboardNavigationMode.Cycle);
        var description = new TextBlock
        {
            Text = "Recent terminal output · read only · up to 16 KiB",
            TextWrapping = TextWrapping.Wrap
        };
        content.Children.Add(description);
        Grid.SetRow(text, 1);
        content.Children.Add(text);
        Grid.SetRow(status, 2);
        content.Children.Add(status);
        Grid.SetRow(actions, 3);
        content.Children.Add(actions);
        var dialog = new Window
        {
            Title = "Read terminal output",
            Width = Math.Clamp(owner.Bounds.Width - 40, 360, 720),
            Height = Math.Clamp(owner.Bounds.Height - 40, 280, 520),
            MinWidth = 360,
            MinHeight = 280,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            FontSize = owner.FontSize,
            Content = content
        };
        AutomationProperties.SetAutomationId(dialog, "Terminal.OutputReader");
        _outputReader = dialog;
        _outputReaderText = text;
        _outputReaderStatus = status;
        close.Click += (_, _) => dialog.Close();
        dialog.Opened += async (_, _) =>
        {
            text.Focus();
            await RefreshOutputSnapshotAsync();
        };
        try
        {
            await dialog.ShowDialog(owner);
        }
        finally
        {
            _outputReader = null;
            _outputReaderText = null;
            _outputReaderStatus = null;
            _snapshotRequest = null;
            if (!_closing && IsEffectivelyVisible)
                ReadOutputButton.Focus();
        }
    }

    private async Task RefreshOutputSnapshotAsync()
    {
        if (_outputReaderStatus is null)
            return;
        if (!_ready)
        {
            _outputReaderStatus.Text = "The terminal view is not ready. Close this dialog and select Retry terminal view, then try again.";
            return;
        }
        var request = _snapshotRequest = Guid.NewGuid().ToString("N");
        _outputReaderStatus.Text = "Refreshing recent output…";
        if (!await SendToViewAsync(_documentToken, "snapshot", request))
        {
            if (_snapshotRequest == request && _outputReaderStatus is not null)
            {
                _snapshotRequest = null;
                _outputReaderStatus.Text = "Could not read terminal output. Select Refresh output to retry.";
            }
            return;
        }
        await Task.Delay(TimeSpan.FromSeconds(5));
        if (_snapshotRequest == request && _outputReaderStatus is not null)
        {
            _snapshotRequest = null;
            _outputReaderStatus.Text = "The terminal did not return a snapshot. Select Refresh output to retry.";
        }
    }

    private void AppendOutput(string text)
    {
        lock (_outputGate)
        {
            if (_closing) return;
            AppendBounded(_history, text);
            AppendBounded(_pending, text);
        }
    }

    private static void AppendBounded(StringBuilder buffer, string text)
    {
        buffer.Append(text);
        if (buffer.Length > BufferLimit)
            buffer.Remove(0, buffer.Length - BufferLimit);
    }

    private async Task RenderOutputAsync()
    {
        if (!_ready || _rendering || _closing)
            return;
        string chunk;
        lock (_outputGate)
        {
            if (_pending.Length == 0)
                return;
            var count = Math.Min(_pending.Length, 32 * 1024);
            if (count < _pending.Length && char.IsHighSurrogate(_pending[count - 1]))
                count--;
            chunk = _pending.ToString(0, count);
            _pending.Remove(0, count);
        }
        _rendering = true;
        var token = _documentToken;
        try
        {
            if (!await SendToViewAsync(token, "write", chunk) && _documentToken == token)
            {
                lock (_outputGate)
                {
                    _pending.Insert(0, chunk);
                    if (_pending.Length > BufferLimit)
                        _pending.Remove(0, _pending.Length - BufferLimit);
                }
            }
        }
        finally
        {
            _rendering = false;
        }
    }

    private async Task<bool> SendToViewAsync(string token, string action, object? value = null)
    {
        try
        {
            await TerminalView.InvokeScript(
                $"window.terminalAction?.({JsonSerializer.Serialize(token)}, {JsonSerializer.Serialize(action)}, {JsonSerializer.Serialize(value)})");
            return true;
        }
        catch (Exception error) when (error is InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            return false;
        }
    }

    private static string ReadAsset(string name)
    {
        using var stream = typeof(InteractiveTerminalView).Assembly
            .GetManifestResourceStream($"SupraChat.TerminalAssets.{name}")
            ?? throw new InvalidOperationException($"Missing bundled terminal asset {name}.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
