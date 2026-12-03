using SupraChat.ProviderContracts;

// #281: standalone synthetic shaping; not a production registry or WebUI adapter.
// Exact provider origin policy is a proposed fixture, not evidence of vendor support.
int checks = 0;
void Require(bool condition, string name)
{
    if (!condition) throw new InvalidOperationException(name);
    checks++;
}
const string digest = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
const string schema = "suprachat-web-binding-probe/v1";
var a = new ProviderBinding(ProviderAdmission.BindingSchema, "bind-a", "session-a",
    "chatgpt", ProviderSurface.Web, "acct-a", "web-default", "chatgpt-web", "caps-v1", 1, 1, 1, "probe-v1");
var b = a with { BindingId = "bind-b", SessionId = "session-b", ProviderId = "gemini",
    AccountRef = "acct-b", EndpointPolicyRef = "gemini-web" };
ProviderCapabilities Cap(ProviderBinding x, CapabilityState state = CapabilityState.Supported) =>
    new(ProviderAdmission.CapabilitiesSchema, x.ProviderId, x.CapabilityRevision,
        new Dictionary<string, CapabilityState>(StringComparer.Ordinal) { ["synthetic-observe"] = state });
ProviderOperation Op(ProviderBinding x) => new(ProviderAdmission.OperationSchema, "op-1",
    x.SessionId, x.BindingId, x.ProviderId, x.AccountRef, x.ModelRef, x.EndpointPolicyRef,
    x.CapabilityRevision, x.AuthGeneration, x.SessionEpoch, x.BindingRevision, x.AdapterVersion,
    "synthetic-observe", digest);
string? Host(string id) => id switch { "chatgpt" => "chatgpt.com", "gemini" => "gemini.google.com", _ => null };
bool OriginMatches(string provider, string target)
{
    if (Host(provider) is not string host || target.Any(c => char.IsControl(c) || char.IsWhiteSpace(c) || c == '\\'))
        return false;
    return Uri.TryCreate(target, UriKind.Absolute, out var u) &&
        u.Scheme == "https" && u.IsDefaultPort && u.UserInfo.Length == 0 &&
        u.HostNameType == UriHostNameType.Dns && u.IdnHost.Equals(host, StringComparison.OrdinalIgnoreCase);
}
bool WebObserve(ProviderBinding binding, ProviderOperation operation, ProviderSurface intended,
    string target, string boundProfile, string presentedProfile, CapabilityState capability = CapabilityState.Supported) =>
    binding.Surface == ProviderSurface.Web &&
    Host(binding.ProviderId) is not null && binding.EndpointPolicyRef == binding.ProviderId + "-web" &&
    OriginMatches(binding.ProviderId, target) &&
    ProviderAdmission.Evaluate(
        binding with { Schema = ProviderAdmission.BindingSchemaV2, WebProfileRef = boundProfile },
        Cap(binding, capability),
        operation with
        {
            Schema = ProviderAdmission.OperationSchemaV2,
            IntendedSurface = intended,
            WebProfileRef = presentedProfile
        }).Admitted;
string? Migrate(string sourceSchema, string? provider, bool knownChatGptProvenance) =>
    sourceSchema switch {
        "legacy-chatgpt/v1" when provider is null && knownChatGptProvenance => "chatgpt",
        schema when provider is not null && Host(provider) is not null => provider,
        _ => null
    };
// Fixture collision identity: no global remote conversation ID and no account-free key.
(string, string, string, string) ConversationKey(ProviderBinding x, string profile, string remote) =>
    (x.ProviderId, x.AccountRef, profile, remote);

