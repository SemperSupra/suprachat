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

var directory = Directory.CreateTempSubdirectory("suprachat-preferences-evidence-");
try
{
    var file = Path.Combine(directory.FullName, "private-fixture.json");
    await AccessibilityPreferencesStore.SaveAtAsync(file, 1.0, false);
    var previous = await File.ReadAllTextAsync(file);

    if (OperatingSystem.IsWindows())
    {
        await using var heldReader = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
        await RequireFailureAsync(file, "ReplaceExisting");
        if (await File.ReadAllTextAsync(file) != previous)
            throw new InvalidOperationException("FAILED_REPLACEMENT_CHANGED_CURRENT_PREFERENCES");
    }

    await RequireFailureAsync(Path.Combine(file, "nested.json"), "PrepareDirectory");
    var recovered = await AccessibilityPreferencesStore.SaveAtAsync(file, 1.5, true);
    if (recovered.InterfaceScale != 1.5 ||
        (await File.ReadAllTextAsync(file)) == previous ||
        directory.EnumerateFiles("*.tmp").Any())
        throw new InvalidOperationException("PREFERENCES_RECOVERY_OR_CLEANUP_FAILED");
    if (StartupLifecycleObservation.DescribePreferencesSaveFailure(new IOException("PRIVATE_FIXTURE")) is not null)
        throw new InvalidOperationException("UNRELATED_IO_ATTRIBUTED_TO_PREFERENCES");
    Console.WriteLine("PREFERENCES_FAILURE_WITNESS_PASS typed_stage=true original_preserved=true recovered=true");

    async Task RequireFailureAsync(string target, string stage)
    {
        try { await AccessibilityPreferencesStore.SaveAtAsync(target, 1.6, false); }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        {
            if (StartupLifecycleObservation.DescribePreferencesSaveFailure(failure) !=
                    $"fatal-preferences-save stage={stage} depth=0" ||
                StartupLifecycleObservation.DescribePreferencesSaveFailure(
                    new InvalidOperationException("PRIVATE_WRAPPER", failure)) !=
                    $"fatal-preferences-save stage={stage} depth=1" ||
                directory.EnumerateFiles("*.tmp").Any())
                throw new InvalidOperationException("PREFERENCES_FAILURE_STAGE_OR_CLEANUP_FAILED");
            return;
        }
        throw new InvalidOperationException("EXPECTED_PREFERENCES_FAILURE_MISSING");
    }
}
finally { directory.Delete(recursive: true); }
