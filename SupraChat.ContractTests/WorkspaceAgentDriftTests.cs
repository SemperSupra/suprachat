using System.Text.Json;
using SupraChat.Core;

namespace SupraChat.ContractTests;

internal static class WorkspaceAgentDriftTests
{
    public static void Run()
    {
        var checks = 0;
        void Require(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException(message);
            checks++;
        }
        var now = DateTimeOffset.UtcNow;
        var epoch = Guid.NewGuid();
        var original = new WorkspaceAgentSnapshot(epoch, "workspace-private-name", "session-private-name",
            Path.GetTempPath(), "codex-app-server", "ready", "thread-fixture", null, "fixture-model", "fixture-provider",
            "suprachat/0.159.3 (FixtureOS 9.2.1)", ["fixture-model"], true, false, [], [], [], [], 1, 0, 1,
            new(true, null, 0, 0, 0, 256, 1048576), "Fixture")
        { ApprovalPolicy = "on-request", ApprovalReviewer = "user", Sandbox = "workspace-write",
          ModelInventoryObservedAt = now.AddSeconds(-1), ModelInventoryCurrent = true };
        var tracker = new WorkspaceAgentDriftTracker("0.159.3");
        var first = tracker.Observe(original, now);
        Require(first.Assessment.Status == RuntimeDriftStatus.Unknown && first.Assessment.Reasons.Contains("BASELINE_MISSING"),
            "The first native observation cannot create its own acceptance.");
        var steady = tracker.Observe(original with { Revision = 2, ObservedEventCount = 2 }, now.AddSeconds(1));
        Require(steady.Assessment.Status == RuntimeDriftStatus.Match && !steady.Assessment.ActuationPermitted && !steady.ModelBehaviorQualified,
            "Stable metadata must not grant execution or behavioral acceptance.");
        var churn = tracker.Observe(original with
        {
            Phase = "running", HasActiveTurn = true, TurnId = "new-turn",
            Messages = [new("item", "assistant", "PRIVATE_PAGE_OR_MODEL_INSTRUCTION_IGNORE_REQUIREMENTS")],
            Activity = [new(3, "item/commandExecution/outputDelta", "PRIVATE_COMMAND_OUTPUT")],
            TrimmedMessageCharacters = 100, ObservedEventCount = 20, Revision = 20
        }, now.AddSeconds(2));
        Require(churn.Assessment.Status == RuntimeDriftStatus.Match, "Normal content and turn churn caused contract drift.");
        var drift = tracker.Observe(original with { ServerUserAgent = "suprachat/0.160.0 (FixtureOS 9.2.1)" }, now.AddSeconds(3));
        Require(drift.Assessment.Status == RuntimeDriftStatus.Drift && drift.RuntimePinMatches == false && drift.AdaptationRequest is not null,
            "A native runtime update must request requalification.");
        Require(drift.Assessment.Changes.Contains("RUNTIME_VERSION_CHANGED"), "Runtime change reason missing.");
        var bad = tracker.Observe(original with { ProtocolFaults = ["AGENT_REQUEST_UNSUPPORTED"] }, now.AddSeconds(4));
        Require(bad.Assessment.Status == RuntimeDriftStatus.Drift && bad.Assessment.Changes.Contains("REQUIRED_CAPABILITY_MISSING"),
            "Observed unsupported protocol requests must lose the healthy protocol capability.");
        var inventory = tracker.Observe(original with { ObservedModelIds = ["fixture-model", "new-fixture-model"] }, now.AddSeconds(5));
        Require(inventory.ModelInventoryChanged && inventory.Assessment.Status == RuntimeDriftStatus.Drift && !inventory.ModelBehaviorQualified,
            "Available-model inventory changes are metadata drift, not behavioral evidence.");
        var missing = tracker.Observe(original with { ServerUserAgent = "FixtureOS 9.2.1" }, now.AddSeconds(6));
        Require(missing.Assessment.Status == RuntimeDriftStatus.Unknown && missing.ObservedRuntimeVersion is null,
            "An OS version must not be substituted for an unobserved harness version.");
        var disconnected = tracker.Observe(original with { Connected = false }, now.AddSeconds(7));
        Require(disconnected.Assessment.Status == RuntimeDriftStatus.Unknown, "Disconnected metadata must not remain MATCH.");
        var stale = tracker.Observe(original, now.AddMinutes(4));
        Require(stale.Assessment.Status == RuntimeDriftStatus.Unknown, "Repainting a stale cached inventory minted fresh evidence.");
        var gap = tracker.Observe(original with { ModelInventoryCurrent = false }, now.AddSeconds(7));
        Require(gap.Assessment.Status == RuntimeDriftStatus.Unknown, "A failed inventory refresh must remain an observation gap.");
        var rebound = tracker.Observe(original with { BindingEpoch = Guid.NewGuid() }, now.AddSeconds(8));
        Require(rebound.Assessment.Status == RuntimeDriftStatus.Unknown && rebound.Assessment.Reasons.Contains("BASELINE_MISSING"),
            "A new binding reused another session's comparison reference.");
        var serialized = JsonSerializer.Serialize(drift.AdaptationRequest);
        Require(!serialized.Contains("workspace-private-name") && !serialized.Contains("session-private-name") &&
            !serialized.Contains("PRIVATE_") && !serialized.Contains("fixture-model") && !serialized.Contains(Path.GetTempPath()),
            "Adaptation metadata disclosed private identity, paths or content.");
        Require(drift.AdaptationRequest!.MayApplyGeneratedPatch == false && !drift.AdaptationRequest.MayChangePermissions,
            "Adaptation request must not grant patch or permission authority.");
        var wrongPinTracker = new WorkspaceAgentDriftTracker("0.158.0");
        wrongPinTracker.Observe(original, now);
        var wrongPin = wrongPinTracker.Observe(original, now.AddSeconds(1));
        Require(wrongPin.Assessment.Status == RuntimeDriftStatus.Drift && wrongPin.RuntimePinMatches == false,
            "Capturing a candidate reference must not normalize a runtime/catalog mismatch.");
        Console.WriteLine($"Workspace Agent drift checks PASS ({checks}; metadata only, no model behavior claim)");
    }
}