Require(WebObserve(a, Op(a), ProviderSurface.Web, "https://chatgpt.com/c/fixture", "profile-a", "profile-a"), "CHATGPT_SYNTHETIC");
Require(WebObserve(b, Op(b), ProviderSurface.Web, "https://gemini.google.com/app/fixture", "profile-b", "profile-b"), "GEMINI_SYNTHETIC");
Require(!WebObserve(a, Op(b), ProviderSurface.Web, "https://chatgpt.com/", "profile-a", "profile-a"), "CROSS_PROVIDER_OPERATION");
Require(!WebObserve(a, Op(a), ProviderSurface.Web, "https://gemini.google.com/", "profile-a", "profile-a"), "CROSS_PROVIDER_ORIGIN");
Require(!WebObserve(a, Op(a), ProviderSurface.Web, "https://chatgpt.com/", "profile-a", "profile-b"), "PROFILE_MISMATCH");
Require(!WebObserve(a, Op(a) with { AccountRef = "acct-b" }, ProviderSurface.Web, "https://chatgpt.com/", "profile-a", "profile-a"), "ACCOUNT_MISMATCH");
Require(!WebObserve(a, Op(a) with { SessionEpoch = 2 }, ProviderSurface.Web, "https://chatgpt.com/", "profile-a", "profile-a"), "STALE_EPOCH");
Require(!WebObserve(a, Op(a) with { AuthGeneration = 2 }, ProviderSurface.Web, "https://chatgpt.com/", "profile-a", "profile-a"), "STALE_AUTH");
Require(!WebObserve(a, Op(a) with { BindingRevision = 2 }, ProviderSurface.Web, "https://chatgpt.com/", "profile-a", "profile-a"), "STALE_BINDING");
Require(!WebObserve(a, Op(a), ProviderSurface.Api, "https://chatgpt.com/", "profile-a", "profile-a"), "CROSS_SURFACE_INTENT");
Require(!WebObserve(a with { Surface = ProviderSurface.Api }, Op(a), ProviderSurface.Web, "https://chatgpt.com/", "profile-a", "profile-a"), "CROSS_SURFACE_BINDING");
Require(!WebObserve(b, Op(b), ProviderSurface.Web, "https://gemini.google.com/", "profile-b", "profile-b", CapabilityState.Unknown), "UNKNOWN_CAPABILITY");
Require(!WebObserve(b, Op(b), ProviderSurface.Web, "https://gemini.google.com/", "profile-b", "profile-b", CapabilityState.Unsupported), "UNSUPPORTED_CAPABILITY");
var wrong = a with { EndpointPolicyRef = "gemini-web" };
Require(!WebObserve(wrong, Op(wrong), ProviderSurface.Web, "https://chatgpt.com/", "profile-a", "profile-a"), "WRONG_POLICY");
foreach (var url in new[] {"http://chatgpt.com/", "https://chatgpt.com.evil.example/", "https://chatgpt.com@evil.example/",
    "https://evil.example@chatgpt.com/", "https://chatgpt.com:444/", "https://chatgpt.com./",
    "https://chatgpt.com\\@evil.example/", "https://chatgpt.com/\n", "https://accounts.google.com/", "file:///tmp/x"})
    Require(!OriginMatches("chatgpt", url), "REFUSE_NONEXACT_ORIGIN");
Require(!OriginMatches("future", "https://chatgpt.com/"), "UNKNOWN_PROVIDER");
Require(Migrate("legacy-chatgpt/v1", null, true) == "chatgpt", "KNOWN_LEGACY");
Require(Migrate("legacy-chatgpt/v1", null, false) is null, "AMBIGUOUS_LEGACY");
Require(Migrate("legacy-chatgpt/v1", "gemini", true) is null, "CONTRADICTORY_LEGACY");
Require(Migrate(schema, "gemini", false) == "gemini", "EXPLICIT_PROVIDER");
Require(Migrate(schema, "future", true) is null, "UNKNOWN_EXPLICIT_PROVIDER");
Require(Migrate("future-schema", "chatgpt", true) is null, "FUTURE_SCHEMA");
Require(ConversationKey(a, "profile-a", "fixture") != ConversationKey(b, "profile-b", "fixture"), "PROVIDER_COLLISION");
Require(ConversationKey(a, "profile-a", "fixture") != ConversationKey(a with { AccountRef = "acct-b" }, "profile-a", "fixture"), "ACCOUNT_COLLISION");
Require(ConversationKey(a, "profile-a", "fixture") != ConversationKey(a, "profile-b", "fixture"), "PROFILE_COLLISION");
// Preserve historical v1 behavior for its fixtures. WebObserve above exercises v2.
Require(ProviderAdmission.Evaluate(a with { Surface = ProviderSurface.Api }, Cap(a), Op(a)).Admitted,
    "EXISTING_CONTRACT_SURFACE_NOT_IN_OPERATION");
