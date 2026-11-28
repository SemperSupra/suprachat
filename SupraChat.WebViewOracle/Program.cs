using System.Diagnostics;
using System.Text.Json;
using Microsoft.Playwright;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using SupraChat.WebViewProbe;

namespace SupraChat.WebViewOracle;

internal static class Program
{
    private static string _receipt = "";
    private static string _engine = "";
    private static readonly Stopwatch ProgressClock = Stopwatch.StartNew();
    private static int _result = 1;
    private static string _phase = "startup";
    private static bool _retain;
    private static readonly HashSet<string> ProgressPhases = new(StringComparer.Ordinal)
    {
        "startup", "environment-override-refused", "playwright-fixture-create", "playwright-create",
        "playwright-launch", "playwright-context-create", "playwright-page-create", "playwright-cdp-create",
        "playwright-observe", "playwright-enable", "playwright-navigate", "playwright-fixture-wait",
        "playwright-settle", "playwright-context-cleanup", "playwright-browser-cleanup",
        "playwright-driver-cleanup", "playwright-fixture-cleanup", "webview2-host-create",
        "webview2-host-run", "webview2-fixture-create", "webview2-environment-create",
        "webview2-controller-create", "webview2-observe", "webview2-enable", "webview2-navigate",
        "webview2-fixture-wait", "webview2-settle", "webview2-fixture-cleanup", "webview2-form-close",
        "webview2-host-stopped", "webview2-view-cleanup", "webview2-form-cleanup",
        "receipt-write", "receipt-written", "caught-error", "process-exit"
    };
    [STAThread]
    public static int Main(string[] args)
    {
        if (args.Length is not (4 or 5) || args[0] != "--engine" || args[2] != "--receipt" || args[1] is not ("playwright" or "webview2") ||
            (args.Length == 5 && args[4] != "--retain")) return 64;
        _retain = args.Length == 5;
        _engine = args[1];
        _receipt = Path.GetFullPath(args[3]);
        if (File.Exists(_receipt)) return 64;
        RecordProgress("startup");
        try
        {
            if (new[] { "WEBVIEW2_USER_DATA_FOLDER", "WEBVIEW2_BROWSER_EXECUTABLE_FOLDER", "WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS",
                "WEBVIEW2_PIPE_FOR_SCRIPT_DEBUGGER", "WEBVIEW2_WAIT_FOR_SCRIPT_DEBUGGER" }.Any(name =>
                    !string.IsNullOrEmpty(Environment.GetEnvironmentVariable(name))))
            {
                RecordProgress("environment-override-refused");
                Save(args[1], false, "environment-override-refused", new Counters(), false, "unknown"); return 64;
            }
            if (args[1] == "playwright") RunPlaywrightAsync().GetAwaiter().GetResult();
            else RunMicrosoftHost();
        }
        catch (Exception ex)
        {
            RecordProgress("caught-error");
            var category = ex.Message.Contains("unsafe-eval", StringComparison.OrdinalIgnoreCase) ? "csp-eval-refused" :
                ex.Message.Contains("Timeout", StringComparison.OrdinalIgnoreCase) ? "timeout" :
                ex.Message.Contains("closed", StringComparison.OrdinalIgnoreCase) ? "target-closed" :
                ex is PlaywrightException ? "playwright-error" : "host-error";
            Save(args[1], false, _phase + ":" + category, new Counters(), false, "unknown");
        }
        finally { RecordProgress("process-exit"); }
        return _result;
    }

