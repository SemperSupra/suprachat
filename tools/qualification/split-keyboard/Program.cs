using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Platform;
using Avalonia.Styling;
using Avalonia.Threading;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Web.WebView2.Core;
using SupraChat;
using SupraChat.Core;

internal static class Program
{
    private const byte Tab = 0x09;
    private const byte Shift = 0x10;
    private const uint KeyUp = 2;
    private const uint KeyboardInput = 1;
    private const string FixtureHtml = """
        <!doctype html>
        <html lang="en"><meta http-equiv="Content-Security-Policy" content="default-src 'none'">
        <meta name="color-scheme" content="dark">
        <title>SupraChat keyboard fixture</title>
        <label>First test control <input id="first" type="text"></label>
        <label>Last test control <input id="last" type="text"></label>
        </html>
        """;
    private static Action<IClassicDesktopStyleApplicationLifetime, MainWindow>? _configureFixture;

    [STAThread]
    private static int Main(string[] args)
    {
        if (!OperatingSystem.IsWindows() ||
            Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true" ||
            Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") != "github-hosted" ||
            Environment.GetEnvironmentVariable("RUNNER_TEMP") is not { Length: > 0 } runnerTemp ||
            args.Length != 2 || !File.Exists(args[1]))
            return 4;

        using var assembly = File.OpenRead(typeof(MainWindow).Assembly.Location);
        var outcome = new Receipt
        {
            CheckoutSha = Environment.GetEnvironmentVariable("SUPRACHAT_FIXTURE_SHA"),
            ManagedAssemblySha256 = Convert.ToHexStringLower(SHA256.HashData(assembly))
        };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        IClassicDesktopStyleApplicationLifetime? fixtureDesktop = null;
        using var timeoutHandler = timeout.Token.Register(() => Dispatcher.UIThread.Post(() =>
        {
            outcome.Failure ??= "TimedOut";
            WriteReceipt(outcome, args[0]);
            fixtureDesktop?.Shutdown(1);
        }));

        try
        {
            outcome.Phase = "VerifyCleanRunner";
            if (Directory.Exists(AppState.DirectoryPath) ||
                File.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex", "auth.json")) ||
                !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("OPENAI_API_KEY")))
            {
                outcome.Failure = "RunnerHasExistingAppStateOrCredentials";
                WriteReceipt(outcome, args[0]);
                return 1;
            }

            var scratch = Path.Combine(runnerTemp, $"split-keyboard-{Guid.NewGuid():N}");
            Environment.SetEnvironmentVariable("SUPRACHAT_INITIAL_TAB", "Sessions");
            Environment.SetEnvironmentVariable("CODEX_HOME", Path.Combine(scratch, "codex"));
            outcome.Phase = "StartLoopback";
            using var server = CreateFixtureServer(out var route);
            server.StartAsync(timeout.Token).GetAwaiter().GetResult();
            var fixtureUri = new Uri(new Uri(server.Urls.Single()), route);
            _configureFixture = (desktop, window) =>
            {
                fixtureDesktop = desktop;
                outcome.Phase = "ConfigureWindow";
                var sessions = window.FindControl<WorkbenchView>("SessionsWorkbench")!;
                var toggle = sessions.FindControl<ToggleButton>("PairedChatLayout")!;
                var focusChat = sessions.FindControl<Button>("FocusPairedChat")!;
                var terminal = sessions.FindControl<TextBox>("TerminalCommandInput")!;
                var pane = sessions.FindControl<ComboBox>("PairedPaneView")!;
                var web = window.FindControl<NativeWebView>("ChatView")!;
                var blank = new Uri("about:blank");
                var adapterCreated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                web.AdapterCreated += (_, _) => adapterCreated.TrySetResult();
                web.EnvironmentRequested += (_, e) =>
                {
                    if (e is not WindowsWebView2EnvironmentRequestedEventArgs windows)
                        return;
                    windows.UserDataFolder = Path.Combine(scratch, "webview-profile");
                    windows.IsInPrivateModeEnabled = true;
                    windows.AdditionalBrowserArguments = "--disable-background-networking --proxy-server=http://127.0.0.1:9";
                };
                web.NavigationStarted += (_, e) => e.Cancel = e.Request != fixtureUri && e.Request != blank;
                var fixtureLoaded = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                web.NavigationCompleted += (_, e) =>
                {
                    if (e.Request == fixtureUri)
                        fixtureLoaded.TrySetResult(e.IsSuccess);
                };
                web.Source = blank;
                toggle.IsChecked = true;
                window.Opened += async (_, _) =>
                {
                    try
                    {
                        outcome.Phase = "WaitForAdapter";
                        await adapterCreated.Task.WaitAsync(timeout.Token);
                        outcome.Phase = "ReadBrowserHandle";
                        if (web.TryGetPlatformHandle() is not IWindowsWebView2PlatformHandle handle ||
                            handle.CoreWebView2 == IntPtr.Zero)
                        {
                            outcome.Failure = "BrowserHandleUnavailable";
                            return;
                        }

                        outcome.Phase = "ReadBrowserRuntime";
                        var core = CoreWebView2.CreateFromComICoreWebView2(handle.CoreWebView2);
                        outcome.WebViewRuntimeVersion = core.Environment.BrowserVersionString;
                        outcome.Phase = "StartLoopbackNavigation";
                        web.Navigate(fixtureUri);
                        outcome.Phase = "WaitForLoopbackNavigation";
                        if (!await fixtureLoaded.Task.WaitAsync(timeout.Token))
                        {
                            outcome.Failure = "LoopbackNavigationFailed";
                            return;
                        }

                        outcome.LoopbackPageLoaded = true;
                        outcome.Phase = "Foreground";
                        var hwnd = window.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
                        window.Activate();
                        if (!await WaitFor(() => ForegroundIs(hwnd), timeout.Token))
                        {
                            outcome.Failure = "RunnerForegroundUnavailable";
                            return;
                        }

                        foreach (var (index, layout, destination, automationId, exit) in
                            new (int, string, string, string, Control)[]
                        {
                            (0, "Split", "TerminalCommandInput", "Terminal.CommandInput", terminal),
                            (1, "ChatOnly", "PairedPaneView", "Sessions.PaneView", pane)
                        })
                        {
                            pane.SelectedIndex = index;
                            foreach (var (trial, start, backwards, expected) in new (string, string, bool, string)[]
                            {
                                ("InteriorTab", "first", false, "last"),
                                ("EdgeTab", "last", false, destination),
                                ("EdgeShiftTab", "first", true, destination)
                            })
                            {
                                outcome.Phase = $"{layout}/{trial}";
                                var isEdge = expected == destination;
                                var path = await RunTrial(focusChat, core, fixtureUri, hwnd, start, backwards,
                                    expected, isEdge ? exit : null, timeout.Token);
                                var uiaFocus = isEdge && path.DestinationObserved
                                    ? await ObserveUiaFocus(args[1], hwnd, automationId, timeout.Token)
                                    : "NotExecuted";
                                outcome.Trials.Add(new(layout, trial, start, expected, path, uiaFocus));
                                if (index == 0 && trial == "EdgeTab" && uiaFocus == "Matched")
                                    outcome.UiaWrongControl = await ObserveUiaFocus(
                                        args[1], hwnd, "Sessions.PaneView", timeout.Token);
                            }
                        }
                        outcome.Passed = outcome.Trials.Count == 6 &&
                            outcome.Trials.All(trial => trial.Path.DestinationObserved) &&
                            outcome.Trials.Count(trial => trial.UiaFocus == "Matched") == 4 &&
                            outcome.UiaWrongControl == "DestinationMismatch";
                        outcome.Phase = "Finished";
                        if (!outcome.Passed)
                            outcome.Failure = "KeyboardTrialFailed";
                    }
                    catch (Exception exception)
                    {
                        outcome.RecordException(exception);
                    }
                    finally
                    {
                        WriteReceipt(outcome, args[0]);
                        desktop.Shutdown(outcome.Passed ? 0 : 1);
                    }
                };
            };
            AppBuilder.Configure<FixtureApp>().UsePlatformDetect().StartWithClassicDesktopLifetime([]);
        }
        catch (Exception exception)
        {
            outcome.RecordException(exception);
        }

