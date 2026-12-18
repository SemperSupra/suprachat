namespace SupraChat.Core;

// Typed, metadata-only observations for three audiences. This projection does not
// observe provider internals, authenticate producers or create a session ledger.
public enum UsageSurface { Plugin, Skill, BrowserUi, Conversation }
public enum UsageEventKind
{
    PluginDiscovered, PluginConnectionRequested, PluginConnectionReady,
    PluginAuthorizationRequired, PluginToolRequested, PluginToolStarted,
    PluginToolReturned, PluginToolFailed, PluginEffectVerified,
    SkillAvailable, SkillSelectionDeclared, SkillLoadRequested,
    SkillContentRead, SkillApplicationDeclared, SkillOutcomeEvaluated,
    UiInputObserved, UiFirstOutputVisible, UiToolStatusVisible,
    UiOutputQuiet, UiComposerReady,
    TurnReplyPrepared, TurnDeliveredClaimed, TurnAwaitingUserClaimed
}
public enum UsageTraceMatch { NoTraceReference, TraceReferencePresent, TraceReferenceAbsent }

// Opaque, caller-supplied handles. No plugin names, skill text, prompts, tool
// arguments, result bodies, cookies, account identifiers or URLs.
public sealed record UsageObservation(
    Guid EventId, Guid SessionId, Guid AttemptId, Guid ProducerIncarnation,
    Guid ResourceAlias, Guid CorrelationId, UsageSurface Surface, UsageEventKind Kind,
    DateTimeOffset ObservedAtUtc, long? TraceGlobalSequence = null,
    string? EvidenceSha256 = null, Guid? TraceHostRunId = null);

public sealed record UsageCorrelatedEvent(UsageObservation Observation, UsageTraceMatch TraceMatch);

// A source-only presentation. The caller must independently verify authority,
// authenticated provenance, exact source and DLE postconditions before acceptance.
public sealed record UsageCorrelationPage(
    Guid SessionId, IReadOnlyList<UsageCorrelatedEvent> Events, bool TraceCaptureGap,
    long TraceEvictedEvents)
{
    public string Schema => "suprachat-usage-correlation/v1";
    public string Completeness => "UNKNOWN";
    public string EvidenceGrade => "CALLER_SUPPLIED_NOT_ATTESTED";
    public bool CanAuthorizeEffects => false;
    public bool CanProveSkillRouting => false;
    public bool CanProveProviderInternals => false;
}

public static class UsageCorrelationProjection
{
    private const int MaximumEvents = 64;

    public static UsageCorrelationPage Project(
        Guid admittedSessionId, TracePage trace, IReadOnlyList<UsageObservation> observations)
    {
        ArgumentNullException.ThrowIfNull(trace);
        ArgumentNullException.ThrowIfNull(observations);
        // The real receiver must authenticate the session and trace capability.
        // This pure function checks consistency, not caller identity.
        if (admittedSessionId == Guid.Empty || trace.SessionId != admittedSessionId)
            throw new UnauthorizedAccessException("USAGE_TRACE_SESSION_MISMATCH");
        // Apply the shared page-structure oracle before joining global sequence handles.
        // This is consistency only, not host/source authentication or causal proof.
        if (!TracePageStructure.IsConsistent(trace))
            throw new ArgumentException("UNTRUSTED_TRACE_PAGE", nameof(trace));
        if (observations.Count > MaximumEvents)
            throw new ArgumentOutOfRangeException(nameof(observations), "USAGE_PAGE_TOO_LARGE");

        // A numeric global sequence is unique only within one TraceNormalizer host run.
        // A restarted producer can reuse the same session and sequence values.
        var traceHostRunId = trace.Events.Count == 0 ? Guid.Empty : trace.Events[0].HostRunId;
        var traceSequences = trace.Events.Select(e => e.GlobalSequence).ToHashSet();
        var seen = new HashSet<Guid>();
        var output = new List<UsageCorrelatedEvent>(observations.Count);
        foreach (var observation in observations)
        {
            if (observation is null || observation.SessionId != admittedSessionId ||
                observation.EventId == Guid.Empty || observation.AttemptId == Guid.Empty ||
                observation.ProducerIncarnation == Guid.Empty || observation.ResourceAlias == Guid.Empty ||
                observation.CorrelationId == Guid.Empty || observation.ObservedAtUtc.Offset != TimeSpan.Zero ||
                !Enum.IsDefined(observation.Surface) || !Enum.IsDefined(observation.Kind) ||
                !MatchesSurface(observation.Surface, observation.Kind) ||
                observation.TraceGlobalSequence is <= 0 ||
                observation.TraceGlobalSequence.HasValue != observation.TraceHostRunId.HasValue ||
                observation.TraceHostRunId == Guid.Empty ||
                !ValidDigest(observation.EvidenceSha256) ||
                (RequiresDigest(observation.Kind) && observation.EvidenceSha256 is null) ||
                !seen.Add(observation.EventId))
                throw new ArgumentException("INVALID_USAGE_OBSERVATION", nameof(observations));

            var link = observation.TraceGlobalSequence is not { } traceSequence
                ? UsageTraceMatch.NoTraceReference
                : observation.TraceHostRunId != traceHostRunId || !traceSequences.Contains(traceSequence)
                    ? UsageTraceMatch.TraceReferenceAbsent
                    : UsageTraceMatch.TraceReferencePresent;
            output.Add(new UsageCorrelatedEvent(observation, link));
        }
        // Display ordering is not causality: cross-process clocks may differ.
        return new UsageCorrelationPage(admittedSessionId, Array.AsReadOnly(output
            .OrderBy(x => x.Observation.ObservedAtUtc)
            .ThenBy(x => x.Observation.EventId).ToArray()),
            trace.CaptureGap, trace.TotalEvictedEvents);
    }

    private static bool ValidDigest(string? digest) => digest is null ||
        digest.Length == 64 && digest.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static bool RequiresDigest(UsageEventKind kind) => kind is
        UsageEventKind.SkillContentRead or UsageEventKind.PluginEffectVerified;

    private static bool MatchesSurface(UsageSurface surface, UsageEventKind kind) =>
        surface switch
        {
            UsageSurface.Plugin => kind is >= UsageEventKind.PluginDiscovered
                and <= UsageEventKind.PluginEffectVerified,
            UsageSurface.Skill => kind is >= UsageEventKind.SkillAvailable
                and <= UsageEventKind.SkillOutcomeEvaluated,
            UsageSurface.BrowserUi => kind is >= UsageEventKind.UiInputObserved
                and <= UsageEventKind.UiComposerReady,
            UsageSurface.Conversation => kind is >= UsageEventKind.TurnReplyPrepared
                and <= UsageEventKind.TurnAwaitingUserClaimed,
            _ => false
        };
}