// A selection generation belongs to the host, separately from the durable binding
// revision. It fences notifications from an earlier selection even after A -> B -> A.
WorkspaceRoute Home(WorkspaceSelection selection)
{
    if (selection.Generation <= 0 || string.IsNullOrWhiteSpace(selection.SessionId))
        return new("INVALID_SELECTION");
    if (selection.Binding is not { } binding)
        return selection.LegacyChatGptProvenance
            ? new("LEGACY_HOME_ONLY", "https://chatgpt.com/")
            : new("BINDING_REQUIRED");

    if (binding.Schema != ProviderAdmission.BindingSchemaV2 || binding.Surface != ProviderSurface.Web ||
        binding.SessionId != selection.SessionId || binding.EndpointPolicyRef != binding.ProviderId + "-web" ||
        Host(binding.ProviderId) is not string host)
        return new("BINDING_NOT_ROUTABLE");

    // Validate the same complete, synthetic Web binding used for observations.
    var validation = ProviderAdmission.Evaluate(binding, Cap(binding), Op(binding) with
    {
        Schema = ProviderAdmission.OperationSchemaV2,
        IntendedSurface = ProviderSurface.Web,
        WebProfileRef = binding.WebProfileRef
    });
    return validation.Admitted
        ? new("HOME_ROUTE", $"https://{host}/", binding.WebProfileRef)
        : new(validation.Code);
}

WorkspaceRoute Observe(WorkspaceSelection selection, WorkspaceObservation observation)
{
    if (selection.Generation != observation.SelectionGeneration)
        return new("STALE_SELECTION");
    var route = Home(selection);
    if (route.Code != "HOME_ROUTE" || selection.Binding is not { } binding)
        return new(route.Code == "LEGACY_HOME_ONLY" ? "BINDING_REQUIRED" : route.Code);
    var admission = ProviderAdmission.Evaluate(binding, Cap(binding), observation.Operation);
    if (!admission.Admitted)
        return new(admission.Code);
    if (!OriginMatches(binding.ProviderId, observation.Target))
        return new("ORIGIN_REFUSED");
    return new("OBSERVATION_ROUTE", observation.Target, route.WebProfileRef);
}

var webA = a with { Schema = ProviderAdmission.BindingSchemaV2, WebProfileRef = "profile-a" };
var webB = b with { Schema = ProviderAdmission.BindingSchemaV2, WebProfileRef = "profile-b" };
var selectedA = new WorkspaceSelection(webA.SessionId, 1, webA);
var selectedB = new WorkspaceSelection(webB.SessionId, 2, webB);
var reselectedA = selectedA with { Generation = 3 };
ProviderOperation WebIntent(ProviderBinding binding) => Op(binding) with
{
    Schema = ProviderAdmission.OperationSchemaV2,
    IntendedSurface = ProviderSurface.Web,
    WebProfileRef = binding.WebProfileRef
};
var eventA = new WorkspaceObservation(1, WebIntent(webA), "https://chatgpt.com/c/fixture");
var eventB = new WorkspaceObservation(2, WebIntent(webB), "https://gemini.google.com/app/fixture");
var legacy = new WorkspaceSelection("legacy-a", 1, null, LegacyChatGptProvenance: true);
var routeStart = checks;

