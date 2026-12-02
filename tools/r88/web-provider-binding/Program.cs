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
bool Opaque(string? v) => v is {Length: > 0 and <= 64} &&
    v.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-' or '_');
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
    binding.Surface == ProviderSurface.Web && intended == ProviderSurface.Web &&
    Host(binding.ProviderId) is not null && binding.EndpointPolicyRef == binding.ProviderId + "-web" &&
    Opaque(boundProfile) && presentedProfile == boundProfile && OriginMatches(binding.ProviderId, target) &&
    ProviderAdmission.Evaluate(binding, Cap(binding, capability), operation).Admitted;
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
// Current RDTE operation lacks Surface. Explicit wrapper check above is required;
// demonstrate the gap without asserting the production core has this vulnerability.
Require(ProviderAdmission.Evaluate(a with { Surface = ProviderSurface.Api }, Cap(a), Op(a)).Admitted,
    "EXISTING_CONTRACT_SURFACE_NOT_IN_OPERATION");
Console.WriteLine($"PASS_SYNTHETIC_WEB_BINDING_ONLY checks={checks} providers=2 existing_surface_gap_observed=true live_network=false production_changed=false");
