using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Platform;
using Avalonia.Themes.Fluent;
using Microsoft.Web.WebView2.Core;
using SupraChat.Core;

namespace SupraChat.WebViewLifetimeProbe;

// Disposable, source-pinned diagnostic. Not the production MainWindow and
// not an alternative acceptance gate for #152. No account/profile reuse.
internal static class Program
{
    internal static string ArmPath = "";
    internal static string Mode = "";
    internal static string Phase = "startup";
    internal static bool AdapterReady, RequestObserved, StopIssued, NavigationObserved, ResponseHeldAtStop;
    internal static bool? NavigationSucceeded;
    internal static string? NavigationStatus;
    internal static int Result = 1;
    internal static string? ComEvidence;
    internal static string? ExceptionKind;

    [STAThread]
    public static int Main(string[] args)
    {
        if (!OperatingSystem.IsWindows() || Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true" ||
            args.Length != 2 || args[1] is not ("stable" or "cancel")) return 64;
        ArmPath = Path.GetFullPath(args[0]); Mode = args[1];
        if (!Directory.Exists(ArmPath) || File.Exists(Path.Combine(ArmPath,"producer.json"))) return 64;
        if (new[] { "WEBVIEW2_USER_DATA_FOLDER", "WEBVIEW2_BROWSER_EXECUTABLE_FOLDER", "WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS",
                    "WEBVIEW2_PIPE_FOR_SCRIPT_DEBUGGER", "WEBVIEW2_WAIT_FOR_SCRIPT_DEBUGGER" }
            .Any(name => !string.IsNullOrEmpty(Environment.GetEnvironmentVariable(name))))
        {
            Phase="environment_override_refused"; Write(); return 64;
        }
        // External parent also has a deadline. Watchdog never claims success.
        using var cts = new CancellationTokenSource();
        _ = Task.Delay(TimeSpan.FromSeconds(55),cts.Token).ContinueWith(t =>
        {
            if (!t.IsCanceled) Environment.Exit(79);
        },TaskScheduler.Default);
        try { AppBuilder.Configure<ProbeApp>().UsePlatformDetect().StartWithClassicDesktopLifetime(Array.Empty<string>()); }
        catch (Exception ex) { Fail(ex); }
        finally { cts.Cancel(); Write(); }
        return Result;
    }
    internal static void Fail(Exception ex)
    {
        // A failed fixture oracle must not imitate the product's fatal exit70.
        Result=ex is ProbeAssertionException ? 71 : 70;
        ComEvidence=StartupLifecycleObservation.DescribeComFailure(ex);
        ExceptionKind=StartupLifecycleObservation.DescribeOuterExceptionKind(ex);
    }
    internal static void Write()
    {
        File.WriteAllText(Path.Combine(ArmPath,"producer.json"),JsonSerializer.Serialize(new {
            schema="suprachat-r83-native-webview-lifetime/v1",mode=Mode,phase=Phase,
            adapter_ready=AdapterReady,request_observed=RequestObserved,stop_issued=StopIssued,response_held_at_stop=ResponseHeldAtStop,
            navigation_observed=NavigationObserved,navigation_succeeded=NavigationSucceeded,navigation_status=NavigationStatus,
            result=Result,producer_com=ComEvidence,exception_kind=ExceptionKind,
            evidence="SYNTHETIC_LOOPBACK_ONLY",production_authority=false,root_cause="UNKNOWN"
        },new JsonSerializerOptions{WriteIndented=true}));
    }
}

internal sealed class ProbeAssertionException : Exception { }

