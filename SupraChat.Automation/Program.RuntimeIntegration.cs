using System.Text.Json;
using SupraChat.Core;

namespace SupraChat.Automation;

internal static partial class Program
{
    private static BrowserDomObservation? _agentDom;

    private static object TerminalRuntime(string[] args)
    {
        if (args.Length != 0) throw new MachineException(2, "INVALID_PARAMS", "terminal-runtime does not accept arguments.");
        return InteractiveTerminalFactory.Observe();
    }

    private static object RpcTerminalRuntime(JsonElement? parameters)
    {
        if (parameters is not null) StrictProperties(RequireObject(parameters));
        return TerminalRuntime([]);
    }

    private static JsonElement RuntimeParameters(string[] args)
    {
        if (args is not ["--params", var json] || json.Length > 262144)
            throw new MachineException(2, "INVALID_PARAMS", "Use --params followed by a JSON object of at most 262144 characters.");
        try { using var document = JsonDocument.Parse(json); return RequireObject(document.RootElement).Clone(); }
        catch (JsonException) { throw new MachineException(2, "INVALID_PARAMS", "The launch parameters must be a valid JSON object."); }
    }

    private static void StrictProperties(JsonElement value, params string[] allowed)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in value.EnumerateObject())
            if (!allowed.Contains(property.Name, StringComparer.Ordinal) || !seen.Add(property.Name))
                throw new MachineException(2, "INVALID_PARAMS", "Unexpected or repeated parameter.");
    }

    private static TerminalLaunchPlan RuntimeLaunchPlan(JsonElement p, bool opening = false)
    {
        StrictProperties(p, "profile_id", "settings_path", "executable", "arguments", "directory", "environment", "elevated", "confirm");
        if (!opening && p.TryGetProperty("confirm", out _))
            throw new MachineException(2, "INVALID_PARAMS", "A launch plan is read-only and does not accept confirm.");
        var profileId = OptionalString(p, "profile_id");
        var executable = OptionalString(p, "executable");
        if ((profileId is null) == (executable is null))
            throw new MachineException(2, "INVALID_PARAMS", "Specify exactly one profile_id or executable.");
        var elevated = OptionalBoolean(p, "elevated");
        if (opening && !elevated)
            throw new MachineException(2, "INVALID_PARAMS", "An elevated launch requires elevated=true.");
        var directory = OptionalString(p, "directory");
        Dictionary<string, string?>? environment = null;
        if (p.TryGetProperty("environment", out var env))
        {
            if (env.ValueKind != JsonValueKind.Object)
                throw new MachineException(2, "INVALID_PARAMS", "environment must be an object of string or null values.");
            environment = new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            foreach (var item in env.EnumerateObject())
                if (item.Value.ValueKind is not (JsonValueKind.String or JsonValueKind.Null) ||
                    !environment.TryAdd(item.Name, item.Value.ValueKind == JsonValueKind.Null ? null : item.Value.GetString()))
                    throw new MachineException(2, "INVALID_PARAMS", "Environment names must be unique and values must be strings or null.");
        }
        if (profileId is not null)
        {
            if (p.TryGetProperty("arguments", out _) || environment?.Values.Any(value => value is null) == true)
                throw new MachineException(2, "INVALID_PARAMS", "Profiles use their configured arguments. Null environment removals are supported for executable launches.");
            var settings = OptionalString(p, "settings_path");
            if (settings is not null && !Path.IsPathFullyQualified(settings))
                throw new MachineException(2, "INVALID_PARAMS", "settings_path must be an absolute path.");
            var profile = TerminalProfileCatalog.Discover(settings).Profiles.SingleOrDefault(candidate => candidate.Id == profileId)
                ?? throw new MachineException(2, "PROFILE_NOT_FOUND", "The selected profile is not present in a fresh discovery of this host.");
            var overrides = environment?.ToDictionary(pair => pair.Key, pair => pair.Value!, environment.Comparer);
            return TerminalLaunchPlanner.PlanProfile(profile, directory, overrides, elevated);
        }
        if (p.TryGetProperty("settings_path", out _))
            throw new MachineException(2, "INVALID_PARAMS", "settings_path is only valid with profile_id.");
        var arguments = new List<string>();
        if (p.TryGetProperty("arguments", out var argv))
        {
            if (argv.ValueKind != JsonValueKind.Array || argv.GetArrayLength() > 256)
                throw new MachineException(2, "INVALID_PARAMS", "arguments must be an array of at most 256 strings.");
            foreach (var argument in argv.EnumerateArray())
            {
                if (argument.ValueKind != JsonValueKind.String)
                    throw new MachineException(2, "INVALID_PARAMS", "Each argument must be a string, including empty arguments.");
                arguments.Add(argument.GetString()!);
            }
        }
        return TerminalLaunchPlanner.PlanProgram(executable!, arguments, directory, environment, elevated);
    }

    private static object OpenElevatedTerminal(JsonElement p, bool confirmedByCli = false)
    {
        if (!confirmedByCli) RequireRpcConfirmation(p, "Opening a native elevated terminal");
        var plan = RuntimeLaunchPlan(p, opening: true);
        if (!plan.CanHandoffElevated)
            throw new MachineException(4, "ELEVATION_HANDOFF_UNAVAILABLE", plan.BlockingReason ??
                "External elevation is available on Windows. On POSIX use the interactive terminal's normal sudo flow.");
        return TerminalNativeElevation.Launch(plan);
    }

    private static object OpenElevatedTerminalCli(string[] args)
    {
        if (args is not ["--confirm", "--params", var json])
            throw new MachineException(2, "CONFIRMATION_REQUIRED", "Use terminal-open-elevated --confirm --params <JSON with elevated:true>.");
        return OpenElevatedTerminal(RuntimeParameters(["--params", json]), confirmedByCli: true);
    }

    private static BrowserDomObservation AutomationObserver() =>
        BrowserDomObservation.ForAutomation(Guid.NewGuid());

    private static async Task<object> VerifyTerminalRuntimeAsync(string[] args)
    {
        if (args is not ["--confirm"])
            throw new MachineException(2, "CONFIRMATION_REQUIRED", "Use terminal-runtime-verify --confirm to run the fixed local PTY marker check.");
        return await TerminalRuntimeVerifier.VerifyAsync();
    }

    private static async Task<object> RpcVerifyTerminalRuntimeAsync(JsonElement? parameters)
    {
        var p = RequireObject(parameters); StrictProperties(p, "confirm");
        RequireRpcConfirmation(p, "Running the fixed local PTY marker check");
        return await TerminalRuntimeVerifier.VerifyAsync();
    }

    private static async Task<object> ReadDomAsync(BrowserSession browser, BrowserDomObservation observer, bool includeText)
    {
        var source = new Uri(browser.Page.Url);
        if (observer.DocumentToken is null)
        {
            var install = observer.BeginDocument(source);
            var installGeneration = observer.Generation;
            await browser.Page.EvaluateAsync<string>(install).WaitAsync(TimeSpan.FromSeconds(15));
            if (installGeneration != observer.Generation)
                throw new MachineException(4, "DOM_DOCUMENT_CHANGED", "The browser navigated during observation. Read the current document again.");
        }
        var generation = observer.Generation;
        var raw = await browser.Page.EvaluateAsync<string>(observer.SnapshotScript(includeText)).WaitAsync(TimeSpan.FromSeconds(15));
        if (generation != observer.Generation || !observer.TryAccept(raw, new Uri(browser.Page.Url), out var status))
            throw new MachineException(4, "DOM_OBSERVATION_UNAVAILABLE", "The current document could not be verified. Read it again before acting.");
        return new { scope = "separate-playwright-context", embedded_chatgpt_attachment = false,
            evidence = observer.EvidenceKind, snapshot = observer.Current, drift = observer.Drift };
    }

    private static async Task<object> BrowserDomSnapshotAsync(string[] args)
    {
        var p = RuntimeParameters(args);
        StrictProperties(p, "url", "include_text");
        var url = RequiredProperty(p, "url");
        var includeText = OptionalBoolean(p, "include_text");
        if (!Uri.TryCreate(url, UriKind.Absolute, out var source))
            throw new MachineException(2, "INVALID_PARAMS", "url must be an absolute ChatGPT or loopback fixture URL.");
        var observer = AutomationObserver();
        try { observer.BeginDocument(source); } // Validate scope before navigation.
        catch (ArgumentException)
        { throw new MachineException(2, "INVALID_PARAMS", "DOM observation is limited to HTTPS ChatGPT origins or an owned loopback HTTP fixture."); }
        observer.Detach();
        await using var browser = await BrowserSession.StartAsync(headless: true);
        await browser.NavigateAndSnapshotAsync(url);
        return await ReadDomAsync(browser, observer, includeText);
    }

    private static async Task<object> RpcBrowserDomReadAsync(JsonElement? parameters)
    {
        var includeText = false;
        if (parameters is not null)
        {
            var p = RequireObject(parameters); StrictProperties(p, "include_text");
            includeText = OptionalBoolean(p, "include_text");
        }
        var browser = RequireAgentBrowser();
        _agentDom ??= AutomationObserver();
        return await ReadDomAsync(browser, _agentDom, includeText);
    }

    private static async Task<object> RpcBrowserDomStageAsync(JsonElement? parameters)
    {
        var p = RequireObject(parameters);
        StrictProperties(p, "confirm", "document_token", "revision", "text");
        RequireRpcConfirmation(p, "Staging a prompt in the separate browser without submitting it");
        var browser = RequireAgentBrowser();
        var observer = _agentDom;
        if (observer is null || !observer.IsConnected || observer.DocumentToken != RequiredProperty(p, "document_token") ||
            !p.TryGetProperty("revision", out var revision) || revision.ValueKind != JsonValueKind.Number || !revision.TryGetInt64(out var expected) || observer.Current?.Revision != expected)
            throw new MachineException(4, "DOM_OBSERVATION_STALE", "Read the current document and provide its token and revision.");
        var text = RequiredProperty(p, "text");
        var generation = observer.Generation;
        string raw;
        try { raw = await browser.Page.EvaluateAsync<string>(observer.StagePromptScript(text, expected)).WaitAsync(TimeSpan.FromSeconds(15)); }
        catch (TimeoutException)
        {
            observer.Detach();
            throw new MachineException(4, "DOM_STAGE_UNVERIFIED", "Staging timed out. Its effect is unknown; inspect the page before any retry.");
        }
        if (generation != observer.Generation || !observer.TryAcceptStageResult(raw, out var receipt))
            throw new MachineException(4, "DOM_STAGE_UNVERIFIED", "The staging result could not be verified. Inspect the page before another action.");
        return new { scope = "separate-playwright-context", embedded_chatgpt_attachment = false, receipt };
    }

    private static void InvalidateAgentDom()
    { _agentDom?.Detach(); _agentDom = null; }
}
