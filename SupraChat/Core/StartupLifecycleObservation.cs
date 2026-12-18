using System.Diagnostics;
using System.Runtime.InteropServices;

namespace SupraChat.Core;

public enum StartupStage
{
    DesktopLifetimeEntering, XamlLoading, XamlLoaded, FrameworkInitialization,
    MainWindowCreating, MainWindowAssigned, FrameworkInitialized,
    StartupArgumentsEntering, StartupArgumentsReturned
}

// Observation ordinal only, never an authenticated control epoch.
public enum WebViewLifetimeStage
{
    HookInstalled, EnvironmentRequested, EnvironmentReturned, AdapterCreated,
    VisualAttached, VisualDetached, ChatTabSelected, OtherTabSelected,
    BackRequested, ForwardRequested, ReloadRequested, HomeRequested,
    NavigationCompletedEntered, NavigationCompletedReturned, WindowClosed
}

internal enum ChatWebViewStage
{
    Attached, Detached, EnvironmentRequested, EnvironmentConfigured,
    NavigationSucceeded, NavigationFailed, WindowClosed
}

/// <summary>
/// Optional categorical diagnostics only. Never changes exception handling,
/// walks arbitrary object properties, exports messages/stacks, or admits effects.
/// The last observed stage and throw-frame assembly are clues, not causal proof.
/// </summary>
public static class StartupLifecycleObservation
{
    private static readonly object WebViewGate = new();
    private const int WebViewStageLimit = 64;
    private static int _webViewSequence;

    // Existing opt-in startup sink. Fixed enum and ordinal, no URI/profile/ID.
    public static void WriteWebViewStage(WebViewLifetimeStage stage)
    {
        try
        {
            var path = Environment.GetEnvironmentVariable("SUPRACHAT_STARTUP_LOG");
            if (string.IsNullOrWhiteSpace(path) || !Enum.IsDefined(stage)) return;
            lock (WebViewGate)
            {
                if (_webViewSequence >= WebViewStageLimit) return;
                var sequence = _webViewSequence + 1;
                File.AppendAllText(path, FormattableString.Invariant(
                    $"{DateTimeOffset.UtcNow:O} webview-stage seq={sequence} stage={stage}{Environment.NewLine}"));
                _webViewSequence = sequence;
            }
        }
        catch { /* Diagnostics cannot become an application dependency. */ }
    }

    private const int ChatWebViewMarkerLimit = 64;
    private static readonly object ChatWebViewMarkerGate = new();
    private static int _chatWebViewSequence;

    internal static void WriteChatWebViewStage(ChatWebViewStage stage, int mountEpoch)
    {
        try
        {
            var path = Environment.GetEnvironmentVariable("SUPRACHAT_STARTUP_LOG");
            if (string.IsNullOrWhiteSpace(path) || mountEpoch is < 0 or > ChatWebViewMarkerLimit ||
                !Enum.IsDefined(stage)) return;
            lock (ChatWebViewMarkerGate)
            {
                if (_chatWebViewSequence >= ChatWebViewMarkerLimit) return;
                var sequence = _chatWebViewSequence + 1;
                FormattableString marker = $"{DateTimeOffset.UtcNow:O} chat-webview-stage={stage} mount-epoch={mountEpoch} seq={sequence}{Environment.NewLine}";
                File.AppendAllText(path, FormattableString.Invariant(marker));
                _chatWebViewSequence = sequence;
            }
        }
        catch { /* Diagnostics cannot become an application dependency. */ }
    }

    public static void WriteStage(StartupStage stage)
    {
        try
        {
            var path = Environment.GetEnvironmentVariable("SUPRACHAT_STARTUP_LOG");
            if (string.IsNullOrWhiteSpace(path) || !Enum.IsDefined(stage)) return;
            File.AppendAllText(path, $"{DateTimeOffset.UtcNow:O} lifecycle-stage={stage}{Environment.NewLine}");
        }
        catch { /* Diagnostics cannot become an application dependency. */ }
    }

