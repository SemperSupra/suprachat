using SupraChat.ProviderContracts;

// Pure helpers shared by the disposable route and checkpoint fixtures.
internal static class SyntheticWorkspaceRouting
{
    private const string digest = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

    public static ProviderCapabilities Cap(ProviderBinding x, CapabilityState state = CapabilityState.Supported) =>
        new(ProviderAdmission.CapabilitiesSchema, x.ProviderId, x.CapabilityRevision,
            new Dictionary<string, CapabilityState>(StringComparer.Ordinal) { ["synthetic-observe"] = state });
    public static ProviderOperation Op(ProviderBinding x) => new(ProviderAdmission.OperationSchema, "op-1",
        x.SessionId, x.BindingId, x.ProviderId, x.AccountRef, x.ModelRef, x.EndpointPolicyRef,
        x.CapabilityRevision, x.AuthGeneration, x.SessionEpoch, x.BindingRevision, x.AdapterVersion,
        "synthetic-observe", digest);
    public static string? Host(string id) => id switch { "chatgpt" => "chatgpt.com", "gemini" => "gemini.google.com", _ => null };
    public static bool OriginMatches(string provider, string target)
    {
        if (Host(provider) is not string host || target.Any(c => char.IsControl(c) || char.IsWhiteSpace(c) || c == '\\'))
            return false;
        return Uri.TryCreate(target, UriKind.Absolute, out var u) &&
            u.Scheme == "https" && u.IsDefaultPort && u.UserInfo.Length == 0 &&
            u.HostNameType == UriHostNameType.Dns && u.IdnHost.Equals(host, StringComparison.OrdinalIgnoreCase);
    }

    // A selection generation belongs to the host, separately from the durable binding
    // revision. It fences notifications from an earlier selection even after A -> B -> A.
    public static WorkspaceRoute Home(WorkspaceSelection selection)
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

    public static WorkspaceRoute Observe(WorkspaceSelection selection, WorkspaceObservation observation)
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

    // Restored fields describe identity only. The disposable caller supplies a
    // separate current selection and complete live binding before route resolution.
    public static WorkspaceRoute ResolveRestored(RestoredWorkspaceIdentity restored, WorkspaceSelection? authority,
        WorkspaceObservation? observation = null)
    {
        if (authority?.Binding is not { } binding)
            return new("LIVE_AUTHORITY_REQUIRED");
        if (authority.SessionId != restored.SessionId || binding.SessionId != restored.SessionId ||
            binding.ProviderId != restored.ProviderId || binding.AccountRef != restored.AccountRef ||
            binding.WebProfileRef != restored.WebProfileRef)
            return new("RESTORED_BINDING_MISMATCH");

        return observation is null ? Home(authority) : Observe(authority, observation);
    }
}

internal sealed record WorkspaceSelection(string SessionId, long Generation, ProviderBinding? Binding,
    bool LegacyChatGptProvenance = false);
internal sealed record WorkspaceObservation(long SelectionGeneration, ProviderOperation Operation, string Target);
internal sealed record WorkspaceRoute(string Code, string? Target = null, string? WebProfileRef = null);
internal sealed record RestoredWorkspaceIdentity(
    string SessionId, string ProviderId, string AccountRef, string WebProfileRef);
