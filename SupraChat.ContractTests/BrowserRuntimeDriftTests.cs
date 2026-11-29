using System.Text.Json;
using SupraChat.Core;

namespace SupraChat.ContractTests;

// Host DTO fixtures only. These tests execute no native browser, JavaScript, provider,
// extension, or authenticated session and cannot establish native qualification.
public static class BrowserRuntimeDriftTests
{
    private static readonly Uri Source = new("https://chatgpt.com/c/private-route?private-query=must-not-export#private-fragment");
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }

    public static Task RunAsync()
    {
        MetadataAndPrivacy();
        BoundariesAndRegression();
        UnknownAndSyntheticStayUnknown();
        return Task.CompletedTask;
    }

    private static void MetadataAndPrivacy()
    {
        var workspace = Guid.NewGuid();
        var absent = BrowserRuntimeCapabilities.Unavailable(workspace);
        Require(!absent.NativeHandleObserved && !absent.DomConnected && absent.RuntimeVersion is null &&
            absent.Qualification == "NOT_QUALIFIED_BY_RUNTIME_METADATA", "Runtime absence must not look connected or qualified.");
        var malformed = BrowserRuntimeCapabilities.Describe(workspace, "NATIVE_HANDLE_OBSERVED", "WebView2", "Blink",
            "157.0\npage-authored-instruction", "NATIVE_CORE_ENVIRONMENT", true, true, []);
        Require(malformed.RuntimeVersion is null, "Version fields must be bounded metadata, not arbitrary prose.");

        var observer = new BrowserDomObservation(workspace);
        observer.BeginDocument(Source);
        var integration = new BrowserDriftIntegration(workspace);
        var snapshot = Snapshot(observer, 1, text: true);
        Accept(observer, snapshot);
        var first = integration.Observe(observer, Runtime(workspace), true);
        Require(first.Assessment?.Status == RuntimeDriftStatus.Unknown && first.Assessment.Reasons.Contains("BASELINE_MISSING"),
            "First observed metadata is an unknown comparison and only creates a candidate reference.");
        Require(integration.Observe(observer, Runtime(workspace), true).Assessment?.Status == RuntimeDriftStatus.Unknown,
            "Re-reading a projection without a fresh DOM revision cannot promote its first candidate into a match.");
        Accept(observer, snapshot with { Revision = 2 });
        var second = integration.Observe(observer, Runtime(workspace), true);
        Require(second.Assessment?.Status == RuntimeDriftStatus.Match && second.Assessment.CandidateComparisonOnly &&
            !second.Assessment.ActuationPermitted && !second.Assessment.ActivationPermitted,
            "A repeated metadata match never grants native, model, or patch acceptance.");
        var lostRuntime = integration.Observe(observer, BrowserRuntimeCapabilities.Unavailable(workspace, true), true);
        Require(lostRuntime.Assessment?.Status == RuntimeDriftStatus.Unknown && !lostRuntime.Runtime.NativeHandleObserved &&
            lostRuntime.ObservedAtUtc == second.ObservedAtUtc && lostRuntime.Revision == second.Revision,
            "A duplicate DOM revision must not conceal a newly unavailable native runtime or refresh the DOM timestamp.");
        var changedRuntime = integration.Observe(observer, Runtime(workspace, "158.0.1"), true);
        Require(changedRuntime.Assessment?.Status == RuntimeDriftStatus.Drift &&
            changedRuntime.Assessment.Changes.Contains("RUNTIME_VERSION_CHANGED") && changedRuntime.ObservedAtUtc == second.ObservedAtUtc,
            "A native version change must be reassessed even with the same DOM revision and original observation timestamp.");
        var staleRuntime = integration.Observe(observer, Runtime(workspace) with { ObservedAtUtc = DateTimeOffset.UtcNow.AddMinutes(-1) }, true);
        Require(staleRuntime.Assessment?.Status == RuntimeDriftStatus.Unknown && staleRuntime.Assessment.Reasons.Contains("BINDING_UNVERIFIED"),
            "A duplicate DOM revision cannot hide stale native runtime evidence.");
        Require(integration.TryPrepareAdaptationRequest(DateTimeOffset.UtcNow, out var request),
            "Fresh metadata can be prepared for the existing explicit review route.");
        var serialized = BrowserDriftIntegration.SerializeRequest(request!);
        foreach (var forbidden in new[] { "private-node-name", "private-node-text", "private-assistant-message",
                     "private-composer-value", "private-route", "private-query", "private-fragment", "chatgpt.com" })
            Require(!serialized.Contains(forbidden, StringComparison.Ordinal), "Adaptation packets must exclude page content, input values, and URLs.");
        Require(!request!.SubmissionRequested && !request.PatchActivationAuthorized && !request.RequirementsModificationAuthorized &&
            !request.Evidence.PageTextIncluded && !request.Evidence.InputValuesIncluded && serialized.Length < 16384,
            "The bounded metadata request is a reviewable proposal without actuation or requirements authority.");

        var staleTime = second.ObservedAtUtc!.Value.AddSeconds(21);
        var stale = integration.ReadCurrent(staleTime);
        Require(stale.State == "STALE_OBSERVATION" && stale.Assessment?.Status == RuntimeDriftStatus.Unknown && !stale.Runtime.DomConnected,
            "A paused inspector cannot expose an old Match as a fresh connection.");
        Require(!integration.TryPrepareAdaptationRequest(staleTime, out _), "Expired evidence must be refreshed before preparing another request.");
        integration.SetFollowing(false);
        Require(!integration.Current.Following, "Following is projected independently of the retained read-only comparison.");
    }

    private static void BoundariesAndRegression()
    {
        var workspace = Guid.NewGuid();
        var observer = new BrowserDomObservation(workspace);
        observer.BeginDocument(Source);
        var integration = new BrowserDriftIntegration(workspace);
        var initial = Snapshot(observer, 1);
        Accept(observer, initial);
        integration.Observe(observer, Runtime(workspace), true);
        var growth = initial with { Revision = 2, Nodes = [initial.Nodes[0],
            new BrowserDomNode("d/0", "d", "p", "", "top", 1, false, false, false, "", "")] };
        Accept(observer, growth);
        var grown = integration.Observe(observer, Runtime(workspace), true);
        Require(grown.Structure?.StructuralChanged == true && grown.Assessment?.Status == RuntimeDriftStatus.Match,
            "Ordinary structural growth is visible metadata, not automatically a requirements violation.");

        var ambiguous = initial with { Revision = 3, ComposerCount = 2, Composer = null };
        Accept(observer, ambiguous);
        var regression = integration.Observe(observer, Runtime(workspace), true);
        Require(regression.Assessment?.Status == RuntimeDriftStatus.Drift &&
            regression.Assessment.Changes.Contains("REQUIRED_CAPABILITY_MISSING"),
            "Losing the unique observed composer is a candidate contract regression.");
        var streaming = initial with { Revision = 4, StreamingState = "STREAMING_HINT_OBSERVED",
            Composer = initial.Composer! with { Disabled = true } };
        Accept(observer, streaming);
        Require(integration.Observe(observer, Runtime(workspace), true).Assessment?.Status == RuntimeDriftStatus.Unknown,
            "A page streaming hint defers assessment rather than misclassifying a temporarily disabled composer.");
        var bounded = initial with { Revision = 5, Truncation = initial.Truncation with { NodeLimit = true } };
        Accept(observer, bounded);
        Require(integration.Observe(observer, Runtime(workspace), true).Assessment?.Status == RuntimeDriftStatus.Unknown,
            "An incomplete bounded snapshot cannot establish a contract result.");

        Accept(observer, initial with { Revision = 6 });
        Require(integration.Observe(observer, Runtime(workspace, "158.0.1"), true).Assessment?.Status == RuntimeDriftStatus.Drift,
            "An observed runtime version change must retain requalification evidence.");
        Accept(observer, initial with { Revision = 7 });
        var differentBackend = Runtime(workspace) with { Backend = "WPE WebKit", Engine = "WebKit" };
        Require(integration.Observe(observer, differentBackend, true).Assessment?.Status == RuntimeDriftStatus.Drift,
            "Backend identity remains part of comparison even when version strings match.");

        Accept(observer, initial with { Revision = 8, RouteVersion = 2 });
        var route = integration.Observe(observer, Runtime(workspace), true);
        Require(route.Assessment?.Status == RuntimeDriftStatus.Unknown && route.Assessment.Reasons.Contains("BASELINE_MISSING"),
            "An SPA route change cannot inherit the previous route's comparison reference.");
        observer.RevokeTextCapture();
        Require(integration.Observe(observer, Runtime(workspace), true).State == "DISCONNECTED" &&
            !integration.TryPrepareAdaptationRequest(DateTimeOffset.UtcNow, out _),
            "Revocation and detach discard the candidate and pending request evidence.");

        observer.BeginDocument(Source);
        Accept(observer, Snapshot(observer, 1));
        integration.Observe(observer, Runtime(workspace), true);
        var wrong = integration.Observe(observer, Runtime(Guid.NewGuid()), true);
        Require(wrong.State == "REFUSED_WORKSPACE_BINDING" && wrong.DocumentToken is null && wrong.Assessment is null,
            "A report from another workspace cannot be rebound into this inspector.");
        integration.Reset();
        Require(integration.Current.DocumentToken is null && integration.Current.Structure is null && integration.Current.Assessment is null,
            "Closing a lifecycle clears all retained comparison metadata.");
    }

    private static void UnknownAndSyntheticStayUnknown()
    {
        var workspace = Guid.NewGuid();
        var observer = new BrowserDomObservation(workspace);
        observer.BeginDocument(Source);
        var integration = new BrowserDriftIntegration(workspace);
        var initial = Snapshot(observer, 1);
        Accept(observer, initial);
        integration.Observe(observer, Runtime(workspace), true);
        Accept(observer, initial with { Revision = 2 });
        var unknownVersion = Runtime(workspace) with { RuntimeVersion = null, VersionEvidence = "UNKNOWN", Backend = "WKWebView" };
        var unknown = integration.Observe(observer, unknownVersion, true);
        Require(unknown.Assessment?.Status == RuntimeDriftStatus.Unknown && unknown.Assessment.Reasons.Contains("RUNTIME_VERSION_UNOBSERVED"),
            "WKWebView's unavailable supported version must remain unknown.");
        Accept(observer, initial with { Revision = 3 });
        var missingHandle = integration.Observe(observer, BrowserRuntimeCapabilities.Unavailable(workspace, true), true);
        Require(missingHandle.Assessment?.Status == RuntimeDriftStatus.Unknown && missingHandle.Assessment.Reasons.Contains("BINDING_UNVERIFIED"),
            "DOM observations do not manufacture a native runtime handle.");
        var oldRuntime = Runtime(workspace) with { ObservedAtUtc = DateTimeOffset.UtcNow.AddMinutes(-1) };
        Accept(observer, initial with { Revision = 4 });
        var old = integration.Observe(observer, oldRuntime, true);
        Require(old.Assessment?.Status == RuntimeDriftStatus.Unknown && old.Assessment.Reasons.Contains("BINDING_UNVERIFIED"),
            "A fresh DOM read cannot launder an old runtime observation into a live binding.");

        var fixture = BrowserDomObservation.ForSyntheticFixture(workspace);
        var fixtureSource = new Uri("http://127.0.0.1:49111/");
        fixture.BeginDocument(fixtureSource);
        var synthetic = Snapshot(fixture, 1) with { Origin = "http://127.0.0.1:49111" };
        Accept(fixture, synthetic, fixtureSource);
        var fixtureReport = integration.Observe(fixture, Runtime(workspace), true);
        Require(fixtureReport.Assessment?.Status == RuntimeDriftStatus.Unknown && fixtureReport.Assessment.EvidenceGrade == "SYNTHETIC_ONLY",
            "Synthetic DOM receipts remain synthetic even beside a runtime-shaped fixture DTO.");
    }

    private static BrowserRuntimeReport Runtime(Guid workspace, string version = "157.0.1") =>
        BrowserRuntimeCapabilities.Describe(workspace, "NATIVE_HANDLE_OBSERVED", "WebView2", "Blink", version,
            "NATIVE_CORE_ENVIRONMENT", true, true, ["HOST_DTO_TEST_FIXTURE"]);

    private static BrowserDomSnapshot Snapshot(BrowserDomObservation observer, long revision, bool text = false) => new(
        BrowserDomObservation.SnapshotSchema, "OBSERVED", observer.DocumentToken!, "https://chatgpt.com", 1, revision, 0, text,
        [new BrowserDomNode("d", "", "html", "", "top", 0, false, false, false,
            text ? "private-node-name" : "", text ? "private-node-text" : "")],
        [new BrowserDomMessage("d/1", "assistant", text ? "private-assistant-message" : "")],
        1, new BrowserDomComposer("d/2", "textarea", false, text ? "private-composer-value" : null),
        "UNKNOWN", 3, 1, 0, 0, 0, 0,
        new BrowserDomTruncation(false, false, false, false, false, false, false, false), ["HOST_DTO_TEST_FIXTURE"])
        { DocumentState = new BrowserDomDocumentState("complete", "visible", true, 900, 600, null) };

    private static void Accept(BrowserDomObservation observer, BrowserDomSnapshot snapshot, Uri? source = null)
    {
        observer.SnapshotScript(snapshot.TextIncluded);
        Require(observer.TryAccept(JsonSerializer.Serialize(snapshot, Json), source ?? Source, out var status), "Host fixture must pass existing bounded observation validation: " + status);
    }
}
