using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Avalonia.Controls;
using Avalonia.Platform;
using Microsoft.Web.WebView2.Core;

namespace SupraChat.Core;

public sealed record BrowserRuntimeCapability(string Id, string Implementation, string Connection, string Qualification);

/// <summary>A metadata-only observation of one view. Presence, connection, and acceptance are separate.</summary>
public sealed record BrowserRuntimeReport(
    string Schema, Guid WorkspaceId, DateTimeOffset ObservedAtUtc, string Status,
    string Backend, string Engine, string? RuntimeVersion, string VersionEvidence,
    bool NativeHandleObserved, bool DomConnected, string Qualification,
    IReadOnlyList<BrowserRuntimeCapability> Capabilities, IReadOnlyList<string> Limitations)
{
    public string HumanSummary => $"Embedded browser: {Backend}; version {RuntimeVersion ?? "unknown"} ({VersionEvidence}). " +
        (NativeHandleObserved ? "A native view handle was observed. " : "A native view handle is not available. ") +
        (DomConnected ? "This document has a current DOM observation. " : "This document has no current DOM observation. ") +
        "Runtime presence does not qualify page actions, extensions, or provider behavior.";
}

/// <summary>
/// Uses the pinned Avalonia public per-view AdapterInfo and typed native handles. No script,
/// credentials, process scan, profile directory, or diagnostic protocol is read by this probe.
/// Invoke on the owning view's UI thread. This is a projection, not a capability registry.
/// </summary>
public static class BrowserRuntimeCapabilities
{
    public const string Schema = "suprachat-browser-runtime/v1";

    public static BrowserRuntimeReport Observe(Guid workspace, NativeWebView view, bool domConnected = false)
    {
        ArgumentNullException.ThrowIfNull(view);
        try
        {
            var info = view.AdapterInfo;
            var handle = view.TryGetPlatformHandle();
            var (backend, engine, present, expectedType) = handle switch
            {
                IWindowsWebView2PlatformHandle windows => ("WebView2", "Blink", windows.CoreWebView2 != IntPtr.Zero, WebViewAdapterType.WebView2),
                IAppleWKWebViewPlatformHandle apple => ("WKWebView", "WebKit", apple.WKWebView != IntPtr.Zero, WebViewAdapterType.WkWebView),
                IGtkWebViewPlatformHandle gtk => ("WebKitGTK", "WebKit", gtk.WebKitWebView != IntPtr.Zero, WebViewAdapterType.WebKitGtk),
                ILinuxWpePlatformHandle wpe => ("WPE WebKit", "WebKit", wpe.WebKitWebView != IntPtr.Zero && wpe.WpeViewBackend != IntPtr.Zero, WebViewAdapterType.WpeWebKit),
                _ => ("Unknown", "Unknown", false, WebViewAdapterType.Unknown)
            };
            var status = present ? "NATIVE_HANDLE_OBSERVED" : "NATIVE_HANDLE_UNAVAILABLE";
            var version = present && info?.Type == expectedType ? BoundedVersion(info.Version) : null;
            var evidence = version is null ? "UNKNOWN" : "PER_VIEW_ADAPTER_METADATA";
            var limits = new List<string>();
            if (present && info is not null && info.Type != expectedType)
            {
                status = "ADAPTER_IDENTITY_MISMATCH";
                limits.Add("ADAPTER_METADATA_AND_HANDLE_DISAGREE");
            }
            if (present && handle is IWindowsWebView2PlatformHandle webView2 && OperatingSystem.IsWindows())
            {
                try
                {
                    var runningVersion = ReadWebView2Version(webView2.CoreWebView2);
                    if (runningVersion is not null) { version = runningVersion; evidence = "NATIVE_CORE_ENVIRONMENT"; }
                    else limits.Add("RUNNING_VERSION_UNAVAILABLE");
                }
                catch (Exception error) when (ProbeFailure(error)) { limits.Add("RUNNING_VERSION_UNAVAILABLE"); }
            }
            if (backend == "WKWebView") limits.Add("WKWEBVIEW_VERSION_NOT_EXPOSED_BY_PINNED_ADAPTER");
            if (backend == "WPE WebKit")
            {
                limits.Add("PINNED_WPE_RENDERER_USES_SHM");
                limits.Add("PINNED_WPE_RESOURCE_REQUEST_EVENT_NOT_IMPLEMENTED");
            }
            if (backend == "WebKitGTK") limits.Add("GTK_REQUEST_CALLBACK_IS_NOT_A_FULL_NETWORK_TRACE");
            if (version is null) limits.Add("ENGINE_VERSION_UNKNOWN");
            return Describe(workspace, status, backend, engine, version, evidence, present, domConnected, limits);
        }
        catch (Exception error) when (ProbeFailure(error))
        {
            return Unavailable(workspace, domConnected, "NATIVE_PROBE_UNAVAILABLE");
        }
    }

