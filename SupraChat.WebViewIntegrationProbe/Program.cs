using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Platform;
using Microsoft.Web.WebView2.Core;
using SupraChat.Core;

namespace SupraChat.WebViewIntegrationProbe;

internal sealed class UserScriptsCapabilityDiagnostic
{
    public bool Sampled { get; set; }
    public bool SampleComplete { get; set; }
    public string NamespaceType { get; set; } = "unobserved";
    public bool NamespaceAccessThrew { get; set; }
    public bool GetScriptsMethodAvailable { get; set; }
    public bool GetScriptsAttempted { get; set; }
    public bool GetScriptsCompleted { get; set; }
    public bool GetScriptsSucceeded { get; set; }
    public int? BootstrapRegistrationCount { get; set; }
    public bool PermissionNoteObserved { get; set; }
    public bool LegacyPermissionNoteObserved { get; set; }
    public string ApiErrorKind { get; set; } = "none";
    public string? CaptureFailureKind { get; set; }
}

internal sealed class CanaryMarkerDiagnostic
{
    public bool Sampled { get; set; }
    public bool AttributePresent { get; set; }
    public bool WithinSizeBound { get; set; }
    public bool JsonParsed { get; set; }
    public bool SchemaMatches { get; set; }
    public bool ContentScriptObserved { get; set; }
    public bool GmStorageReadback { get; set; }
    public bool SyntheticOnly { get; set; }
    public bool CounterIsSafeInteger { get; set; }
    public bool ExpectedCounter { get; set; }
    public string? CaptureFailureKind { get; set; }
}

internal sealed class ProbeReceipt
{
    public string Schema { get; } = "suprachat-native-browser-integration/v1";
    public string Phase { get; set; } = "startup";
    public string Classification { get; set; } = "UNQUALIFIED";
    public bool Passed { get; set; }
    public bool PublicEnvironmentCreated { get; set; }
    public bool ExtensionsOptionEnabled { get; set; }
    public bool NativeHandleObserved { get; set; }
    public bool ArchivePinVerified { get; set; }
    public bool ManifestVerified { get; set; }
    public bool ExtensionInventoryVerified { get; set; }
    public bool DashboardObserved { get; set; }
    public bool CanaryCreatedThroughUpstreamUi { get; set; }
    public UserScriptsCapabilityDiagnostic UserScriptsCapability { get; set; } = new();
    public CanaryMarkerDiagnostic FirstCanaryMarker { get; set; } = new();
    public bool ContentScriptObserved { get; set; }
    public bool GmStorageReadback { get; set; }
    public bool GmPersistenceObserved { get; set; }
    public bool NonmatchingRouteExcluded { get; set; }
    public bool DisabledScriptExcluded { get; set; }
    public bool ReenabledScriptObserved { get; set; }
    public bool ScriptDeletedThroughUpstreamUi { get; set; }
    public bool DeletedScriptExcluded { get; set; }
    public bool BrowserProcessExitObserved { get; set; }
    public bool OwnedFilesRemoved { get; set; }
    public bool McpQualified { get; } = false;
    public bool AuthenticatedProviderUsed { get; } = false;
    public bool ProductionAdmitted { get; } = false;
    public bool RawPayloadExported { get; } = false;
    public string Evidence { get; } = "DISPOSABLE_PROFILE_AND_LOOPBACK_ONLY";
    public string ExtensionVersion { get; } = WindowsBrowserExtensions.Version;
    public string ExtensionArchiveSha256 { get; } = WindowsBrowserExtensions.ArchiveSha256;
    public string WebView2Sdk { get; } = "1.0.4258.31";
    public string AvaloniaVersion { get; } = "12.1.5";
    public string RuntimeVersion { get; set; } = "unobserved";
    public string? FailureType { get; set; }
    public int? FailureHResult { get; set; }
    public string? FailurePhase { get; set; }
    public string? CleanupFailureType { get; set; }
}

internal static class Program
{
    internal static string Archive = "";
    internal static string ReceiptPath = "";
    internal static ProbeReceipt Receipt { get; } = new();
    internal static int ExitCode = 1;
    private static readonly object Gate = new();
    private static bool _written;

