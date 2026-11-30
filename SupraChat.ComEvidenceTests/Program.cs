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