internal sealed class ProbeApp : Application
{
    public override void Initialize() => Styles.Add(new FluentTheme());
    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var window=new Window {Title="SupraChat R83 owned lifetime fixture",Width=720,Height=480};
            AutomationProperties.SetAutomationId(window,"R83.Window");
            var owned=new Button {Content="Owned fixture control"};
            AutomationProperties.SetAutomationId(owned,"R83.OwnedButton");
            var view=new NativeWebView();
            var created=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var profile=Path.Combine(Path.GetTempPath(),"suprachat-r83-"+Guid.NewGuid().ToString("N"));
            view.EnvironmentRequested += (_,args) =>
            {
                if (args is WindowsWebView2EnvironmentRequestedEventArgs windows)
                {
                    windows.UserDataFolder=profile;
                    windows.ProfileName="SyntheticR83";
                    windows.IsInPrivateModeEnabled=true;
                    windows.AdditionalBrowserArguments="--disable-background-networking";
                    windows.EnableDevTools=false;
                }
            };
            view.AdapterCreated += (_,_)=>created.TrySetResult();
            var grid=new Grid {RowDefinitions=new RowDefinitions("Auto,*")};
            Grid.SetRow(owned,0); Grid.SetRow(view,1);
            grid.Children.Add(owned); grid.Children.Add(view);
            window.Content=grid;
            desktop.MainWindow=window;
            window.Opened += async (_,_)=>await RunAsync(desktop,view,created);
        }
        base.OnFrameworkInitializationCompleted();
    }

    private static void Require(bool ok) { if(!ok) throw new ProbeAssertionException(); }
    private static async Task RunAsync(IClassicDesktopStyleApplicationLifetime desktop,NativeWebView view,TaskCompletionSource created)
    {
        try
        {
            Program.Phase="adapter_wait";
            await created.Task.WaitAsync(TimeSpan.FromSeconds(20));
            Require(view.TryGetPlatformHandle() is IWindowsWebView2PlatformHandle);
            var handle=(IWindowsWebView2PlatformHandle)view.TryGetPlatformHandle()!;
            Require(handle.CoreWebView2!=IntPtr.Zero);
            var core=CoreWebView2.CreateFromComICoreWebView2(handle.CoreWebView2);
            Program.AdapterReady=true;
            Program.Phase="start_gate";
            File.WriteAllText(Path.Combine(Program.ArmPath,"ready"),"ready");
            var until=DateTime.UtcNow.AddSeconds(12);
            while (!File.Exists(Path.Combine(Program.ArmPath,"go")) && DateTime.UtcNow<until) await Task.Delay(25);
            Require(File.Exists(Path.Combine(Program.ArmPath,"go")));
            await using var server=new Fixture();
            var url=server.Address;
            ulong? navigationId=null;
            var completed=new TaskCompletionSource<(bool ok,string status)>(TaskCreationOptions.RunContinuationsAsynchronously);
            core.NavigationStarting += (_,e)=> { if(e.Uri==url) navigationId=e.NavigationId; };
            core.NavigationCompleted += (_,e)=>
            {
                if(navigationId==e.NavigationId) completed.TrySetResult((e.IsSuccess,e.WebErrorStatus.ToString()));
            };
            Program.Phase="navigate";
            core.Navigate(url);
            await server.RequestSeen.Task.WaitAsync(TimeSpan.FromSeconds(8));
            Program.RequestObserved=true;
            // Both arms use the same fixed document, request gate, and delay.
            // Cancel arm issues native Stop while the owned server still holds
            // the response. Stable arm releases the same response.
            await Task.Delay(350);
            Program.Phase="decision";
            if(Program.Mode=="cancel")
            {
                Program.ResponseHeldAtStop=!server.Release.Task.IsCompleted;
                Require(Program.ResponseHeldAtStop);
                core.Stop();
                Program.StopIssued=true;
            }
            else server.Release.TrySetResult();
            Program.Phase="navigation_completion";
            var observation=await completed.Task.WaitAsync(TimeSpan.FromSeconds(8));
            Program.NavigationObserved=true;
            Program.NavigationSucceeded=observation.ok;
            Program.NavigationStatus=observation.status;
            server.Release.TrySetResult();
            // WebView2 reported ConnectionAborted in both first-run Stop arms.
            // Retain the actual native status, distinguish it from a successful
            // page and from a thrown fatal COM exception. The owned response
            // must still have been held at Stop; do not accept unrelated errors.
            Require(Program.Mode=="stable" ? observation.ok :
                Program.StopIssued && Program.ResponseHeldAtStop && !observation.ok &&
                observation.status is "OperationCanceled" or "ConnectionAborted");
            Program.Phase="matched_post_navigation_lifetime";
            await Task.Delay(1800);
            Program.Phase="complete";
            Program.Result=0;
        }
        catch(Exception ex) { Program.Fail(ex); }
        finally { desktop.Shutdown(Program.Result); }
    }
}

// One bounded loopback request. No raw request, URL, stack, body or profile
// export. Cancellation of this owned request is expected, not a fatal COM fix.
internal sealed class Fixture : IAsyncDisposable
{
    private readonly TcpListener _listener=new(IPAddress.Loopback,0);
    private readonly CancellationTokenSource _stop=new(TimeSpan.FromSeconds(20));
    private readonly Task _serve;
    internal readonly TaskCompletionSource RequestSeen=new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal readonly TaskCompletionSource Release=new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal string Address { get; }
    internal Fixture()
    {
        _listener.Start();
        Address=$"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/fixture";
        _serve=Serve();
    }
    private async Task Serve()
    {
        try
        {
            using var client=await _listener.AcceptTcpClientAsync(_stop.Token);
            using var stream=client.GetStream();
            var bytes=new List<byte>(); var one=new byte[1];
            while(bytes.Count<8192 && await stream.ReadAsync(one.AsMemory(),_stop.Token)>0)
            {
                bytes.Add(one[0]); int n=bytes.Count;
                if(n>=4 && bytes[n-4]==13 && bytes[n-3]==10 && bytes[n-2]==13 && bytes[n-1]==10) break;
            }
            var head=Encoding.ASCII.GetString(bytes.ToArray());
            if(!head.StartsWith("GET /fixture HTTP/1.",StringComparison.Ordinal)) return;
            RequestSeen.TrySetResult();
            await Release.Task.WaitAsync(_stop.Token);
            var body=Encoding.UTF8.GetBytes("<!doctype html><html lang=\"en\"><title>R83 fixed fixture</title><p>Owned loopback document</p></html>");
            var headers=Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: {body.Length}\r\nConnection: close\r\nCache-Control: no-store\r\n\r\n");
            await stream.WriteAsync(headers.AsMemory(),_stop.Token);
            await stream.WriteAsync(body.AsMemory(),_stop.Token);
        }
        catch(OperationCanceledException) { }
        catch(IOException) { /* Stop can close the owned socket. */ }
        catch(SocketException) { /* No external effects; observer gate remains strict. */ }
    }
    public async ValueTask DisposeAsync()
    {
        Release.TrySetResult(); _stop.Cancel(); _listener.Stop();
        try { await _serve.WaitAsync(TimeSpan.FromSeconds(3)); }
        catch(OperationCanceledException) { }
        _stop.Dispose();
    }
}