    [STAThread]
    public static int Main(string[] args)
    {
        if (!OperatingSystem.IsWindows() || args is not ["--archive", var archive, "--receipt", var receipt] ||
            !Path.IsPathFullyQualified(archive) || !Path.IsPathFullyQualified(receipt) || File.Exists(receipt)) return 64;
        Archive = Path.GetFullPath(archive);
        ReceiptPath = Path.GetFullPath(receipt);
        if (new[] { "WEBVIEW2_USER_DATA_FOLDER", "WEBVIEW2_BROWSER_EXECUTABLE_FOLDER", "WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS",
                "WEBVIEW2_PIPE_FOR_SCRIPT_DEBUGGER", "WEBVIEW2_WAIT_FOR_SCRIPT_DEBUGGER" }
            .Any(name => !string.IsNullOrEmpty(Environment.GetEnvironmentVariable(name))))
        {
            Receipt.Classification = "ENVIRONMENT_OVERRIDE_REFUSED";
            WriteReceipt();
            return 64;
        }
        using var watchdog = new CancellationTokenSource();
        _ = Task.Delay(TimeSpan.FromSeconds(90), watchdog.Token).ContinueWith(task =>
        {
            if (task.IsCanceled) return;
            Receipt.Classification = "WATCHDOG_TIMEOUT";
            Receipt.Passed = false;
            WriteReceipt();
            Environment.Exit(1);
        }, TaskScheduler.Default);
        try { AppBuilder.Configure<ProbeApp>().UsePlatformDetect().StartWithClassicDesktopLifetime(args); }
        catch (Exception error) { Fail(error); WriteReceipt(); }
        finally { watchdog.Cancel(); }
        return ExitCode;
    }

    internal static void Phase(string phase)
    {
        Receipt.Phase = phase;
        Console.WriteLine("NATIVE_BROWSER_PHASE " + phase);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(ReceiptPath)!);
            File.WriteAllText(Path.ChangeExtension(ReceiptPath, ".phase.txt"), phase);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    internal static void Fail(Exception error)
    {
        Receipt.Classification = "FAILED_OR_ENVIRONMENT_UNQUALIFIED";
        Receipt.Passed = false;
        if (Receipt.FailureType is null)
        {
            Receipt.FailureType = error.GetType().Name;
            Receipt.FailureHResult = error.HResult;
            Receipt.FailurePhase = Receipt.Phase;
        }
        else Receipt.CleanupFailureType = error.GetType().Name;
        Console.WriteLine($"NATIVE_BROWSER_FAILURE phase={Receipt.Phase} type={error.GetType().Name} hresult={error.HResult}");
        ExitCode = 1;
    }