    public static BrowserRuntimeReport Unavailable(Guid workspace, bool domConnected = false,
        string status = "NATIVE_HANDLE_UNAVAILABLE") => Describe(workspace, status, "Unknown", "Unknown", null,
            "UNKNOWN", false, domConnected, ["NATIVE_RUNTIME_NOT_OBSERVED", "ENGINE_VERSION_UNKNOWN"]);

    internal static BrowserRuntimeReport Describe(Guid workspace, string status, string backend, string engine,
        string? version, string versionEvidence, bool nativeHandleObserved, bool domConnected, IReadOnlyList<string> limits) => new(
        Schema, workspace, DateTimeOffset.UtcNow, status, backend, engine, BoundedVersion(version), versionEvidence,
        nativeHandleObserved, domConnected, "NOT_QUALIFIED_BY_RUNTIME_METADATA",
        [
            new("view-navigation", "IMPLEMENTED", nativeHandleObserved ? "NATIVE_VIEW_PRESENT" : "NOT_CONNECTED", "NATIVE_ACCEPTANCE_REQUIRED"),
            new("bounded-dom-observation", "IMPLEMENTED", domConnected ? "OBSERVED_DOCUMENT" : "NOT_CONNECTED", "OBSERVATION_IS_NOT_PROVIDER_ACCEPTANCE"),
            new("reviewed-draft-staging", "IMPLEMENTED", domConnected ? "REQUIRES_CURRENT_DOCUMENT_AND_REVIEW" : "NOT_CONNECTED", "NATIVE_ACCEPTANCE_REQUIRED"),
            new("runtime-metadata", "IMPLEMENTED", nativeHandleObserved ? "NATIVE_HANDLE_OBSERVED" : "NOT_CONNECTED", "METADATA_ONLY"),
            new("native-network-metadata", backend == "WebView2" ? "CONSENTED_ADAPTER_IMPLEMENTED" : "NOT_ADAPTED", "NOT_INSPECTED_BY_THIS_PROBE", "SEPARATE_CONSENT_AND_ACCEPTANCE_REQUIRED"),
            new("userscript-execution", "NOT_QUALIFIED", "NOT_INSPECTED_BY_THIS_PROBE", "UNQUALIFIED"),
            new("automatic-submit-or-patch-activation", "NOT_IMPLEMENTED", "NOT_CONNECTED", "NO_AUTHORITY")
        ], limits);

    [SupportedOSPlatform("windows")]
    private static string? ReadWebView2Version(IntPtr handle) =>
        BoundedVersion(CoreWebView2.CreateFromComICoreWebView2(handle).Environment.BrowserVersionString);

    private static string? BoundedVersion(string? value) => value is { Length: > 0 and <= 96 } &&
        value.All(character => char.IsAsciiLetterOrDigit(character) || " .()+_-".Contains(character)) ? value : null;

    private static bool ProbeFailure(Exception error) => error is InvalidOperationException or NotSupportedException or
        COMException or ArgumentException or TypeLoadException or DllNotFoundException or EntryPointNotFoundException;
}
