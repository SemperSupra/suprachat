using System.Runtime.InteropServices;

const int OtherFailure = unchecked((int)0x80004005);

var cases = new[]
{
    new Scenario("stale-abort", true, HResults.Abort, "fault", "discarded-fault"),
    new Scenario("current-abort", false, HResults.Abort, "fault", "fault"),
    new Scenario("stale-unexpected", true, OtherFailure, "fault", "fault"),
    new Scenario("current-unexpected", false, OtherFailure, "fault", "fault"),
    new Scenario("stale-success", true, null, "disposed", "disposed"),
    new Scenario("current-success", false, null, "published", "published")
};

foreach (var scenario in cases)
{
    var baseline = await Observe(scenario, candidate: false);
    var candidate = await Observe(scenario, candidate: true);
    Console.WriteLine($"{scenario.Name} baseline={baseline} candidate={candidate}");
    if (baseline != scenario.ExpectedBaseline || candidate != scenario.ExpectedCandidate)
        return 1;
}
Console.WriteLine("R123_COMPLETION_POLICY_PASS cases=6");
return 0;

static async Task<string> Observe(Scenario scenario, bool candidate)
{

    var generation = new object();
    object active = generation;
    var request = new TaskCompletionSource<ProbeAdapter>(TaskCreationOptions.RunContinuationsAsynchronously);
    var result = new ProbeAdapter();
    ProbeAdapter? published = null;
    var continuation = CompleteAsync();
    if (continuation.IsCompleted)
        throw new InvalidOperationException("Request was expected to be pending.");
    if (scenario.InvalidatesGeneration)
        active = new object();

    var failure = scenario.HResult is { } code ? new COMException("synthetic", code) : null;
    if (failure is null)
        request.SetResult(result);
    else
        request.SetException(failure);

    try
    {
        await continuation;
    }
    catch (COMException exception) when (ReferenceEquals(exception, failure) && result.DisposeCount == 0 && published is null)
    {
        return "fault";
    }

    if (failure is not null && published is null && result.DisposeCount == 0)
        return "discarded-fault";
    if (ReferenceEquals(published, result) && result.DisposeCount == 0)
        return "published";
    if (published is null && result.DisposeCount == 1)
        return "disposed";
    return "invalid-side-effects";

    async Task CompleteAsync()
    {
        ProbeAdapter adapter;
        try
        {
            adapter = await request.Task;
        }
        catch (COMException exception) when (candidate && exception.HResult == HResults.Abort && !ReferenceEquals(active, generation))
        {
            return;
        }

        if (!ReferenceEquals(active, generation))
        {
            adapter.Dispose();
            return;
        }

        published = adapter;
    }
}

sealed record Scenario(string Name, bool InvalidatesGeneration, int? HResult, string ExpectedBaseline, string ExpectedCandidate);
sealed class ProbeAdapter : IDisposable
{
    public int DisposeCount { get; private set; }
    public void Dispose() => DisposeCount++;
}

static class HResults
{
    public const int Abort = unchecked((int)0x80004004);
}
