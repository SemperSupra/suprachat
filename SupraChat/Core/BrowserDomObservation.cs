using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SupraChat.Core;

public sealed record BrowserDomNode(string Key, string Parent, string Tag, string Role, string Context,
    int Depth, bool Editable, bool Disabled, bool Hidden, string Name, string Text);
public sealed record BrowserDomMessage(string Key, string Role, string Text);
public sealed record BrowserDomComposer(string Key, string Tag, bool Disabled, string? Value);
public sealed record BrowserDomTruncation(bool NodeLimit, bool ScanLimit, bool DepthLimit, bool RootLimit,
    bool FrameLimit, bool MessageLimit, bool TextLimit, bool PayloadLimit)
{
    public bool Any => NodeLimit || ScanLimit || DepthLimit || RootLimit || FrameLimit || MessageLimit || TextLimit || PayloadLimit;
}
public sealed record BrowserDomSnapshot(string Schema, string Status, string DocumentToken, string Origin,
    long RouteVersion, long Revision, long MutationVersion, bool TextIncluded,
    IReadOnlyList<BrowserDomNode> Nodes, IReadOnlyList<BrowserDomMessage> Messages,
    int ComposerCount, BrowserDomComposer? Composer, string StreamingState, int ScannedElements,
    int ObservedRootCount, int FrameCount, int AccessibleFrameCount, int InaccessibleFrameCount,
    int OpenShadowRootCount, BrowserDomTruncation Truncation, IReadOnlyList<string> Limitations);
public sealed record BrowserDomDrift(string Comparison, bool NavigationChanged, int AddedNodes,
    int RemovedNodes, int ChangedNodes, bool StructuralChanged, bool? ContentChanged, bool BoundedComparison);
public sealed record BrowserDomStageResult(string Schema, string Status, bool Staged, bool SubmissionRequested,
    string DocumentToken, long Revision, string? Verification, int CharacterCount);

