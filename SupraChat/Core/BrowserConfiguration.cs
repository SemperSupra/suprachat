using Avalonia.Controls;

namespace SupraChat.Core;

/// <summary>Configured product browser settings, distinct from observed runtime state.</summary>
public static class BrowserConfiguration
{
    public const string Schema = "suprachat-browser-configuration/v1";
    private const string ChatProfile = "SupraChat";
    private static readonly Guid AppleChatStore = new("9f2d1f5f-11b7-4e6d-befa-8c69694254af");
    private const bool ChatDevTools = false;

    public static string HumanSummary =>
        "The ChatGPT pane uses its own browser profile for sign-in. Workspace tabs use the same browser profile; they are not separate accounts. " +
        "Use ChatGPT's own menu for its website settings, or Open in browser for your normal browser. " +
        "Inspect page observes this workspace's actual embedded page and can follow DOM changes. " +
        "The separate browser in Developer tools has its own session. Browser developer tools can be enabled after restart. " +
        "Windows can register the pinned official Violentmonkey package and open its dashboard. " +
        WindowsBrowserExtensions.ExecutionQualification;

    public static object Describe()
    {
        var preferences = BrowserPreferences.Load();
        return new
    {
        schema = Schema,
        scope = "configured-behavior-not-live-runtime-observation",
        running_gui_inspected = false,
        embedded_chatgpt = new
        {
            host = "Avalonia.NativeWebView",
            engine = OperatingSystem.IsWindows() ? "Microsoft Edge WebView2" :
                OperatingSystem.IsMacOS() ? "WKWebView" : "native-linux-webview",
            linux_backend = OperatingSystem.IsLinux() ? "GTK and WPE profiles configured; inspect the view to observe its selected backend" : null,
            profile = "application-owned-persistent",
            workspace_account_isolation = false,
            shares_system_browser_profile = false,
            devtools_enabled = preferences.DevToolsEnabled,
            settings_apply_after_restart = true,
            production_dom_tracker_connected = false,
            embedded_dom_observer_available = true,
            dom_connection_state = "per-workspace inspector; this configuration read does not inspect a running view",
            runtime_observation = "per-view AdapterInfo and typed native handle; Page inspector Changes includes the live metadata report",
            runtime_schema = BrowserRuntimeCapabilities.Schema,
            dom_snapshot = "bounded semantic DOM, accessible frames and open shadow roots; optional memory-only page text",
            dom_prompt_staging = "reviewed local draft into an empty observed composer; immediate readback; SupraChat does not request submission",
            managed_userscript_installed = (bool?)null,
            browser_extension_manager_available = OperatingSystem.IsWindows(),
            extensions_enabled_on_next_start = OperatingSystem.IsWindows() && preferences.ExtensionsEnabled,
            userscript_manager = "unmodified upstream Violentmonkey MV3",
            userscript_manager_version = WindowsBrowserExtensions.Version,
            userscript_manager_package_url = WindowsBrowserExtensions.PackageUrl,
            userscript_manager_sha256 = WindowsBrowserExtensions.ArchiveSha256,
            extension_runtime_support = "registration, dashboard and script/API execution require separate native observations",
            userscript_execution_qualified = false,
            userscript_execution_limitation = WindowsBrowserExtensions.ExecutionQualification,
            official_mcp_qualified = false,
            navigation = new[] { "back", "forward", "reload", "home", "open-in-system-browser", "inspect-page" },
            configurable_in_app = new[] { "workspace-project-homepage", "devtools-after-restart", "windows-extensions-after-restart", "pinned-upstream-violentmonkey-install" },
            website_settings = "Use the ChatGPT website menu inside its pane. Native application appearance is separate."
        },
        separate_automation_browser = new
        {
            host = "Playwright",
            engine = "bundled Chromium",
            embedded_chatgpt_attachment = false,
            human_mode = "visible application-owned persistent profile in Developer tools",
            cli_mode = "one-shot headless isolated context per command",
            agent_mode = "headless context retained until browser/stop or agent process exit",
            operations = new[] { "navigate", "on-demand-ARIA-snapshot", "click-by-role-and-name", "fill-by-label", "bounded-DOM-read-and-drift", "stage-prompt-with-local-readback", "stop" },
            continuous_dom_tracking = false,
            dom_mutations_tracked_between_reads = true,
            dom_polling = "on-demand reads; no background host polling",
            arbitrary_script_rpc = false
        },
        browser_ports = BrowserCapabilityContract.Describe()
        };
    }

    internal static void ApplyChatEnvironment(WebViewEnvironmentRequestedEventArgs e)
    {
        var webRoot = Path.Combine(AppState.DirectoryPath, "webview");
        Directory.CreateDirectory(webRoot);
        e.EnableDevTools = ChatDevTools;
        if (e is Avalonia.Platform.WindowsWebView2EnvironmentRequestedEventArgs windows)
        {
            windows.ProfileName = ChatProfile;
            windows.UserDataFolder = Path.Combine(webRoot, "windows");
            windows.IsInPrivateModeEnabled = false;
        }
        else if (e is Avalonia.Platform.AppleWKWebViewEnvironmentRequestedEventArgs apple)
        {
            apple.NonPersistentDataStore = false;
            apple.DataStoreIdentifier = AppleChatStore;
            apple.ApplicationNameForUserAgent = ChatProfile;
        }
        else if (e is Avalonia.Platform.GtkWebViewEnvironmentRequestedEventArgs gtk)
        {
            gtk.EphemeralDataManager = false;
            gtk.BaseDataDirectory = Path.Combine(webRoot, "linux", "data");
            gtk.BaseCacheDirectory = Path.Combine(webRoot, "linux", "cache");
        }
        else if (e is Avalonia.Platform.LinuxWpeWebViewEnvironmentRequestedEventArgs wpe)
        {
            // WebView 12.1.0 selects WPE when available. Its network-session
            // directory API differs from GTK; leaving it unset uses WebKit defaults.
            wpe.DataDirectory = Path.Combine(webRoot, "linux-wpe", "data");
            wpe.CacheDirectory = Path.Combine(webRoot, "linux-wpe", "cache");
        }
    }
}