    public static string DescribeException(Exception exception)
    {
        try
        {
            var inner = exception.InnerException;
            var deepest = exception;
            var depth = 0;
            while (deepest.InnerException is { } next && depth < 8)
            {
                deepest = next;
                depth++;
            }
            return $"fatal-components outer={Component(exception)} inner={(inner is null ? "NONE" : Component(deepest))} inner-kind={(inner is null ? "NONE" : Kind(deepest))} truncated={(deepest.InnerException is null ? "NO" : "YES")}";
        }
        catch
        {
            return "fatal-components outer=UNAVAILABLE inner=UNAVAILABLE inner-kind=UNAVAILABLE truncated=NO";
        }
    }

    // Producer-derived category avoids parsing raw Exception.ToString shapes (e.g., COM HRESULTs).
    // Only fixed allowlisted values are emitted, never exception messages or stack text.
    public static string DescribeOuterExceptionKind(Exception exception)
    {
        try
        {
            var kind = Kind(exception);
            return "fatal-exception-kind=" + (kind == "OTHER" ? "OTHER_OR_UNRECOGNIZED" : kind);
        }
        catch { return "fatal-exception-kind=UNAVAILABLE"; }
    }

    // Producer-side COM HRESULT and bounded managed component categories,
    // not the observer HRESULT, messages, method names or raw stack text.
    public static string DescribeComFailure(Exception exception)
    {
        try
        {
            Exception? current=exception;
            for(int depth=0;depth<9 && current is not null;depth++,current=current.InnerException)
            {
                if(current.GetType()!=typeof(COMException)) continue;
                var frames=new StackTrace(current,false).GetFrames() ?? Array.Empty<StackFrame>();
                var components=frames.Take(16).Select(f=>ComponentOfAssembly(
                    f.GetMethod()?.DeclaringType?.Assembly.GetName().Name)).ToArray();
                return $"fatal-com-evidence depth={depth} hresult={unchecked((uint)current.HResult):X8} components={(components.Length==0?"NO_STACK":string.Join(',',components))}";
            }
            return "fatal-com-evidence unavailable";
        }
        catch { return "fatal-com-evidence unavailable"; }
    }

    private static string Component(Exception ex) => ComponentOfAssembly(
        new StackTrace(ex,false).GetFrame(0)?.GetMethod()?.DeclaringType?.Assembly.GetName().Name);
    private static string ComponentOfAssembly(string? assembly)
    {
        return assembly switch
        {
            null => "NO_STACK",
            "SupraChat" => "APP",
            "Avalonia.Base" => "AVALONIA_BASE",
            "Avalonia.Controls" => "AVALONIA_CONTROLS",
            "Avalonia.Win32" => "AVALONIA_WIN32",
            "Avalonia.Controls.WebView" or "Avalonia.Controls.WebView.Windows" => "AVALONIA_WEBVIEW",
            "Microsoft.Web.WebView2.Core" => "WEBVIEW2",
            "System.Private.CoreLib" or "System.Runtime" or "System.Runtime.InteropServices" => "DOTNET_RUNTIME",
            _ => "OTHER_MANAGED"
        };
    }

    private static string Kind(Exception ex)
    {
        var type = ex.GetType();
        if (type == typeof(COMException)) return "COM";
        if (type == typeof(InvalidOperationException)) return "INVALID_OPERATION";
        if (type == typeof(ObjectDisposedException)) return "OBJECT_DISPOSED";
        if (type == typeof(NullReferenceException)) return "NULL_REFERENCE";
        if (type == typeof(ArgumentException) || type == typeof(ArgumentNullException) ||
            type == typeof(ArgumentOutOfRangeException)) return "ARGUMENT";
        if (type == typeof(IOException) || type == typeof(FileNotFoundException) ||
            type == typeof(DirectoryNotFoundException) || type == typeof(FileLoadException)) return "IO";
        if (type == typeof(TypeInitializationException)) return "TYPE_INITIALIZATION";
        if (type == typeof(UnauthorizedAccessException)) return "ACCESS_DENIED";
        if (type == typeof(DllNotFoundException) || type == typeof(BadImageFormatException)) return "NATIVE_LIBRARY";
        return "OTHER";
    }
}