/// <summary>
/// Per-workspace, memory-only reader for the actual attached page. This class does
/// not attach a browser: its host must execute the scripts on the declared native
/// or separate automation page and invalidate on navigation/destruction.
/// Page DOM is untrusted observation, not provider truth or script-install authority.
/// </summary>
public sealed class BrowserDomObservation
{
    public const string SnapshotSchema = "suprachat-dom-snapshot/v1";
    public const int MaximumSnapshotBytes = 262144;
    public const int MaximumPromptBytes = 32768;
    private const string Slot = "window.__supraChatDomObservationV1";
    private const long MaximumJsInteger = 9007199254740991;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 16
    };
    private static readonly Lazy<string> ObserverSource = new(() =>
    {
        using var stream = typeof(BrowserDomObservation).Assembly.GetManifestResourceStream("SupraChat.BrowserAssets.dom-observer.js")
            ?? throw new InvalidOperationException("DOM observer resource is unavailable.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    });
    private readonly bool _syntheticFixture;
    private readonly bool _automationBrowser;
    private string? _origin;
    private bool _textRequested;

    public BrowserDomObservation(Guid workspaceId) { WorkspaceId = workspaceId; }
    private BrowserDomObservation(Guid workspaceId, bool syntheticFixture, bool automationBrowser = false) : this(workspaceId)
    { _syntheticFixture = syntheticFixture; _automationBrowser = automationBrowser; }
    public static BrowserDomObservation ForSyntheticFixture(Guid workspaceId) => new(workspaceId, true);
    public static BrowserDomObservation ForAutomation(Guid workspaceId, bool fixture = false) => new(workspaceId, fixture, true);
    public Guid WorkspaceId { get; }
    public string? DocumentToken { get; private set; }
    public long Generation { get; private set; }
    public string State { get; private set; } = "DISCONNECTED";
    public string EvidenceKind => _syntheticFixture ? "SYNTHETIC_BROWSER_FIXTURE" :
        _automationBrowser ? "PLAYWRIGHT_PAGE_DOM_READBACK" : "NATIVE_PAGE_DOM_READBACK";
    public BrowserDomSnapshot? Current { get; private set; }
    public BrowserDomDrift? Drift { get; private set; }
    public DateTimeOffset? ObservedAtUtc { get; private set; }
    public bool IsConnected => State == "OBSERVED" && Current is not null;

    public string BeginDocument(Uri source)
    {
        Detach();
        if (!AllowedSource(source)) throw new ArgumentException("DOM observation is outside the permitted origin.", nameof(source));
        _origin = source.GetLeftPart(UriPartial.Authority);
        DocumentToken = Guid.NewGuid().ToString("N");
        State = _automationBrowser ? "AWAITING_PLAYWRIGHT_READBACK" : "AWAITING_NATIVE_READBACK";
        var configuration = JsonSerializer.Serialize(new { documentToken = DocumentToken, origin = _origin }, JsonOptions);
        return ObserverSource.Value.Replace("/*SUPRACHAT_DOM_CONFIGURATION*/null", configuration, StringComparison.Ordinal);
    }

    public string SnapshotScript(bool includeText = false)
    {
        RequireDocument();
        _textRequested = includeText;
        return $"JSON.stringify({Slot}?.snapshot({JsonSerializer.Serialize(DocumentToken)}, {(includeText ? "true" : "false")}) ?? {{schema:'{SnapshotSchema}',status:'DISCONNECTED'}})";
    }

    public string StagePromptScript(string text, long expectedRevision, string expectedValue = "")
    {
        RequireDocument();
        if (!IsConnected || Current!.Revision != expectedRevision)
            throw new InvalidOperationException("Refresh the page observation before staging a prompt.");
        if (!BoundedPrompt(text) || !BoundedPrompt(expectedValue))
            throw new ArgumentException("Prompt or expected draft exceeds the text boundary.", nameof(text));
        return $"JSON.stringify({Slot}?.stagePrompt({JsonSerializer.Serialize(DocumentToken)}, {expectedRevision}, " +
            $"{JsonSerializer.Serialize(text)}, {JsonSerializer.Serialize(expectedValue)}) ?? {{schema:'suprachat-dom-stage/v1',status:'DISCONNECTED',staged:false,submissionRequested:false}})";
    }

    public string StopScript() => $"JSON.stringify({Slot}?.stop({JsonSerializer.Serialize(DocumentToken)}) ?? {{schema:'{SnapshotSchema}',status:'DISCONNECTED'}})";

    public void RevokeTextCapture()
    {
        // Keep the document identity so a structural follow-up can use the
        // installed observer, while invalidating every in-flight host read.
        Generation++;
        _textRequested = false;
        Current = null;
        Drift = null;
        ObservedAtUtc = null;
        State = DocumentToken is null ? "DISCONNECTED" : "AWAITING_STRUCTURAL_READBACK";
    }

    public void Detach()
    {
        Generation++;
        DocumentToken = null;
        _origin = null;
        _textRequested = false;
        Current = null;
        Drift = null;
        ObservedAtUtc = null;
        State = "DISCONNECTED";
    }

    public bool TryAccept(string? result, Uri? currentSource, out string status)
    {
        if (DocumentToken is null || currentSource is null || !AllowedSource(currentSource) ||
            currentSource.GetLeftPart(UriPartial.Authority) != _origin)
            return Refuse("REFUSED_DOCUMENT_SCOPE", out status);
        if (!TryDecode<BrowserDomSnapshot>(result, out var snapshot) || snapshot is null || !Valid(snapshot))
            return Refuse("REFUSED_SNAPSHOT_CONTRACT", out status);
        if (snapshot.DocumentToken != DocumentToken || snapshot.Origin != _origin)
            return Refuse("REFUSED_DOCUMENT_SCOPE", out status);
        if (snapshot.TextIncluded != _textRequested)
            return Refuse("REFUSED_TEXT_SCOPE", out status);
        if (Current is { } prior && (snapshot.Revision <= prior.Revision || snapshot.RouteVersion < prior.RouteVersion ||
            snapshot.MutationVersion < prior.MutationVersion)) return Refuse("REFUSED_STALE_REVISION", out status);
        Drift = Compare(Current, snapshot);
        Current = snapshot;
        ObservedAtUtc = DateTimeOffset.UtcNow;
        State = status = "OBSERVED";
        return true;
    }

    public bool TryAcceptStageResult(string? value, out BrowserDomStageResult? result)
    {
        result = null;
        if (!IsConnected || !TryDecode<BrowserDomStageResult>(value, out var candidate) || candidate is null ||
            candidate.Schema != "suprachat-dom-stage/v1" || candidate.DocumentToken != DocumentToken ||
            candidate.Revision != Current!.Revision || candidate.SubmissionRequested ||
            candidate.Status is not ("STAGED_LOCAL_DRAFT" or "READBACK_MISMATCH" or "REFUSED_DOCUMENT_SCOPE" or
                "REFUSED_NAVIGATION_CHANGED" or "REFUSED_STALE_REVISION" or "REFUSED_TEXT_BOUNDARY" or
                "REFUSED_COMPOSER_AMBIGUOUS_OR_MISSING" or "REFUSED_COMPOSER_UNAVAILABLE" or
                "REFUSED_DRAFT_CHANGED" or "REFUSED_INPUT_CANCELLED" or "REFUSED_OBSERVATION_INCOMPLETE") ||
            candidate.Staged != (candidate.Status == "STAGED_LOCAL_DRAFT") ||
            candidate.CharacterCount is < 0 or > MaximumPromptBytes ||
            (candidate.Staged && candidate.Verification != "IMMEDIATE_DOM_READBACK_ONLY")) return false;
        result = candidate;
        return true;
    }

    private bool Refuse(string reason, out string status)
    {
        State = status = reason;
        return false;
    }

    private void RequireDocument()
    {
        if (DocumentToken is null) throw new InvalidOperationException("The page observer is disconnected.");
    }

    private bool AllowedSource(Uri source) => source.IsAbsoluteUri && string.IsNullOrEmpty(source.UserInfo) &&
        (_syntheticFixture ? source.Scheme == Uri.UriSchemeHttp && source.IsLoopback :
         _automationBrowser && source.Scheme == Uri.UriSchemeHttp && source.IsLoopback ||
         source.Scheme == Uri.UriSchemeHttps && source.IsDefaultPort && source.Host is "chatgpt.com" or "chat.openai.com");

    private static bool BoundedPrompt(string? value) => value is not null && value.Length <= MaximumPromptBytes &&
        Encoding.UTF8.GetByteCount(value) <= MaximumPromptBytes && !HasUnpairedSurrogate(value);

    private static bool HasUnpairedSurrogate(string value)
    {
        for (var index = 0; index < value.Length; index++)
        {
            if (char.IsHighSurrogate(value[index]))
            {
                if (++index == value.Length || !char.IsLowSurrogate(value[index])) return true;
            }
            else if (char.IsLowSurrogate(value[index])) return true;
        }
        return false;
    }

    private static bool TryDecode<T>(string? raw, out T? value)
    {
        value = default;
        if (string.IsNullOrEmpty(raw) || raw.Length > MaximumSnapshotBytes * 6 + 2) return false;
        try
        {
            using var outer = JsonDocument.Parse(raw, new JsonDocumentOptions { MaxDepth = 16 });
            var json = outer.RootElement.ValueKind == JsonValueKind.String ? outer.RootElement.GetString() : raw;
            if (json is null || Encoding.UTF8.GetByteCount(json) > MaximumSnapshotBytes) return false;
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 16 });
            if (!UniqueProperties(document.RootElement)) return false;
            value = JsonSerializer.Deserialize<T>(json, JsonOptions);
            return value is not null;
        }
        catch (Exception error) when (error is JsonException or NotSupportedException or ArgumentException) { return false; }
    }

    private static bool UniqueProperties(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in element.EnumerateObject())
                if (!names.Add(property.Name) || !UniqueProperties(property.Value)) return false;
        }
        else if (element.ValueKind == JsonValueKind.Array)
            foreach (var child in element.EnumerateArray()) if (!UniqueProperties(child)) return false;
        return true;
    }

    private static bool Valid(BrowserDomSnapshot snapshot)
    {
        if (snapshot.Schema != SnapshotSchema || snapshot.Status != "OBSERVED" || snapshot.DocumentToken is null ||
            snapshot.DocumentToken.Length != 32 || !snapshot.DocumentToken.All(c => char.IsAsciiHexDigit(c)) ||
            snapshot.Origin is null || snapshot.Origin.Length > 128 ||
            snapshot.Revision is < 1 or > MaximumJsInteger || snapshot.RouteVersion is < 1 or > MaximumJsInteger ||
            snapshot.MutationVersion is < 0 or > MaximumJsInteger || snapshot.Nodes is null || snapshot.Nodes.Count > 1024 ||
            snapshot.Messages is null || snapshot.Messages.Count > 64 || snapshot.Truncation is null ||
            snapshot.Limitations is null || snapshot.Limitations.Count is < 1 or > 16 ||
            snapshot.Limitations.Any(x => x is null || x.Length > 100 || x.Any(c => !(c is >= 'A' and <= 'Z' or '_'))) ||
            snapshot.StreamingState is not ("STREAMING_HINT_OBSERVED" or "IDLE_HINT_OBSERVED" or "UNKNOWN") ||
            snapshot.ScannedElements is < 0 or > 5000 || snapshot.ObservedRootCount is < 1 or > 64 ||
            snapshot.FrameCount is < 0 or > 5000 || snapshot.AccessibleFrameCount is < 0 or > 16 ||
            snapshot.InaccessibleFrameCount is < 0 or > 16 || snapshot.OpenShadowRootCount is < 0 or > 5000 ||
            snapshot.AccessibleFrameCount + snapshot.InaccessibleFrameCount > snapshot.FrameCount ||
            snapshot.ComposerCount is < 0 or > 5000 || (snapshot.ComposerCount == 1) != (snapshot.Composer is not null)) return false;
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in snapshot.Nodes)
            if (node is null || !Key(node.Key) || !keys.Add(node.Key) || node.Parent is null || node.Parent != "" && !Key(node.Parent) ||
                node.Tag is null || node.Tag.Length is < 1 or > 40 ||
                !node.Tag.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or ':') || !KnownRole(node.Role) ||
                node.Context is not ("top" or "frame") || node.Depth is < 0 or > 48 ||
                !Text(node.Name, 160, snapshot.TextIncluded) || !Text(node.Text, 128, snapshot.TextIncluded)) return false;
        foreach (var message in snapshot.Messages)
            if (message is null || !Key(message.Key) || message.Role is not ("user" or "assistant" or "tool" or "system") ||
                !Text(message.Text, 4096, snapshot.TextIncluded)) return false;
        if (snapshot.Composer is { } composer && (!Key(composer.Key) || composer.Tag is not ("textarea" or "div" or "p" or "section") ||
            (snapshot.TextIncluded ? composer.Value is null || composer.Value.Length > MaximumPromptBytes : composer.Value is not null))) return false;
        return true;
    }

    private static bool Key(string? value) => value is { Length: > 0 and <= 320 } &&
        value.All(c => c is >= '0' and <= '9' or 'd' or 's' or 'f' or '/');
    private static bool KnownRole(string? value) => value is "" or "button" or "link" or "textbox" or "checkbox" or
        "radio" or "combobox" or "listbox" or "option" or "heading" or "main" or "navigation" or "region" or
        "dialog" or "alert" or "status" or "log" or "list" or "listitem" or "tab" or "tabpanel" or "tablist" or
        "menu" or "menuitem" or "progressbar" or "img" or "form";
    private static bool Text(string? value, int maximum, bool included) => value is not null &&
        value.Length <= maximum && (included || value.Length == 0) && !HasUnpairedSurrogate(value);

    private static BrowserDomDrift Compare(BrowserDomSnapshot? prior, BrowserDomSnapshot current)
    {
        if (prior is null) return new("INITIAL_OBSERVATION", false, 0, 0, 0, false, null, current.Truncation.Any);
        if (prior.RouteVersion != current.RouteVersion)
            return new("NAVIGATION_CHANGED", true, 0, 0, 0, false, null, true);
        var before = prior.Nodes.ToDictionary(x => x.Key, StringComparer.Ordinal);
        var after = current.Nodes.ToDictionary(x => x.Key, StringComparer.Ordinal);
        var added = after.Keys.Count(key => !before.ContainsKey(key));
        var removed = before.Keys.Count(key => !after.ContainsKey(key));
        var changed = after.Count(pair => before.TryGetValue(pair.Key, out var old) &&
            (old with { Name = "", Text = "" }) != (pair.Value with { Name = "", Text = "" }));
        bool? content = prior.TextIncluded && current.TextIncluded
            ? !prior.Nodes.Select(x => (x.Key, x.Name, x.Text)).SequenceEqual(current.Nodes.Select(x => (x.Key, x.Name, x.Text))) ||
              !prior.Messages.SequenceEqual(current.Messages) || prior.Composer?.Value != current.Composer?.Value : null;
        return new(prior.TextIncluded == current.TextIncluded ? "SAME_DOCUMENT" : "TEXT_SCOPE_CHANGED", false,
            added, removed, changed, added + removed + changed > 0, content, prior.Truncation.Any || current.Truncation.Any);
    }
}
