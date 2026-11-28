using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SupraChat.Core;

public sealed record BrowserDomNode(string Key, string Parent, string Tag, string Role, string Context,
    int Depth, bool Editable, bool Disabled, bool Hidden, string Name, string Text)
{
    public string? Identity { get; init; }
    public string? ParentIdentity { get; init; }
    public BrowserDomLayout? Layout { get; init; }
}
public sealed record BrowserDomLayout(int X, int Y, int Width, int Height, bool InViewport, bool Clamped);
public sealed record BrowserDomDocumentState(string ReadyState, string VisibilityState, bool HasFocus,
    int ViewportWidth, int ViewportHeight, string? ActiveElementIdentity);
public sealed record BrowserDomFrame(string HostIdentity, string State, string? DocumentIdentity, string? ReadyState);
public sealed record BrowserDomShadowRoot(string HostIdentity, bool Observed, string Mode);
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
    int OpenShadowRootCount, BrowserDomTruncation Truncation, IReadOnlyList<string> Limitations)
{
    // Optional additive v1 fields: absent means unknown in older snapshots.
    public BrowserDomDocumentState? DocumentState { get; init; }
    public IReadOnlyList<BrowserDomFrame>? Frames { get; init; }
    public IReadOnlyList<BrowserDomShadowRoot>? ShadowRoots { get; init; }
}
public sealed record BrowserDomDrift(string Comparison, bool NavigationChanged, int AddedNodes,
    int RemovedNodes, int ChangedNodes, bool StructuralChanged, bool? ContentChanged, bool BoundedComparison)
{
    public string Correspondence { get; init; } = "TRAVERSAL_PATH";
    public int MovedNodes { get; init; }
    public int? LayoutChangedNodes { get; init; }
    public bool? LifecycleChanged { get; init; }
    public bool? FrameDocumentsChanged { get; init; }
    public bool? ShadowRootsChanged { get; init; }
}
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
        var identities = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in snapshot.Nodes)
            if (node is null || !Key(node.Key) || !keys.Add(node.Key) || node.Parent is null || node.Parent != "" && !Key(node.Parent) ||
                node.Tag is null || node.Tag.Length is < 1 or > 40 ||
                !node.Tag.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or ':') || !KnownRole(node.Role) ||
                node.Context is not ("top" or "frame") || node.Depth is < 0 or > 48 ||
                !Text(node.Name, 160, snapshot.TextIncluded) || !Text(node.Text, 128, snapshot.TextIncluded) ||
                (node.Identity is not null && (!ObjectIdentity(node.Identity) || !identities.Add(node.Identity))) ||
                (node.ParentIdentity is not null && node.ParentIdentity != "" && !ObjectIdentity(node.ParentIdentity)) ||
                (node.Identity is null) != (node.ParentIdentity is null) || !ValidLayout(node.Layout)) return false;
        foreach (var message in snapshot.Messages)
            if (message is null || !Key(message.Key) || message.Role is not ("user" or "assistant" or "tool" or "system") ||
                !Text(message.Text, 4096, snapshot.TextIncluded)) return false;
        if (snapshot.Composer is { } composer && (!Key(composer.Key) || composer.Tag is not ("textarea" or "div" or "p" or "section") ||
            (snapshot.TextIncluded ? composer.Value is null || composer.Value.Length > MaximumPromptBytes : composer.Value is not null))) return false;
        if (snapshot.DocumentState is { } state && (!ReadyState(state.ReadyState) || state.VisibilityState is not ("visible" or "hidden") ||
            state.ViewportWidth is < 0 or > 16777216 || state.ViewportHeight is < 0 or > 16777216 ||
            state.ActiveElementIdentity is not null && !ObjectIdentity(state.ActiveElementIdentity))) return false;
        if (snapshot.Frames is { } frames && (frames.Count > 16 || frames.Count > snapshot.FrameCount ||
            frames.Any(frame => frame is null || !ObjectIdentity(frame.HostIdentity) ||
                frame.State is not ("SAME_ORIGIN_OBSERVED" or "INACCESSIBLE") ||
                (frame.State == "SAME_ORIGIN_OBSERVED" ? !ObjectIdentity(frame.DocumentIdentity) || !ReadyState(frame.ReadyState) :
                    frame.DocumentIdentity is not null || frame.ReadyState is not null)) ||
            frames.Select(frame => frame.HostIdentity).Distinct(StringComparer.Ordinal).Count() != frames.Count)) return false;
        if (snapshot.ShadowRoots is { } shadows && (shadows.Count > 64 || shadows.Count > snapshot.OpenShadowRootCount ||
            shadows.Any(shadow => shadow is null || !ObjectIdentity(shadow.HostIdentity) || shadow.Mode != "OPEN") ||
            shadows.Select(shadow => shadow.HostIdentity).Distinct(StringComparer.Ordinal).Count() != shadows.Count)) return false;
        return true;
    }

    private static bool ReadyState(string? value) => value is "loading" or "interactive" or "complete";
    private static bool ObjectIdentity(string? value) => value is { Length: > 1 and <= 17 } && value[0] == 'n' &&
        value[1] is >= '1' and <= '9' && value.AsSpan(1).IndexOfAnyExceptInRange('0', '9') < 0 &&
        long.TryParse(value.AsSpan(1), out var number) && number <= MaximumJsInteger;
    private static bool ValidLayout(BrowserDomLayout? layout) => layout is null ||
        layout.X is >= -16777216 and <= 16777216 && layout.Y is >= -16777216 and <= 16777216 &&
        layout.Width is >= 0 and <= 16777216 && layout.Height is >= 0 and <= 16777216 &&
        (!layout.InViewport || layout.Width > 0 && layout.Height > 0);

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
        var objectIdentity = prior.Nodes.Count > 0 && current.Nodes.Count > 0 &&
            prior.Nodes.All(node => node.Identity is not null) && current.Nodes.All(node => node.Identity is not null);
        var before = prior.Nodes.ToDictionary(x => objectIdentity ? x.Identity! : x.Key, StringComparer.Ordinal);
        var after = current.Nodes.ToDictionary(x => objectIdentity ? x.Identity! : x.Key, StringComparer.Ordinal);
        var added = after.Keys.Count(key => !before.ContainsKey(key));
        var removed = before.Keys.Count(key => !after.ContainsKey(key));
        var changed = after.Count(pair => before.TryGetValue(pair.Key, out var old) &&
            Structure(old, objectIdentity) != Structure(pair.Value, objectIdentity));
        var moved = objectIdentity ? after.Count(pair => before.TryGetValue(pair.Key, out var old) &&
            (old.ParentIdentity != pair.Value.ParentIdentity || old.Key != pair.Value.Key)) : 0;
        var layoutsKnown = prior.Nodes.All(node => node.Layout is not null) && current.Nodes.All(node => node.Layout is not null);
        int? layoutChanges = layoutsKnown ? after.Count(pair => before.TryGetValue(pair.Key, out var old) && old.Layout != pair.Value.Layout) : null;
        bool? content = prior.TextIncluded && current.TextIncluded
            ? after.Any(pair => before.TryGetValue(pair.Key, out var old)
                  ? old.Name != pair.Value.Name || old.Text != pair.Value.Text
                  : pair.Value.Name.Length > 0 || pair.Value.Text.Length > 0) ||
              before.Any(pair => !after.ContainsKey(pair.Key) && (pair.Value.Name.Length > 0 || pair.Value.Text.Length > 0)) ||
              !MessageContents(prior, objectIdentity).SequenceEqual(MessageContents(current, objectIdentity)) ||
              prior.Composer?.Value != current.Composer?.Value : null;
        return new(prior.TextIncluded == current.TextIncluded ? "SAME_DOCUMENT" : "TEXT_SCOPE_CHANGED", false,
            added, removed, changed, added + removed + changed + moved > 0, content, prior.Truncation.Any || current.Truncation.Any)
        {
            Correspondence = objectIdentity ? "DOCUMENT_OBJECT_IDENTITY" : "TRAVERSAL_PATH", MovedNodes = moved,
            LayoutChangedNodes = layoutChanges,
            LifecycleChanged = prior.DocumentState is not null && current.DocumentState is not null
                ? prior.DocumentState != current.DocumentState : null,
            FrameDocumentsChanged = prior.Frames is not null && current.Frames is not null
                ? !prior.Frames.SequenceEqual(current.Frames) : null,
            ShadowRootsChanged = prior.ShadowRoots is not null && current.ShadowRoots is not null
                ? !prior.ShadowRoots.SequenceEqual(current.ShadowRoots) : null
        };
    }

    private static BrowserDomNode Structure(BrowserDomNode node, bool objectIdentity) => node with
    {
        Name = "", Text = "", Layout = null, Identity = null, ParentIdentity = null,
        Key = objectIdentity ? "" : node.Key, Parent = objectIdentity ? "" : node.Parent, Depth = objectIdentity ? 0 : node.Depth
    };

    private static IEnumerable<(string, string, string)> MessageContents(BrowserDomSnapshot snapshot, bool objectIdentity) =>
        snapshot.Messages.Select(message => (objectIdentity
            ? snapshot.Nodes.FirstOrDefault(node => node.Key == message.Key)?.Identity ?? message.Key : message.Key,
            message.Role, message.Text));
}