Require(Home(selectedA) == new WorkspaceRoute("HOME_ROUTE", "https://chatgpt.com/", "profile-a"), "SELECTED_CHATGPT_HOME");
Require(Home(selectedB) == new WorkspaceRoute("HOME_ROUTE", "https://gemini.google.com/", "profile-b"), "SELECTED_GEMINI_HOME");
Require(Home(selectedA with { SessionId = webB.SessionId }).Code == "BINDING_NOT_ROUTABLE", "FOREIGN_BINDING_HOME");
Require(Home(selectedA with { Binding = webA with { ProviderId = "future" } }).Code == "BINDING_NOT_ROUTABLE", "UNKNOWN_PROVIDER_HOME");
Require(Home(selectedA with { Binding = webA with { WebProfileRef = null } }).Code == "INVALID_WEB_PROFILE", "NO_PROFILE_HOME");
Require(Home(selectedA with { Generation = 0 }).Code == "INVALID_SELECTION", "INVALID_SELECTION_GENERATION");
Require(Home(legacy) == new WorkspaceRoute("LEGACY_HOME_ONLY", "https://chatgpt.com/"), "UNBOUND_LEGACY_HOME");
Require(Home(legacy with { LegacyChatGptProvenance = false }).Code == "BINDING_REQUIRED", "AMBIGUOUS_LEGACY_REFUSED");
Require(Observe(legacy, eventA).Code == "BINDING_REQUIRED", "LEGACY_CANNOT_OBSERVE");
Require(Observe(selectedA, eventA) == new WorkspaceRoute("OBSERVATION_ROUTE", eventA.Target, "profile-a"), "A_OBSERVATION");
Require(Observe(selectedB, eventB) == new WorkspaceRoute("OBSERVATION_ROUTE", eventB.Target, "profile-b"), "B_OBSERVATION");
Require(Observe(selectedB, eventA).Code == "STALE_SELECTION", "PREVIOUS_TAB_EVENT_REFUSED");
Require(Observe(reselectedA, eventA).Code == "STALE_SELECTION", "RETURN_TO_TAB_STILL_FENCES_OLD_EVENT");
Require(Observe(reselectedA, eventA with { SelectionGeneration = 3 }).Code == "OBSERVATION_ROUTE", "CURRENT_RESELECTED_EVENT");
Require(Observe(selectedB, eventA with { SelectionGeneration = 2 }).Code == "WEB_PROFILE_MISMATCH", "STAMP_CANNOT_REBIND_PROFILE");
Require(Observe(selectedB, eventA with
{
    SelectionGeneration = 2,
    Operation = eventA.Operation with { WebProfileRef = webB.WebProfileRef }
}).Code == "IDENTITY_OR_SESSION_MISMATCH", "STAMP_AND_PROFILE_CANNOT_REBIND_SESSION");
Require(Observe(selectedA, eventA with { Operation = eventA.Operation with { WebProfileRef = "profile-b" } }).Code == "WEB_PROFILE_MISMATCH", "OTHER_PROFILE_REFUSED");
Require(Observe(selectedA, eventA with { Operation = eventA.Operation with { IntendedSurface = ProviderSurface.Api } }).Code == "SURFACE_MISMATCH", "API_EVENT_REFUSED");
Require(Observe(selectedA, eventA with { Operation = eventA.Operation with { BindingRevision = 2 } }).Code == "STALE_GENERATION", "STALE_BINDING_REVISION");
Require(Observe(selectedA, eventA with { Operation = eventA.Operation with { AuthGeneration = 2 } }).Code == "STALE_GENERATION", "STALE_AUTH_GENERATION");
Require(Observe(selectedA, eventA with { Operation = eventA.Operation with { SessionEpoch = 2 } }).Code == "STALE_GENERATION", "STALE_SESSION_EPOCH");
Require(Observe(selectedB, eventB with { Target = "https://accounts.google.com/" }) == new WorkspaceRoute("ORIGIN_REFUSED"), "LOGIN_ORIGIN_NOT_OBSERVER");
Require(Observe(selectedA, eventA with { Target = "https://chatgpt.com.evil.example/" }) == new WorkspaceRoute("ORIGIN_REFUSED"), "HOST_SUFFIX_NOT_OBSERVER");

Console.WriteLine($"PASS_SYNTHETIC_WORKSPACE_ROUTE checks={checks - routeStart} live_network=false browser_opened=false");
Console.WriteLine($"PASS_SYNTHETIC_WEB_BINDING_ONLY checks={checks} providers=2 v2_surface_profile_enforced=true legacy_v1_surface_gap_observed=true live_network=false production_changed=false");

internal sealed record WorkspaceSelection(string SessionId, long Generation, ProviderBinding? Binding,
    bool LegacyChatGptProvenance = false);
internal sealed record WorkspaceObservation(long SelectionGeneration, ProviderOperation Operation, string Target);
internal sealed record WorkspaceRoute(string Code, string? Target = null, string? WebProfileRef = null);