        WriteReceipt(outcome, args[0]);
        return outcome.Passed ? 0 : 1;
    }

    private static WebApplication CreateFixtureServer(out string route)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        var app = builder.Build();
        route = $"/{Guid.NewGuid():N}";
        app.MapGet(route, () => Results.Content(FixtureHtml, "text/html; charset=utf-8"));
        return app;
    }

    private static void WriteReceipt(Receipt outcome, string path) =>
        File.WriteAllText(path, JsonSerializer.Serialize(outcome, new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
        }));

    private sealed class FixtureApp : App
    {
        public override void OnFrameworkInitializationCompleted()
        {
            base.OnFrameworkInitializationCompleted();
            RequestedThemeVariant = ThemeVariant.Dark;
            if (ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime { MainWindow: MainWindow window } desktop)
                throw new InvalidOperationException();
            _configureFixture!(desktop, window);
        }
    }

    private static async Task<FocusPath> RunTrial(
        Button focusChat, CoreWebView2 core, Uri fixtureUri, IntPtr hwnd, string start, bool backwards,
        string expected, Control? exit, CancellationToken token)
    {
        if (core.Source != fixtureUri.AbsoluteUri)
            return new(false, false, 0, false, "FixtureOriginChanged");

        focusChat.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        if (!await WaitFor(() => ReadFocus(hwnd) == NativeFocus.Browser, token))
            return new(false, false, 0, false, "BrowserFocusUnobserved");

        await core.ExecuteScriptAsync($"document.getElementById('{start}').focus(); void 0").WaitAsync(token);
        if (ReadFocus(hwnd) != NativeFocus.Browser || !await HasDomFocus(core, fixtureUri, start, token))
            return new(true, false, 0, false, "DomStartFocusUnobserved");

        NativeInput[] inputs = backwards
            ? [Key(Shift), Key(Tab), Key(Tab, KeyUp), Key(Shift, KeyUp)]
            : [Key(Tab), Key(Tab, KeyUp)];
        if (ReadFocus(hwnd) != NativeFocus.Browser)
            return new(true, true, 0, false, "BrowserFocusLost");
        if (exit?.IsFocused == true)
            return new(true, true, 0, false, "ManagedDestinationAlreadyFocused");
        var inserted = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<NativeInput>());
        if (inserted != inputs.Length)
        {
            if (inserted > 0 && ForegroundIs(hwnd))
            {
                NativeInput[] releases = backwards ? [Key(Tab, KeyUp), Key(Shift, KeyUp)] : [Key(Tab, KeyUp)];
                SendInput((uint)releases.Length, releases, Marshal.SizeOf<NativeInput>());
            }
            return new(true, true, inserted, false, "NativeInputRejected");
        }

        for (var attempt = 0; attempt < 30; attempt++)
        {
            var focused = exit is null
                ? ReadFocus(hwnd) == NativeFocus.Browser && await HasDomFocus(core, fixtureUri, expected, token)
                : ReadFocus(hwnd) == NativeFocus.Host && exit.IsFocused;
            if (focused)
                return new(true, true, inserted, true, null);
            await Task.Delay(100, token);
        }

        return new(true, true, inserted, false, "DestinationFocusUnobserved");
    }

    private static async Task<bool> HasDomFocus(CoreWebView2 core, Uri fixtureUri, string id, CancellationToken token) =>
        core.Source == fixtureUri.AbsoluteUri &&
        await core.ExecuteScriptAsync($"document.hasFocus() && document.activeElement?.id === '{id}'").WaitAsync(token) == "true";

    private static async Task<string> ObserveUiaFocus(string script, IntPtr hwnd, string automationId,
        CancellationToken token)
    {
        var start = new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"),
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var argument in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-Mta", "-ExecutionPolicy", "Bypass",
                     "-File", script, "-WindowHandle", hwnd.ToInt64().ToString(System.Globalization.CultureInfo.InvariantCulture),
                     "-ExpectedProcessId", Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                     "-ExpectedAutomationId", automationId })
            start.ArgumentList.Add(argument);

        using var observer = Process.Start(start) ?? throw new InvalidOperationException("UIA_OBSERVER_NOT_STARTED");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            await observer.WaitForExitAsync(deadline.Token);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return "ObserverTimeout";
        }
        finally
        {
            if (!observer.HasExited)
            {
                try { observer.Kill(); }
                catch (InvalidOperationException) when (observer.HasExited) { }
            }
        }
        return observer.ExitCode switch
        {
            0 => "Matched",
            2 => "DestinationMismatch",
            _ => "ObserverFailed"
        };
    }

    private static NativeInput Key(ushort virtualKey, uint flags = 0) => new()
    {
        Type = KeyboardInput,
        Data = new() { Keyboard = new() { VirtualKey = virtualKey, Flags = flags } }
    };

    private static async Task<bool> WaitFor(Func<bool> ready, CancellationToken token, int attempts = 30)
    {
        for (var index = 0; index < attempts; index++)
        {
            if (ready())
                return true;
            await Task.Delay(100, token);
        }
        return false;
    }

    private static bool ForegroundIs(IntPtr hwnd) => hwnd != IntPtr.Zero && GetForegroundWindow() == hwnd;

    private static NativeFocus ReadFocus(IntPtr hwnd)
    {
        var info = new GuiThreadInfo { Size = Marshal.SizeOf<GuiThreadInfo>() };
        if (!ForegroundIs(hwnd) || !GetGUIThreadInfo(0, ref info) || info.Focus == IntPtr.Zero ||
            GetAncestor(info.Focus, 2) != hwnd)
            return NativeFocus.Unobserved;

        var name = new StringBuilder(160);
        var focus = info.Focus;
        for (var index = 0; index < 10 && focus != IntPtr.Zero; index++)
        {
            name.Clear();
            GetClassName(focus, name, name.Capacity);
            if (name.ToString().StartsWith("Chrome_", StringComparison.Ordinal))
                return NativeFocus.Browser;
            if (focus == hwnd)
                return NativeFocus.Host;
            focus = GetAncestor(focus, 1);
        }
        return NativeFocus.Unobserved;
    }

    private enum NativeFocus { Unobserved, Browser, Host }

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool GetGUIThreadInfo(uint threadId, ref GuiThreadInfo info);

    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr hwnd, uint flag);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hwnd, StringBuilder value, int capacity);

    [DllImport("user32.dll")]
    private static extern uint SendInput(uint count, [In] NativeInput[] inputs, int inputSize);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeInput
    {
        public uint Type;
        public InputData Data;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputData
    {
        [FieldOffset(0)] public KeyboardData Keyboard;
        [FieldOffset(0)] public MouseData Mouse;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KeyboardData
    {
        public ushort VirtualKey, Scan;
        public uint Flags, Time;
        public UIntPtr ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseData
    {
        public int X, Y;
        public uint Button, Flags, Time;
        public UIntPtr ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct GuiThreadInfo
    {
        public int Size, Flags;
        public IntPtr Active, Focus, Capture, MenuOwner, MoveSize, Caret;
        public int CaretLeft, CaretTop, CaretRight, CaretBottom;
    }

    private sealed record FocusPath(bool NativeBrowserFocused, bool DomStartFocused, uint InputRecordsAccepted,
        bool DestinationObserved, string? Failure);

    private sealed record Trial(string Layout, string Gesture, string StartElement, string ExpectedDestination,
        FocusPath Path, string UiaFocus);

    private sealed class Receipt
    {
        public string Schema { get; } = "suprachat-windows-split-keyboard/v3";
        public string Phase { get; set; } = "Startup";
        public string? CheckoutSha { get; set; }
        public string? ManagedAssemblySha256 { get; set; }
        public string? WebViewRuntimeVersion { get; set; }
        public bool LoopbackPageLoaded { get; set; }
        public string UiaWrongControl { get; set; } = "NotExecuted";
        public List<Trial> Trials { get; } = [];
        public bool Passed { get; set; }
        public string? Failure { get; set; }
        public int? FailureHResult { get; set; }
        public string? FailureMember { get; set; }

        public void RecordException(Exception exception)
        {
            if (Failure is not null) return;
            Failure = exception.GetType().Name;
            FailureHResult = exception.HResult;
            FailureMember = exception.TargetSite?.DeclaringType?.FullName + "." + exception.TargetSite?.Name;
            Passed = false;
        }
    }
}