    private static async Task RunPlaywrightAsync()
    {
        SetPhase("playwright-fixture-create");
        await using var fixture = new FixtureServer();
        using var fixtureCleanup = new CleanupProgress("playwright-fixture-cleanup");
        SetPhase("playwright-create");
        using var playwright = await Playwright.CreateAsync();
        using var driverCleanup = new CleanupProgress("playwright-driver-cleanup");
        SetPhase("playwright-launch");
        await using var browser = await playwright.Chromium.LaunchAsync(new() { Headless = true });
        using var browserCleanup = new CleanupProgress("playwright-browser-cleanup");
        SetPhase("playwright-context-create");
        await using var context = await browser.NewContextAsync();
        using var contextCleanup = new CleanupProgress("playwright-context-cleanup");
        SetPhase("playwright-page-create");
        var page = await context.NewPageAsync();
        var counts = new Counters();
        var target = fixture.Page("a", "observed", _retain);
        SetPhase("playwright-cdp-create");
        var cdp = await context.NewCDPSessionAsync(page);
        SetPhase("playwright-observe");
        foreach (var name in new[] { "requestWillBeSent", "responseReceived", "dataReceived", "loadingFinished", "loadingFailed" })
        {
            cdp.Event("Network." + name).OnEvent += (_, value) =>
            {
                if (value is { } json) counts.Observe(name, json, target);
            };
        }
        page.RequestFinished += (_, request) => counts.HighLevel("finished", request.Url, target);
        page.RequestFailed += (_, request) => counts.HighLevel("failed", request.Url, target);
        SetPhase("playwright-enable");
        await cdp.SendAsync("Network.enable");
        SetPhase("playwright-navigate");
        await page.GotoAsync(target.AbsoluteUri);
        SetPhase("playwright-fixture-wait");
        // Host-side polling preserves the fixture CSP; WaitForFunction's JS polling uses eval.
        var deadline = DateTime.UtcNow.AddSeconds(10);
        var title = await page.TitleAsync();
        while (DateTime.UtcNow < deadline && title is not ("fixture-complete-observed" or "fixture-failed"))
        { await Task.Delay(40); title = await page.TitleAsync(); }
        var complete = title == "fixture-complete-observed";
        SetPhase("playwright-settle");
        await Task.Delay(500);
        Save("playwright-chromium", complete && counts.Valid, "observed", counts, complete, browser.Version);
    }

    private static void RunMicrosoftHost()
    {
        SetPhase("webview2-host-create");
        ApplicationConfiguration.Initialize();
        using var form = new Form { Text = "SupraChat Microsoft-only synthetic oracle", Width = 700, Height = 500 };
        using var formCleanup = new CleanupProgress("webview2-form-cleanup");
        using var view = new WebView2 { Dock = DockStyle.Fill };
        using var viewCleanup = new CleanupProgress("webview2-view-cleanup");
        form.Controls.Add(view);
        form.Shown += async (_, _) =>
        {
            var counts = new Counters();
            try
            {
                SetPhase("webview2-fixture-create");
                await using var fixture = new FixtureServer();
                using var fixtureCleanup = new CleanupProgress("webview2-fixture-cleanup");
                var target = fixture.Page("a", "observed", _retain);
                var folder = Path.Combine(Path.GetTempPath(), "suprachat-microsoft-oracle", Guid.NewGuid().ToString("N"));
                SetPhase("webview2-environment-create");
                var environment = await CoreWebView2Environment.CreateAsync(null, folder);
                var options = environment.CreateCoreWebView2ControllerOptions();
                options.IsInPrivateModeEnabled = true;
                SetPhase("webview2-controller-create");
                await view.EnsureCoreWebView2Async(environment, options);
                view.CoreWebView2.Settings.AreDevToolsEnabled = false;
                SetPhase("webview2-observe");
                var receivers = new List<CoreWebView2DevToolsProtocolEventReceiver>();
                foreach (var name in new[] { "requestWillBeSent", "responseReceived", "dataReceived", "loadingFinished", "loadingFailed" })
                {
                    var receiver = view.CoreWebView2.GetDevToolsProtocolEventReceiver("Network." + name);
                    receiver.DevToolsProtocolEventReceived += (_, e) =>
                    {
                        using var doc = JsonDocument.Parse(e.ParameterObjectAsJson);
                        counts.Observe(name, doc.RootElement, target);
                    };
                    receivers.Add(receiver);
                }
                SetPhase("webview2-enable");
                await view.CoreWebView2.CallDevToolsProtocolMethodAsync("Network.enable", "{}");
                SetPhase("webview2-navigate");
                view.CoreWebView2.Navigate(target.AbsoluteUri);
                SetPhase("webview2-fixture-wait");
                var deadline = DateTime.UtcNow.AddSeconds(10);
                while (DateTime.UtcNow < deadline && !view.CoreWebView2.DocumentTitle.StartsWith("fixture-complete-", StringComparison.Ordinal) &&
                       view.CoreWebView2.DocumentTitle != "fixture-failed") await Task.Delay(40);
                var complete = view.CoreWebView2.DocumentTitle == "fixture-complete-observed";
                SetPhase("webview2-settle");
                await Task.Delay(500);
                Save("microsoft-webview2", complete && counts.Valid, "observed", counts, complete, environment.BrowserVersionString);
                GC.KeepAlive(receivers);
            }
            catch { RecordProgress("caught-error"); Save("microsoft-webview2", false, "oracle-failed", counts, false, "unknown"); }
            finally { RecordProgress("webview2-form-close"); form.Close(); }
        };
        SetPhase("webview2-host-run");
        Application.Run(form);
        RecordProgress("webview2-host-stopped");
    }