    internal static void WriteReceipt()
    {
        lock (Gate)
        {
            if (_written) return;
            Directory.CreateDirectory(Path.GetDirectoryName(ReceiptPath)!);
            using var file = new FileStream(ReceiptPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
            JsonSerializer.Serialize(file, Receipt, new JsonSerializerOptions { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower });
            _written = true;
        }
    }
}

internal sealed class ProbeApp : Application
{
    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var window = new Window { Title = "SupraChat isolated native browser fixture", Width = 1000, Height = 760 };
            desktop.MainWindow = window;
            window.Opened += async (_, _) => await RunAsync(desktop, window);
        }
        base.OnFrameworkInitializationCompleted();
    }

    private static async Task RunAsync(IClassicDesktopStyleApplicationLifetime desktop, Window window)
    {
        var state = Program.Receipt;
        var root = Path.Combine(Path.GetTempPath(), "SupraChat-Native-Browser-" + Guid.NewGuid().ToString("N"));
        WindowsBrowserEnvironment? environment = null;
        CoreWebView2Environment? nativeEnvironment = null;
        CoreWebView2? core = null;
        var browserExited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var created = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var destroyed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var view = new NativeWebView();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(70));
        using var fixture = new LoopbackFixture();
        var token = timeout.Token;
        var completedChecks = false;
        view.EnvironmentRequested += async (_, request) =>
        {
            using var deferral = request.GetDeferral();
            try
            {
                if (request is not WindowsWebView2EnvironmentRequestedEventArgs windows)
                    throw new InvalidOperationException("The fixture requires the Windows WebView2 adapter.");
                Program.Phase("create-public-com-environment");
                environment = await WindowsBrowserEnvironment.CreateAsync(Path.Combine(root, "profile"), true, token);
                state.PublicEnvironmentCreated = environment.NativePointer != IntPtr.Zero;
                state.ExtensionsOptionEnabled = environment.ExtensionsEnabled;
                windows.ExplicitEnvironment = environment.NativePointer;
                windows.ProfileName = "SupraChatNativeFixture";
                windows.IsInPrivateModeEnabled = false;
                windows.EnableDevTools = false;
                Program.Phase("public-environment-deferral-complete");
            }
            catch (Exception error) { created.TrySetException(error); }
        };
        view.AdapterCreated += (_, _) => { Program.Phase("native-adapter-created"); created.TrySetResult(); };
        view.AdapterDestroyed += (_, _) => destroyed.TrySetResult();
        try
        {
            Program.Phase("verify-pinned-upstream-package");
            var prepared = await WindowsBrowserExtensions.PreparePinnedAsync(Program.Archive, Path.Combine(root, "extensions"), token);
            state.ArchivePinVerified = state.ManifestVerified = true;
            window.Content = view;
            await created.Task.WaitAsync(token);
            if (view.TryGetPlatformHandle() is not IWindowsWebView2PlatformHandle handle || handle.CoreWebView2 == IntPtr.Zero)
                throw new InvalidOperationException("No public WebView2 platform handle was observed.");
            state.NativeHandleObserved = true;
            core = CoreWebView2.CreateFromComICoreWebView2(handle.CoreWebView2);
            nativeEnvironment = core.Environment;
            nativeEnvironment.BrowserProcessExited += (_, _) => browserExited.TrySetResult();
            state.RuntimeVersion = nativeEnvironment.BrowserVersionString;
            string? extensionId = null;
            core.NavigationStarting += (_, args) =>
            {
                if (!Uri.TryCreate(args.Uri, UriKind.Absolute, out var uri) ||
                    !(args.Uri == "about:blank" || uri.Scheme == "chrome-extension" && uri.Host == extensionId ||
                      uri.Scheme == "http" && uri.Host == "127.0.0.1" && uri.Port == fixture.Port)) args.Cancel = true;
            };
            core.NewWindowRequested += (_, args) => args.Handled = true;

            Program.Phase("register-pinned-extension");
            var registered = await WindowsBrowserExtensions.InstallAsync(handle.CoreWebView2, prepared, token);
            if (!registered.InventoryVerified || !registered.Enabled) throw new InvalidOperationException("The pinned extension was not observed enabled.");
            state.ExtensionInventoryVerified = true;
            extensionId = registered.ExtensionId;
            var dashboard = WindowsBrowserExtensions.DashboardUri(extensionId);
            await DashboardAsync(core, dashboard, token);
            state.DashboardObserved = true;
            Program.Phase("upstream-dashboard-observed");
            await ObserveUserScriptsCapabilityAsync(core, state, token);

            var assembly = Assembly.GetExecutingAssembly();
            var resource = assembly.GetManifestResourceNames().Single(name => name.EndsWith("suprachat-vm-canary.user.js", StringComparison.Ordinal));
            using var scriptReader = new StreamReader(assembly.GetManifestResourceStream(resource)!);
            var canary = (await scriptReader.ReadToEndAsync(token)).Replace("\r\n", "\n", StringComparison.Ordinal);
            var encodedCanary = JsonSerializer.Serialize(canary);
            Program.Phase("open-upstream-script-editor");
            await core.ExecuteScriptAsync("location.hash = '#scripts/_new'").WaitAsync(token);
            await WaitTrueAsync(core, "document.querySelectorAll('.edit .CodeMirror').length === 1 && !!document.querySelector('.edit .CodeMirror').CodeMirror", token);
            var replaced = await core.ExecuteScriptAsync("(() => {const cm=document.querySelector('.edit .CodeMirror').CodeMirror;" +
                "cm.replaceRange(" + encodedCanary + ",{line:0,ch:0},{line:1e99,ch:0},'paste');return cm.getValue()===" + encodedCanary + ";})()").WaitAsync(token);
            if (replaced != "true") throw new InvalidOperationException("The upstream editor did not accept the canary text.");
            Program.Phase("save-canary-through-upstream-editor");
            const string SaveButton = "[...document.querySelectorAll('.edit-header button')].filter(b => b.textContent.trim() === chrome.i18n.getMessage('buttonSave'))";
            await WaitTrueAsync(core, "(() => {const b=" + SaveButton + ";return b.length===1&&!b[0].disabled;})()", token);
            await core.ExecuteScriptAsync("(" + SaveButton + ")[0].click()").WaitAsync(token);
            await WaitTrueAsync(core, "(() => {const b=" + SaveButton + ";return /^#scripts\\/[1-9][0-9]*$/.test(location.hash) && b.length===1 && b[0].disabled && !document.querySelector('.edit .fatal') && document.querySelector('.edit .CodeMirror').CodeMirror.getValue()===" + encodedCanary + ";})()", token);
            var hash = JsonSerializer.Deserialize<string>(await core.ExecuteScriptAsync("location.hash").WaitAsync(token))!;
            var scriptId = Regex.Match(hash, "[1-9][0-9]*$").Value;
            if (scriptId.Length == 0) throw new InvalidOperationException("The upstream editor did not return a saved script identity.");
            state.CanaryCreatedThroughUpstreamUi = true;
            Program.Phase("canary-created-through-upstream-ui");

            await NavigateAsync(core, fixture.Uri("/suprachat-vm-fixture/first"), token);
            try { await CanaryAsync(core, 1, token); }
            catch (TimeoutException)
            {
                await ObserveCanaryMarkerAsync(core, state, token);
                throw;
            }
            state.ContentScriptObserved = state.GmStorageReadback = true;
            Program.Phase("actual-content-injection-and-gm-readback");
            await NavigateAsync(core, fixture.Uri("/suprachat-vm-fixture/second"), token);
            await CanaryAsync(core, 2, token);
            state.GmPersistenceObserved = true;
            Program.Phase("gm-state-persisted-across-documents");
            Program.Phase("observe-nonmatching-route");
            await NavigateAsync(core, fixture.Uri("/unmatched"), token);
            await RequireAbsentAsync(core, token);
            state.NonmatchingRouteExcluded = true;

            Program.Phase("disable-owned-script-through-upstream-ui");
            await DashboardAsync(core, dashboard, token);
            await ScriptRowAsync(core, scriptId, "scripts", expectedDisabled: false, token);
            await ClickOwnedRowAsync(core, scriptId, "scripts", "space", token);
            await ScriptRowAsync(core, scriptId, "scripts", expectedDisabled: true, token);
            await NavigateAsync(core, fixture.Uri("/suprachat-vm-fixture/disabled"), token);
            await RequireAbsentAsync(core, token);
            state.DisabledScriptExcluded = true;
            Program.Phase("disabled-script-not-injected");

            Program.Phase("reenable-owned-script-through-upstream-ui");
            await DashboardAsync(core, dashboard, token);
            await ScriptRowAsync(core, scriptId, "scripts", expectedDisabled: true, token);
            await ClickOwnedRowAsync(core, scriptId, "scripts", "space", token);
            await ScriptRowAsync(core, scriptId, "scripts", expectedDisabled: false, token);
            await NavigateAsync(core, fixture.Uri("/suprachat-vm-fixture/reenabled"), token);
            await CanaryAsync(core, 3, token);
            state.ReenabledScriptObserved = true;

            Program.Phase("delete-owned-script-through-upstream-ui");
            await DashboardAsync(core, dashboard, token);
            await ScriptRowAsync(core, scriptId, "scripts", expectedDisabled: false, token);
            await ClickOwnedRowAsync(core, scriptId, "scripts", "x", token);
            await core.ExecuteScriptAsync("location.hash='#recycleBin'").WaitAsync(token);
            await WaitTrueAsync(core, "(() => {const row=" + RowExpression(scriptId, "recycleBin") + ";return !!row&&row.classList.contains('removed');})()", token);
            await ClickOwnedRowAsync(core, scriptId, "recycleBin", "x", token);
            await WaitTrueAsync(core, "(" + RowsExpression(scriptId, "recycleBin") + ").length===0", token);
            state.ScriptDeletedThroughUpstreamUi = true;
            await NavigateAsync(core, fixture.Uri("/suprachat-vm-fixture/deleted"), token);
            await RequireAbsentAsync(core, token);
            state.DeletedScriptExcluded = true;
            await DashboardAsync(core, dashboard, token);
            await core.ExecuteScriptAsync("location.hash='#recycleBin'").WaitAsync(token);
            await WaitTrueAsync(core, "!!document.querySelector('.tab-installed') && (" + RowsExpression(scriptId, "recycleBin") + ").length===0", token);
            Program.Phase("upstream-delete-and-fresh-document-absence-observed");
            completedChecks = true;
        }
        catch (Exception error) { Program.Fail(error); }
        finally
        {
            try
            {
                Program.Phase("close-owned-browser");
                window.Content = null;
                if (state.NativeHandleObserved)
                {
                    await destroyed.Task.WaitAsync(TimeSpan.FromSeconds(10));
                    environment?.Dispose();
                    environment = null;
                    await browserExited.Task.WaitAsync(TimeSpan.FromSeconds(10));
                    state.BrowserProcessExitObserved = true;
                }
                environment?.Dispose();
                if (Directory.Exists(root))
                {
                    foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
                        File.SetAttributes(file, FileAttributes.Normal);
                    Directory.Delete(root, recursive: true);
                }
                state.OwnedFilesRemoved = !Directory.Exists(root);
                if (completedChecks && state.BrowserProcessExitObserved && state.OwnedFilesRemoved)
                {
                    state.Passed = true;
                    state.Classification = "QUALIFIED_DISPOSABLE_NATIVE_VM_CANARY";
                    Program.ExitCode = 0;
                    Program.Phase("native-vm-canary-and-cleanup-complete");
                }
            }
            catch (Exception error) { Program.Fail(error); }
            finally
            {
                GC.KeepAlive(core);
                GC.KeepAlive(nativeEnvironment);
                Program.WriteReceipt();
                Console.WriteLine(state.Passed ? "NATIVE_BROWSER_CANARY_PASS mcp_qualified=false production_admitted=false" : "NATIVE_BROWSER_CANARY_FAILED");
                desktop.Shutdown(Program.ExitCode);
            }
        }
    }

    private static async Task DashboardAsync(CoreWebView2 core, Uri dashboard, CancellationToken token)
    {
        await NavigateAsync(core, dashboard, token);
        await WaitTrueAsync(core, "!!document.querySelector('.tab-installed') && typeof chrome?.i18n?.getMessage==='function'", token);
    }

    private static async Task NavigateAsync(CoreWebView2 core, Uri uri, CancellationToken token)
    {
        var navigated = new TaskCompletionSource<CoreWebView2NavigationCompletedEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Complete(object? sender, CoreWebView2NavigationCompletedEventArgs args) => navigated.TrySetResult(args);
        core.NavigationCompleted += Complete;
        try
        {
            core.Navigate(uri.AbsoluteUri);
            var result = await navigated.Task.WaitAsync(TimeSpan.FromSeconds(15), token);
            if (!result.IsSuccess || !Uri.TryCreate(core.Source, UriKind.Absolute, out var observed) ||
                observed.GetLeftPart(UriPartial.Path) != uri.GetLeftPart(UriPartial.Path))
                throw new InvalidOperationException("The owned fixture navigation did not succeed at its intended destination.");
        }
        finally { core.NavigationCompleted -= Complete; }
    }

    private static async Task WaitTrueAsync(CoreWebView2 core, string predicate, CancellationToken token)
    {
        var end = DateTime.UtcNow.AddSeconds(12);
        while (DateTime.UtcNow < end)
        {
            if (await core.ExecuteScriptAsync(predicate).WaitAsync(token) == "true") return;
            await Task.Delay(100, token);
        }
        throw new TimeoutException("The expected owned fixture state was not observed.");
    }

    // Public extension API observation only: no permission changes, registration, or VM storage access.
    // WebView2 ExecuteScriptAsync does not await a JavaScript Promise, so retain a small result on
    // this disposable dashboard document and poll it within a separate two-second diagnostic bound.
    private static async Task ObserveUserScriptsCapabilityAsync(CoreWebView2 core, ProbeReceipt state, CancellationToken token)
    {
        const string start = """
            (() => {
              const d = { Sampled: true, SampleComplete: false, NamespaceType: 'unobserved', NamespaceAccessThrew: false,
                GetScriptsMethodAvailable: false, GetScriptsAttempted: false, GetScriptsCompleted: false, GetScriptsSucceeded: false,
                BootstrapRegistrationCount: null, PermissionNoteObserved: false,
                LegacyPermissionNoteObserved: false, ApiErrorKind: 'none' };
              globalThis.__supraChatNativeUserScriptsDiagnostic = d;
              const errorKind = e => ['Error','TypeError','ReferenceError','DOMException','SecurityError','NotSupportedError']
                .includes(e?.name) ? e.name : 'Other';
              const noteObserved = key => {
                const text = globalThis.chrome?.i18n?.getMessage(key);
                return !!text && [...document.querySelectorAll('aside a')].some(a => a.textContent.trim() === text);
              };
              d.PermissionNoteObserved = noteObserved('userScriptsPermissionNote');
              d.LegacyPermissionNoteObserved = noteObserved('userScriptsPermissionNoteOld');
              let api;
              try {
                api = globalThis.chrome?.userScripts;
                const kind = typeof api;
                d.NamespaceType = ['undefined','object','function'].includes(kind) ? kind : 'other';
              } catch (e) {
                d.NamespaceAccessThrew = true;
                d.ApiErrorKind = errorKind(e);
                d.SampleComplete = true;
                return true;
              }
              try {
                d.GetScriptsMethodAvailable = typeof api?.getScripts === 'function';
                if (!d.GetScriptsMethodAvailable) { d.SampleComplete = true; return true; }
                d.GetScriptsAttempted = true;
                Promise.resolve(api.getScripts({ ids: ['1001'] })).then(scripts => {
                  if (Array.isArray(scripts)) {
                    d.GetScriptsSucceeded = true;
                    d.BootstrapRegistrationCount = scripts.length;
                  } else d.ApiErrorKind = 'InvalidResponse';
                }, e => { d.ApiErrorKind = errorKind(e); }).finally(() => {
                  d.PermissionNoteObserved = noteObserved('userScriptsPermissionNote');
                  d.LegacyPermissionNoteObserved = noteObserved('userScriptsPermissionNoteOld');
                  d.GetScriptsCompleted = true;
                  d.SampleComplete = true;
                });
              } catch (e) {
                d.ApiErrorKind = errorKind(e);
                d.GetScriptsCompleted = d.GetScriptsAttempted;
                d.SampleComplete = true;
              }
              return true;
            })()
            """;
        using var bound = CancellationTokenSource.CreateLinkedTokenSource(token);
        bound.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            await core.ExecuteScriptAsync(start).WaitAsync(bound.Token);
            while (true)
            {
                var json = await core.ExecuteScriptAsync("globalThis.__supraChatNativeUserScriptsDiagnostic").WaitAsync(bound.Token);
                if (json.Length > 4096) throw new JsonException("Diagnostic response exceeds its fixed bound.");
                state.UserScriptsCapability = JsonSerializer.Deserialize<UserScriptsCapabilityDiagnostic>(json)
                    ?? throw new JsonException("Diagnostic response is absent.");
                if (state.UserScriptsCapability.SampleComplete) break;
                await Task.Delay(100, bound.Token);
            }
        }
        catch (Exception error) { state.UserScriptsCapability.CaptureFailureKind = DiagnosticFailureKind(error); }
        Console.WriteLine("NATIVE_BROWSER_USER_SCRIPTS_CAPABILITY " + JsonSerializer.Serialize(state.UserScriptsCapability));
    }

    private static async Task ObserveCanaryMarkerAsync(CoreWebView2 core, ProbeReceipt state, CancellationToken token)
    {
        const string inspect = """
            (() => {
              const d = { Sampled: true, AttributePresent: false, WithinSizeBound: false, JsonParsed: false,
                SchemaMatches: false, ContentScriptObserved: false, GmStorageReadback: false,
                SyntheticOnly: false, CounterIsSafeInteger: false, ExpectedCounter: false };
              const text = document.documentElement?.getAttribute('data-suprachat-vm-canary');
              d.AttributePresent = typeof text === 'string';
              if (!d.AttributePresent || text.length > 4096) return d;
              d.WithinSizeBound = true;
              try {
                const r = JSON.parse(text);
                d.JsonParsed = true;
                d.SchemaMatches = r?.schema === 'suprachat-vm-canary/v1';
                d.ContentScriptObserved = r?.contentScriptObserved === true;
                d.GmStorageReadback = r?.gmStorageReadback === true;
                d.SyntheticOnly = r?.syntheticOnly === true;
                d.CounterIsSafeInteger = Number.isSafeInteger(r?.counter);
                d.ExpectedCounter = r?.counter === 1;
              } catch { }
              return d;
            })()
            """;
        using var bound = CancellationTokenSource.CreateLinkedTokenSource(token);
        bound.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            var json = await core.ExecuteScriptAsync(inspect).WaitAsync(bound.Token);
            if (json.Length > 4096) throw new JsonException("Diagnostic response exceeds its fixed bound.");
            state.FirstCanaryMarker = JsonSerializer.Deserialize<CanaryMarkerDiagnostic>(json)
                ?? throw new JsonException("Diagnostic response is absent.");
        }
        catch (Exception error) { state.FirstCanaryMarker.CaptureFailureKind = DiagnosticFailureKind(error); }
        Console.WriteLine("NATIVE_BROWSER_FIRST_CANARY_MARKER " + JsonSerializer.Serialize(state.FirstCanaryMarker));
    }

    private static string DiagnosticFailureKind(Exception error) => error switch
    {
        OperationCanceledException => "CanceledOrBoundElapsed",
        TimeoutException => "Timeout",
        System.Runtime.InteropServices.COMException => "COM",
        JsonException => "InvalidJson",
        _ => "Other"
    };

    private static Task CanaryAsync(CoreWebView2 core, int counter, CancellationToken token) => WaitTrueAsync(core,
        "(() => {try {const r=JSON.parse(document.documentElement.getAttribute('data-suprachat-vm-canary'));return r?.schema==='suprachat-vm-canary/v1' && r.contentScriptObserved===true && r.gmStorageReadback===true && r.syntheticOnly===true && r.counter===" + counter + ";}catch{return false;}})()", token);

    private static async Task RequireAbsentAsync(CoreWebView2 core, CancellationToken token)
    {
        for (var i = 0; i < 10; i++)
        {
            if (await core.ExecuteScriptAsync("document.documentElement.hasAttribute('data-suprachat-vm-canary')").WaitAsync(token) != "false")
                throw new InvalidOperationException("The userscript ran outside its expected enabled matching lifecycle.");
            await Task.Delay(100, token);
        }
    }

    private static string RowExpression(string id, string route) =>
        "(() => {const rows=" + RowsExpression(id, route) + ";return rows.length===1?rows[0]:null;})()";

    private static string RowsExpression(string id, string route) =>
        "[...document.querySelectorAll('.script')].filter(row=>row.querySelector('a[href=\"#" + route + "/" + id + "\"]') && row.querySelector('.script-name')?.textContent.trim()==='SupraChat isolated native VM canary')";

    private static async Task ScriptRowAsync(CoreWebView2 core, string id, string route, bool expectedDisabled, CancellationToken token)
    {
        await core.ExecuteScriptAsync("location.hash=" + JsonSerializer.Serialize("#" + route)).WaitAsync(token);
        await WaitTrueAsync(core, "(() => {const row=" + RowExpression(id, route) + ";return !!row && row.classList.contains('disabled')===" + (expectedDisabled ? "true" : "false") + ";})()", token);
    }

    private static async Task ClickOwnedRowAsync(CoreWebView2 core, string id, string route, string key, CancellationToken token)
    {
        var result = await core.ExecuteScriptAsync("(() => {const row=" + RowExpression(id, route) + ";const actions=row?.querySelectorAll('a[data-hotkey=\"" + key + "\"]');if(actions?.length!==1)return false;actions[0].click();return true;})()").WaitAsync(token);
        if (result != "true") throw new InvalidOperationException("The owned upstream script control was not available.");
    }
}

