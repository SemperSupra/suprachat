using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SupraChat.Core;

public sealed record WorkspaceAgentDriftReport(RuntimeDriftAssessment Assessment,
    RuntimeDriftAdaptationRequest? AdaptationRequest, bool ModelInventoryChanged,
    string? ExpectedRuntimeVersion, string? ObservedRuntimeVersion, bool? RuntimePinMatches)
{
    public bool ModelBehaviorQualified => false;
    public string Summary => $"Runtime drift: {Assessment.Status}; " +
        (RuntimePinMatches switch { true => "catalog version observed. ", false => "runtime differs from catalog version. ", _ => "runtime version not verified. " }) +
        "Model behavior needs separate validator evidence.";
}

/// <summary>
/// In-memory observation owned by one native Agent view. It compares host/protocol
/// metadata, never message text, tool output or private paths. The first complete
/// observation is only a candidate comparison reference. This is not a scheduler,
/// baseline authority, model evaluator or permission source.
/// </summary>
public sealed class WorkspaceAgentDriftTracker
{
    private Guid _epoch;
    private RuntimeDriftBaseline? _baseline;
    private string? _inventoryDigest;
    private readonly string? _expectedVersion;

    public WorkspaceAgentDriftTracker() : this(ReadCatalogVersion()) { }
    internal WorkspaceAgentDriftTracker(string? expectedVersion) => _expectedVersion = expectedVersion;

    public WorkspaceAgentDriftReport Observe(WorkspaceAgentSnapshot snapshot) => Observe(snapshot, DateTimeOffset.UtcNow);

    internal WorkspaceAgentDriftReport Observe(WorkspaceAgentSnapshot snapshot, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (_epoch != snapshot.BindingEpoch)
        {
            _epoch = snapshot.BindingEpoch;
            _baseline = null;
            _inventoryDigest = null;
        }
        var subject = new RuntimeDriftSubject("workspace-agent:" + Hash(snapshot.WorkspaceId + "\n" + snapshot.SessionId),
            snapshot.BindingEpoch.ToString("N"), 1);
        var scopes = new[] { "workspace:" + Hash(snapshot.WorkingDirectory), "native-codex-account" };
        var requiredCapabilities = new List<string> { "native-thread-bound", "protocol-healthy", "bounded-event-stream" };
        if (_expectedVersion is not null) requiredCapabilities.Add("catalog-runtime-version");
        var requirements = new RuntimeDriftRequirements("native-agent-workbench", "v1", RuntimeDriftSurface.Harness,
            subject, TimeSpan.FromMinutes(3), requiredCapabilities, scopes);
        var capabilities = new List<string> { "bounded-event-stream" };
        var connected = snapshot.Connected && snapshot.ThreadId is { Length: > 0 };
        var healthy = connected && snapshot.ProtocolHealth is { Connected: true, FailureCode: null } && snapshot.ProtocolFaults.Count == 0;
        if (connected) capabilities.Add("native-thread-bound");
        if (healthy) capabilities.Add("protocol-healthy");
        var inventory = Hash(string.Join("\n", snapshot.ObservedModelIds.Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal)));
        capabilities.Add("model-inventory:" + inventory);
        var observedVersion = ParseRuntimeVersion(snapshot.ServerUserAgent);
        var pinMatches = observedVersion is not null && _expectedVersion is not null
            ? (bool?)(observedVersion == _expectedVersion) : null;
        if (pinMatches == true) capabilities.Add("catalog-runtime-version");
        // A protocol fault is an observed capability loss, not an incomplete
        // collection. Disconnect or an absent version is an observation gap.
        var inventoryTime = snapshot.ModelInventoryObservedAt ?? DateTimeOffset.MinValue;
        var inventoryFresh = inventoryTime <= now && now - inventoryTime <= TimeSpan.FromMinutes(3);
        var complete = connected && observedVersion is not null && snapshot.ModelInventoryCurrent && inventoryFresh;
        var observation = new RuntimeDriftObservation(RuntimeDriftSurface.Harness, subject,
            new(RuntimeDriftEvidenceKind.RuntimeMetadata, "native-agent-session", "v1", inventoryTime, complete, complete ? 0 : 1, connected),
            observedVersion ?? "unknown", "workbench-v1:" + Hash(string.Join("\n",
                snapshot.ApprovalPolicy ?? "unknown", snapshot.ApprovalReviewer ?? "unknown", snapshot.Sandbox ?? "unknown")),
            capabilities, scopes)
        {
            ModelIdentity = snapshot.Model is { Length: > 0 }
                ? "model:" + Hash((snapshot.ModelProvider ?? "unknown") + "\n" + snapshot.Model) : null
        };
        var assessment = RuntimeDrift.Assess(requirements, _baseline, observation, now);
        var inventoryChanged = _inventoryDigest is not null && _inventoryDigest != inventory;
        if (_baseline is null && complete && healthy && RuntimeDrift.RequirementsDigest(requirements) is { } digest)
        {
            _baseline = new(digest, observation);
            _inventoryDigest = inventory;
        }
        return new(assessment, RuntimeDrift.CreateAdaptationRequest(assessment), inventoryChanged,
            _expectedVersion, observedVersion, pinMatches);
    }

    internal static string? ParseRuntimeVersion(string? userAgent)
    {
        if (userAgent is not { Length: > 0 and <= 512 }) return null;
        // Initialize returns a user-agent version token, not an executable hash.
        // Keep that evidence limit explicit; an unrelated OS version is not used.
        var match = Regex.Match(userAgent, @"^[A-Za-z0-9_.-]+/(?<version>[0-9]+\.[0-9]+\.[0-9]+)(?:$|[ (;])",
            RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
        return match.Success ? match.Groups["version"].Value : null;
    }

    private static string? ReadCatalogVersion()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "oracles", "codex-capability-catalog-20261001.json");
        try
        {
            var file = new FileInfo(path);
            if (!file.Exists || file.Length > 262144) return null;
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            return document.RootElement.GetProperty("packaged_runtime").GetProperty("version").GetString();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or KeyNotFoundException)
        { return null; }
    }

    private static string Hash(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}
