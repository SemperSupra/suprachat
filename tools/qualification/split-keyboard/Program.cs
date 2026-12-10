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
using Avalonia.Threading;
using SupraChat;

internal static class Program
{
    private const byte Tab = 0x09;
    private const byte Shift = 0x10;
    private const uint KeyUp = 2;
    private const uint KeyboardInput = 1;
    private const string FixtureHtml = """
        <!doctype html>
        <html lang="en"><meta http-equiv="Content-Security-Policy" content="default-src 'none'">
        <title>SupraChat keyboard fixture</title>
        <label>First test control <input type="text"></label>
        <label>Last test control <input type="text"></label>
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
            args.Length != 1)
            return 4;

        using var assembly = File.OpenRead(typeof(MainWindow).Assembly.Location);
        var outcome = new Receipt
        {
            CheckoutSha = Environment.GetEnvironmentVariable("GITHUB_SHA"),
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
            Environment.SetEnvironmentVariable("SUPRACHAT_INITIAL_TAB", "Sessions");
            _configureFixture = (desktop, window) =>
            {
                fixtureDesktop = desktop;
                outcome.Phase = "ConfigureWindow";
                var sessions = window.FindControl<WorkbenchView>("SessionsWorkbench")!;
                var toggle = sessions.FindControl<ToggleButton>("PairedChatLayout")!;
                var focusChat = sessions.FindControl<Button>("FocusPairedChat")!;
                var terminal = sessions.FindControl<TextBox>("TerminalCommandInput")!;
                var web = window.FindControl<NativeWebView>("ChatView")!;
                var fixturePath = Path.Combine(runnerTemp, $"split-keyboard-{Guid.NewGuid():N}.html");
                File.WriteAllText(fixturePath, FixtureHtml, Encoding.UTF8);
                var fixtureUri = new Uri(fixturePath);
                web.Source = fixtureUri;
                web.EnvironmentRequested += (_, e) =>
                {
                    if (e is not WindowsWebView2EnvironmentRequestedEventArgs windows)
                        return;
                    windows.UserDataFolder = Path.Combine(runnerTemp, $"split-keyboard-profile-{Guid.NewGuid():N}");
                    windows.IsInPrivateModeEnabled = true;
                };
                web.NavigationStarted += (_, e) => e.Cancel = e.Request != fixtureUri;
                var fixtureLoaded = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                web.NavigationCompleted += (_, e) =>
                {
                    if (e.Request == fixtureUri)
                        fixtureLoaded.TrySetResult(e.IsSuccess);
                };
                toggle.IsChecked = true;
                window.Opened += async (_, _) =>
                {
                    try
                    {
                        outcome.Phase = "OfflineNavigation";
                        if (!await fixtureLoaded.Task.WaitAsync(timeout.Token))
                        {
                            outcome.Failure = "OfflineNavigationFailed";
                            return;
                        }

                        outcome.OfflinePageLoaded = true;
                        outcome.Phase = "Foreground";
                        var hwnd = window.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
                        window.Activate();
                        if (!await WaitFor(() => ForegroundIs(hwnd), timeout.Token))
                        {
                            outcome.Failure = "RunnerForegroundUnavailable";
                            return;
                        }

                        outcome.Phase = "Tab";
                        outcome.Tab = await TabToTerminal(focusChat, terminal, hwnd, false, timeout.Token);
                        outcome.Phase = "ShiftTab";
                        outcome.ShiftTab = await TabToTerminal(focusChat, terminal, hwnd, true, timeout.Token);
                        outcome.Passed = outcome.Tab.ReachedTerminal && outcome.ShiftTab.ReachedTerminal;
                        outcome.Phase = "Finished";
                        if (!outcome.Passed)
                            outcome.Failure = "NativeFocusReturnUnobserved";
                    }
                    catch (Exception exception)
                    {
                        outcome.Failure ??= exception.GetType().Name;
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
            outcome.Failure = exception.GetType().Name;
        }

        WriteReceipt(outcome, args[0]);
        return outcome.Passed ? 0 : 1;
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
            if (ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime { MainWindow: MainWindow window } desktop)
                throw new InvalidOperationException();
            _configureFixture!(desktop, window);
        }
    }

    private static async Task<FocusPath> TabToTerminal(
        Button focusChat, TextBox terminal, IntPtr hwnd, bool backwards, CancellationToken token)
    {
        focusChat.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        if (!await WaitFor(() => ReadFocus(hwnd) == NativeFocus.Browser, token))
            return new(false, false, 0, "BrowserFocusUnobserved");

        NativeInput[] inputs = backwards
            ? [Key(Shift), Key(Tab), Key(Tab, KeyUp), Key(Shift, KeyUp)]
            : [Key(Tab), Key(Tab, KeyUp)];
        for (var index = 1; index <= 6; index++)
        {
            if (!ForegroundIs(hwnd))
                return new(true, false, index - 1, "RunnerForegroundLost");
            var inserted = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<NativeInput>());
            if (inserted != inputs.Length)
            {
                if (backwards && inserted > 0)
                    SendInput(2, [Key(Tab, KeyUp), Key(Shift, KeyUp)], Marshal.SizeOf<NativeInput>());
                else if (inserted > 0)
                    SendInput(1, [Key(Tab, KeyUp)], Marshal.SizeOf<NativeInput>());
                return new(true, false, index - 1, "NativeInputRejected");
            }

            if (await WaitFor(() => terminal.IsFocused && ReadFocus(hwnd) == NativeFocus.Host, token, 3))
                return new(true, true, index, null);
        }

        return new(true, false, 6, "TerminalFocusUnobserved");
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

    private sealed record FocusPath(bool StartedInBrowser, bool ReachedTerminal, int KeysSent, string? Failure);

    private sealed class Receipt
    {
        public string Schema { get; } = "suprachat-windows-split-keyboard/v1";
        public string Phase { get; set; } = "Startup";
        public string? CheckoutSha { get; set; }
        public string? ManagedAssemblySha256 { get; set; }
        public bool OfflinePageLoaded { get; set; }
        public FocusPath? Tab { get; set; }
        public FocusPath? ShiftTab { get; set; }
        public bool Passed { get; set; }
        public string? Failure { get; set; }
    }
}
