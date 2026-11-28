using System.Text.Json;
using System.Text.Json.Nodes;
using SupraChat.Core;

namespace SupraChat.ContractTests;

public static class BrowserDomObservationTests
{
    private static readonly Uri Source = new("https://chatgpt.com/c/synthetic");
    private static readonly JsonSerializerOptions Options = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }

    public static Task RunAsync()
    {
        var observer = new BrowserDomObservation(Guid.NewGuid());
        Require(!observer.IsConnected && observer.Current is null && observer.State == "DISCONNECTED", "A source object is not an attached page.");
        foreach (var address in new[] { "https://chatgpt.com.example/", "http://chatgpt.com/", "https://chatgpt.com:444/",
                     "https://user@chatgpt.com/", "http://127.0.0.1:8080/", "file:///tmp/fixture.html" })
        {
            var refused = false;
            try { observer.BeginDocument(new Uri(address)); }
            catch (ArgumentException) { refused = true; }
            Require(refused && !observer.IsConnected, "Native observation must refuse an unrelated origin.");
        }
        var install = observer.BeginDocument(Source);
        Require(install.Contains(observer.DocumentToken!, StringComparison.Ordinal) && !install.Contains("/*SUPRACHAT_DOM_CONFIGURATION*/null", StringComparison.Ordinal), "Host scope must be supplied as serialized data.");
        Require(!observer.IsConnected && observer.State == "AWAITING_NATIVE_READBACK", "Injection preparation is not observation.");
        var first = Snapshot(observer, 1);
        Require(observer.TryAccept(Serialize(first), Source, out var status) && status == "OBSERVED", "Matching readback should be admitted as page evidence.");
        Require(observer.IsConnected && observer.ObservedAtUtc is not null && observer.Drift?.Comparison == "INITIAL_OBSERVATION", "First actual receipt establishes a bounded observation.");
        Require(observer.EvidenceKind == "NATIVE_PAGE_DOM_READBACK", "Native and fixture evidence must remain distinct.");
        Require(!observer.TryAccept(Serialize(first), Source, out status) && status == "REFUSED_STALE_REVISION", "A replayed readback is stale.");
        var second = first with { Revision = 2, MutationVersion = 1, Nodes = [first.Nodes[0] with { Disabled = true }] };
        Require(observer.TryAccept(Serialize(second), Source, out _) && observer.Drift!.ChangedNodes == 1 && observer.Drift.StructuralChanged, "Semantic state changes must produce structural drift.");
        Require(observer.Drift!.ContentChanged is null, "Structural mode must not claim a content comparison.");
        var text = second with { Revision = 3, TextIncluded = true, Nodes = [second.Nodes[0] with { Text = "private fixture text" }] };
        Require(!observer.TryAccept(Serialize(text), Source, out status) && status == "REFUSED_TEXT_SCOPE", "Unrequested text cannot enter structural observation.");
        observer.SnapshotScript(includeText: true);
        Require(observer.TryAccept(Serialize(text), Source, out _) && observer.Drift!.Comparison == "TEXT_SCOPE_CHANGED", "Text capture requires a host request.");
        var changedText = text with { Revision = 4, MutationVersion = 2, Nodes = [text.Nodes[0] with { Text = "changed fixture text" }] };
        Require(observer.TryAccept(JsonSerializer.Serialize(Serialize(changedText)), Source, out _), "Native JSON-string wrapping must decode without changing the data contract.");
        Require(observer.Drift!.ContentChanged is true && !observer.Drift.StructuralChanged, "Content and structure drift are separate.");
        var prompt = "literal </script> '\" \\ line\nภาษาไทย 😀";
        var stage = observer.StagePromptScript(prompt, 4);
        Require(stage.Contains(JsonSerializer.Serialize(prompt), StringComparison.Ordinal) && !stage.Contains("</script>", StringComparison.Ordinal), "Prompt input must remain a JSON value, never executable source.");
        Require(!stage.Contains(".click(", StringComparison.Ordinal) && !stage.Contains(".submit(", StringComparison.Ordinal), "Staging must not request submission.");
        var acceptedStage = new BrowserDomStageResult("suprachat-dom-stage/v1", "STAGED_LOCAL_DRAFT", true, false,
            observer.DocumentToken!, 4, "IMMEDIATE_DOM_READBACK_ONLY", prompt.Length);
        Require(observer.TryAcceptStageResult(Serialize(acceptedStage), out var readback) && readback!.Staged, "Only exact local stage receipts are accepted.");
        Require(!observer.TryAcceptStageResult(Serialize(acceptedStage with { SubmissionRequested = true }), out _), "A submission cannot be laundered as staging.");
        Require(!observer.TryAcceptStageResult(Serialize(acceptedStage with { DocumentToken = new string('f', 32) }), out _), "Wrong-document stage result is refused.");
        var textGeneration = observer.Generation;
        var textDocumentToken = observer.DocumentToken;
        observer.RevokeTextCapture();
        Require(observer.Generation > textGeneration && observer.DocumentToken == textDocumentToken &&
            observer.Current is null && observer.Drift is null && observer.ObservedAtUtc is null && !observer.IsConnected,
            "Text opt-out immediately clears retained content and invalidates in-flight reads without replacing document identity.");
        Require(!observer.TryAccept(Serialize(changedText with { Revision = 5 }), Source, out status) && status == "REFUSED_TEXT_SCOPE",
            "A late text readback cannot restore content after opt-out.");
        observer.SnapshotScript(includeText: false);
        Require(observer.TryAccept(Serialize(Snapshot(observer, 6)), Source, out _) && observer.Current?.TextIncluded == false,
            "A structural follow-up reconnects without retaining page text.");
        var oldToken = observer.DocumentToken;
        var oldStop = observer.StopScript();
        var generation = observer.Generation;
        observer.BeginDocument(Source);
        Require(observer.Generation > generation && observer.DocumentToken != oldToken && observer.Current is null, "Navigation invalidates identity and retained private text.");
        Require(oldStop.Contains(oldToken!, StringComparison.Ordinal) && !oldStop.Contains(observer.DocumentToken!, StringComparison.Ordinal), "Asynchronous stop stays bound to its original document.");
        Require(!observer.TryAccept(Serialize(first), Source, out status) && status == "REFUSED_DOCUMENT_SCOPE", "Old document reply is refused even at the same URL.");
        Require(observer.TryAccept(Serialize(Snapshot(observer, 1)), Source, out _), "New document can connect through its own receipt.");
        var navigation = Snapshot(observer, 2) with { RouteVersion = 2 };
        Require(observer.TryAccept(Serialize(navigation), Source, out _) && observer.Drift!.NavigationChanged && observer.Drift.ContentChanged is null, "SPA routes reset cross-page drift conclusions.");

        foreach (var mutation in new Action<JsonObject>[]
        {
            obj => obj["nodes"] = new JsonArray(Enumerable.Range(0, 1025).Select(_ => JsonNode.Parse(Serialize(Snapshot(observer, 3).Nodes[0]))).ToArray()),
            obj => obj["nodes"]![0]!["name"] = "UNREQUESTED_CONTENT",
            obj => obj["nodes"]![0]!["key"] = "arbitrary-script()",
            obj => obj["nodes"]![0]!["parent"] = "UNREQUESTED_CONTENT",
            obj => obj["nodes"]![0]!["role"] = "UNREQUESTED_CONTENT",
            obj => obj["nodes"]![0]!["tag"] = "a private tag value",
            obj => obj["revision"] = -1,
            obj => obj["revision"] = 9007199254740992L,
            obj => obj["limitations"] = new JsonArray("a private URL"),
            obj => obj["observedRootCount"] = 65,
            obj => obj["streamingState"] = "PROVIDER_CONFIRMED_COMPLETE",
            obj => obj["unexpected"] = "unknown property",
            obj => obj["nodes"] = null,
            obj => obj["composerCount"] = 1
        })
        {
            var document = JsonSerializer.SerializeToNode(Snapshot(observer, 3) with { RouteVersion = 2 }, Options)!.AsObject();
            mutation(document);
            Require(!observer.TryAccept(document.ToJsonString(), Source, out _), "Malformed, oversized or misleading page evidence must be refused.");
            Require(!observer.IsConnected, "A refused readback must not look currently connected.");
        }
        var good = Serialize(Snapshot(observer, 3) with { RouteVersion = 2 });
        Require(!observer.TryAccept(good.Replace("\"revision\":3", "\"revision\":2,\"revision\":3", StringComparison.Ordinal), Source, out _), "Duplicate JSON properties are refused.");
        Require(!observer.TryAccept(new string('x', BrowserDomObservation.MaximumSnapshotBytes * 6 + 3), Source, out _), "Wire size is bounded before parsing.");
        Require(!observer.TryAccept(good, new Uri("https://other.example/"), out status) && status == "REFUSED_DOCUMENT_SCOPE", "Host URI must still match the document origin.");
        Require(observer.TryAccept(good, Source, out _), "A fresh valid receipt can recover from a malformed observation.");
        foreach (var invalidPrompt in new[] { new string('x', BrowserDomObservation.MaximumPromptBytes + 1), "\ud800" })
        {
            var refused = false;
            try { observer.StagePromptScript(invalidPrompt, 3); } catch (ArgumentException) { refused = true; }
            Require(refused, "Unbounded or malformed Unicode prompts must be refused before creating executable source.");
        }
        observer.Detach();
        Require(!observer.IsConnected && observer.Current is null && observer.ObservedAtUtc is null, "Disconnect clears retained page content.");
        var fixture = BrowserDomObservation.ForSyntheticFixture(Guid.NewGuid());
        fixture.BeginDocument(new Uri("http://127.0.0.1:8080/"));
        Require(fixture.EvidenceKind == "SYNTHETIC_BROWSER_FIXTURE" && !fixture.IsConnected, "Fixture origin admission is explicit and still requires readback.");
        var realPageRefused = false;
        try { fixture.BeginDocument(Source); } catch (ArgumentException) { realPageRefused = true; }
        Require(realPageRefused, "A synthetic fixture instance cannot label a real provider origin as synthetic evidence.");
        var automation = BrowserDomObservation.ForAutomation(Guid.NewGuid());
        automation.BeginDocument(Source);
        Require(automation.EvidenceKind == "PLAYWRIGHT_PAGE_DOM_READBACK" &&
            automation.State == "AWAITING_PLAYWRIGHT_READBACK" && !automation.IsConnected,
            "Automation browser evidence is separate from native WebView evidence.");
        automation.BeginDocument(new Uri("http://127.0.0.1:8080/"));
        Require(automation.EvidenceKind == "PLAYWRIGHT_PAGE_DOM_READBACK" && !automation.IsConnected,
            "A loopback URL alone does not establish synthetic fixture ownership.");
        var automationFixture = BrowserDomObservation.ForAutomation(Guid.NewGuid(), fixture: true);
        automationFixture.BeginDocument(new Uri("http://127.0.0.1:8080/"));
        Require(automationFixture.EvidenceKind == "SYNTHETIC_BROWSER_FIXTURE" && !automationFixture.IsConnected,
            "A separate automation fixture remains explicitly synthetic.");
        VerifyExtendedObservation();
        return Task.CompletedTask;
    }

    private static void VerifyExtendedObservation()
    {
        var observer = new BrowserDomObservation(Guid.NewGuid());
        observer.BeginDocument(Source);
        var initial = Snapshot(observer, 1) with
        {
            Nodes = [Snapshot(observer, 1).Nodes[0] with { Identity = "n1", ParentIdentity = "n9",
                Layout = new(10, 20, 100, 40, true, false) }],
            DocumentState = new("complete", "visible", true, 1280, 720, "n1"),
            FrameCount = 1, AccessibleFrameCount = 1, OpenShadowRootCount = 1,
            Frames = [new("n10", "SAME_ORIGIN_OBSERVED", "n11", "complete")],
            ShadowRoots = [new("n12", true, "OPEN")]
        };
        Require(observer.TryAccept(Serialize(initial), Source, out _), "Extended observation is accepted with bounded, content-free fields.");
        var inserted = initial with { Revision = 2, Nodes = [
            initial.Nodes[0] with { Key = "d/0", Identity = "n2", Tag = "label", Role = "", Layout = new(10, 10, 100, 10, true, false) },
            initial.Nodes[0] with { Key = "d/1" }] };
        Require(observer.TryAccept(Serialize(inserted), Source, out _) && observer.Drift is
            { Correspondence: "DOCUMENT_OBJECT_IDENTITY", AddedNodes: 1, RemovedNodes: 0, ChangedNodes: 0, MovedNodes: 1 },
            "Sibling insertion preserves actual object identity instead of relabeling an unchanged element as a different object.");
        var layout = inserted with { Revision = 3, Nodes = [inserted.Nodes[0], inserted.Nodes[1] with
            { Layout = inserted.Nodes[1].Layout! with { Y = 50 } }] };
        Require(observer.TryAccept(Serialize(layout), Source, out _) && observer.Drift is
            { StructuralChanged: false, LayoutChangedNodes: 1, LifecycleChanged: false, FrameDocumentsChanged: false, ShadowRootsChanged: false },
            "Geometry drift is distinct from semantic structure and document lifecycle.");
        var navigation = layout with { Revision = 4, Frames = [new("n10", "SAME_ORIGIN_OBSERVED", "n13", "complete")],
            DocumentState = layout.DocumentState! with { ViewportWidth = 900 } };
        Require(observer.TryAccept(Serialize(navigation), Source, out _) && observer.Drift is
            { FrameDocumentsChanged: true, LifecycleChanged: true, StructuralChanged: false },
            "An unchanged iframe host can contain a replaced document, and viewport state is independently observable.");
        foreach (var mutation in new Action<JsonObject>[]
        {
            obj => obj["nodes"]![0]!["identity"] = "private-id-or-url",
            obj => obj["nodes"]![0]!["parentIdentity"] = null,
            obj => obj["nodes"]![0]!["layout"]!["width"] = -1,
            obj => obj["nodes"]![0]!["layout"]!["x"] = 16777217,
            obj => obj["documentState"]!["visibilityState"] = "PRIVATE_CONTENT",
            obj => obj["documentState"]!["viewportWidth"] = -1,
            obj => obj["frames"]![0]!["state"] = "CROSS_ORIGIN_FULLY_READ",
            obj => obj["frames"]![0]!["readyState"] = "PRIVATE_URL",
            obj => obj["shadowRoots"]![0]!["mode"] = "CLOSED",
            obj => obj["nodes"] = new JsonArray(JsonNode.Parse(Serialize(initial.Nodes[0])), JsonNode.Parse(Serialize(initial.Nodes[0] with { Key = "d/1" })))
        })
        {
            var json = JsonSerializer.SerializeToNode(initial with { Revision = 5 }, Options)!.AsObject();
            mutation(json);
            Require(!observer.TryAccept(json.ToJsonString(), Source, out _), "Malformed layout/lifecycle and duplicated object identity cannot enter a structural export.");
        }
        Require(observer.TryAccept(Serialize(Snapshot(observer, 6)), Source, out _) && observer.Drift is
            { Correspondence: "TRAVERSAL_PATH", LayoutChangedNodes: null, LifecycleChanged: null, FrameDocumentsChanged: null },
            "Older v1 snapshots remain readable and missing extended evidence is unknown.");
    }

    private static string Serialize<T>(T value) => JsonSerializer.Serialize(value, Options);
    private static BrowserDomSnapshot Snapshot(BrowserDomObservation observer, long revision) => new(
        BrowserDomObservation.SnapshotSchema, "OBSERVED", observer.DocumentToken!, "https://chatgpt.com", 1, revision, 0, false,
        [new("d/0", "d", "button", "button", "top", 1, false, false, false, "", "")], [], 0, null, "UNKNOWN", 1, 1, 0, 0, 0, 0,
        new(false, false, false, false, false, false, false, false), ["DOM_SEMANTICS_NOT_PLATFORM_ACCESSIBILITY_TREE"]);
}
