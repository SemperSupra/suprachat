using SupraChat.Core;
using System.Runtime.InteropServices;
static Exception Capture()
{
    try { throw new COMException("PRIVATE_MESSAGE_NEVER_EXPORT",unchecked((int)0x8001010E)); }
    catch(Exception ex) { return ex; }
}
var ex=Capture();
var result=StartupLifecycleObservation.DescribeComFailure(ex);
if(!result.StartsWith("fatal-com-evidence depth=0 hresult=8001010E components=") ||
    result.Contains("PRIVATE_MESSAGE") || result.Contains("Capture"))
    throw new Exception("PRODUCER_COM_CODE_FAILED");
var inner=StartupLifecycleObservation.DescribeComFailure(new InvalidOperationException("PRIVATE_OUTER",ex));
if(!inner.StartsWith("fatal-com-evidence depth=1 hresult=8001010E components=") || inner.Contains("PRIVATE"))
    throw new Exception("PRODUCER_INNER_COM_FAILED");
if(StartupLifecycleObservation.DescribeComFailure(new InvalidOperationException("PRIVATE"))!="fatal-com-evidence unavailable")
    throw new Exception("NON_COM_EVIDENCE_FAILED");
Console.WriteLine("R75_PRODUCER_COM_EVIDENCE_PASS");

var lifetimePath=Path.Combine(Path.GetTempPath(),"r84-lifetime-"+Guid.NewGuid().ToString("N")+".txt");
var previousPath=Environment.GetEnvironmentVariable("SUPRACHAT_STARTUP_LOG");
try
{
    Environment.SetEnvironmentVariable("SUPRACHAT_STARTUP_LOG",lifetimePath);
    StartupLifecycleObservation.WriteWebViewStage((WebViewLifetimeStage)int.MaxValue);
    if(File.Exists(lifetimePath)) throw new Exception("INVALID_STAGE_WRITTEN");
    StartupLifecycleObservation.WriteWebViewStage(WebViewLifetimeStage.HookInstalled);
    Parallel.For(0,100,_=>StartupLifecycleObservation.WriteWebViewStage(WebViewLifetimeStage.VisualAttached));
    var lines=File.ReadAllLines(lifetimePath);
    if(lines.Length!=64) throw new Exception("STAGE_LIMIT_FAILED");
    for(int i=0;i<lines.Length;i++)
    {
        var stage=i==0?"HookInstalled":"VisualAttached";
        if(!lines[i].EndsWith($" webview-stage seq={i+1} stage={stage}",StringComparison.Ordinal))
            throw new Exception("STAGE_SEQUENCE_FAILED");
    }
    Console.WriteLine("R84_WEBVIEW_LIFETIME_PRODUCER_PASS");
}
finally
{
    Environment.SetEnvironmentVariable("SUPRACHAT_STARTUP_LOG",previousPath);
    if(File.Exists(lifetimePath)) File.Delete(lifetimePath);
}