    private static void Save(string engine, bool passed, string phase, Counters counts, bool complete, string version)
    {
        RecordProgress("receipt-write");
        var json = JsonSerializer.Serialize(new
        {
            schema = "suprachat-independent-browser-oracle/v1", engine, passed, phase,
            fixture = "SYNTHETIC_LOOPBACK_ONLY", fixture_complete = complete, runtime_version = version,
            response_retained = _retain,
            counts = counts.Snapshot(), production_admitted = false, raw_payload_exported = false
        }, new JsonSerializerOptions { WriteIndented = true });
        if (json.Contains(FixtureServer.Sentinel)) throw new InvalidOperationException("Oracle receipt privacy check failed.");
        Directory.CreateDirectory(Path.GetDirectoryName(_receipt)!);
        using (var stream = new FileStream(_receipt, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        using (var writer = new StreamWriter(stream))
            writer.Write(json);
        _result = passed ? 0 : 1;
        RecordProgress("receipt-written");
    }

    private static void SetPhase(string phase)
    {
        _phase = phase;
        RecordProgress(phase);
    }

    private static void RecordProgress(string phase)
    {
        if (_engine is not ("playwright" or "webview2") || !ProgressPhases.Contains(phase)) return;
        // Separate from the outcome receipt: a killed process may never write an outcome.
        // Only fixed tokens and monotonic elapsed time leave this diagnostic channel.
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_receipt)!);
            using var stream = new FileStream(_receipt + ".progress.jsonl", FileMode.Append, FileAccess.Write, FileShare.Read);
            using var writer = new StreamWriter(stream);
            writer.WriteLine(JsonSerializer.Serialize(new { engine = _engine, phase, elapsed_ms = ProgressClock.ElapsedMilliseconds }));
        }
        catch { /* Diagnostic I/O must not replace an oracle result or prevent cleanup. */ }
    }

    // Declared immediately after an owned resource so reverse-order disposal records
    // entry to its cleanup without moving or changing the resource's disposal.
    private sealed class CleanupProgress(string phase) : IDisposable
    {
        public void Dispose() => RecordProgress(phase);
    }

    private sealed class Counters
    {
        private readonly object _gate = new();
        private readonly Dictionary<string, string> _ids = new();
        private readonly Dictionary<string, int> _counts = new();
        public bool Valid { get { lock (_gate) return _counts.GetValueOrDefault("requestWillBeSent:stream") == 1 &&
            _counts.GetValueOrDefault("requestWillBeSent:ack") == 1 && _counts.GetValueOrDefault("dataReceived:stream") > 0; } }
        public Dictionary<string, int> Snapshot() { lock (_gate) return new(_counts); }
        private void Add(string key) => _counts[key] = _counts.GetValueOrDefault(key) + 1;
        private static string? Route(string url, Uri target)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var parsed) || parsed.Authority != target.Authority) return null;
            var prefix = target.AbsolutePath[..(target.AbsolutePath.LastIndexOf('/') + 1)];
            if (!parsed.AbsolutePath.StartsWith(prefix, StringComparison.Ordinal)) return null;
            var route = parsed.AbsolutePath[prefix.Length..];
            return route is "page" or "stream" or "events" or "cancel" or "ack" ? route : null;
        }
        public void HighLevel(string kind, string url, Uri target)
        {
            lock (_gate) if (Route(url, target) is { } route) Add("playwright-" + kind + ":" + route);
        }
        public void Observe(string name, JsonElement value, Uri target)
        {
            lock (_gate)
            {
                if (!value.TryGetProperty("requestId", out var idValue)) return;
                var id = idValue.GetString()!;
                if (name == "requestWillBeSent")
                {
                    var route = Route(value.GetProperty("request").GetProperty("url").GetString()!, target);
                    if (route is null || _ids.Count >= 32) return;
                    _ids[id] = route;
                }
                if (!_ids.TryGetValue(id, out var known)) return;
                Add(name + ":" + known);
                if (name == "loadingFailed")
                    Add((value.GetProperty("errorText").GetString() == "net::ERR_ABORTED" ? "aborted:" : "other-error:") + known);
            }
        }
    }
}