internal sealed class LoopbackFixture : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _closed = new();
    internal int Port { get; }
    internal Uri Uri(string path) => new($"http://127.0.0.1:{Port}{path}");
    internal LoopbackFixture()
    {
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _ = ServeAsync();
    }
    private async Task ServeAsync()
    {
        try
        {
            while (!_closed.IsCancellationRequested)
            {
                using var client = await _listener.AcceptTcpClientAsync(_closed.Token);
                await using var stream = client.GetStream();
                using var request = new StreamReader(stream, Encoding.ASCII, false, 1024, leaveOpen: true);
                var first = await request.ReadLineAsync(_closed.Token);
                if (first is null || first.Length > 4096) continue;
                var body = Encoding.UTF8.GetBytes("<!doctype html><html><head><title>SupraChat synthetic native fixture</title></head><body>Owned loopback fixture</body></html>");
                var header = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: text/html; charset=utf-8\r\nCache-Control: no-store\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
                await stream.WriteAsync(header, _closed.Token);
                await stream.WriteAsync(body, _closed.Token);
            }
        }
        catch (Exception error) when (error is OperationCanceledException or ObjectDisposedException or SocketException or IOException) { }
    }
    public void Dispose() { _closed.Cancel(); _listener.Stop(); _closed.Dispose(); }
}
