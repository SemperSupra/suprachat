namespace SupraChat.Core;

// A bounded, transparent abstraction of the observable input-output relation.
// It deliberately does not claim to reconstruct inaccessible implementation
// internals, access credentials, execute probes or authorize any side effect.
public enum BlackBoxSurface { PluginTool, SkillInventory, SkillInstructions }
public enum BlackBoxOperation { FetchResource, EnumerateCapabilities, ReadInstructions, InvokeTool }
public enum BlackBoxInputClass
{
    PinnedExisting, CurrentExisting, MissingResource, ValidParameters,
    MalformedParameters, Unknown
}
public enum BlackBoxOutputClass
{
    Success, NotFound, InvalidInput, PermissionDenied, Unavailable, Timeout, Unknown
}
public enum BlackBoxModelStatus
{
    OneObservation, RepeatedOutcomeClass, RepeatedExactFingerprint,
    ConflictingObservedOutputs, InsufficientInputClassification
}
public enum BlackBoxSuggestedProbe
{
    ReplicateReadOnly, ProbeAuthorizedIndependentSession,
    ControlMissingInputDimensions, ClassifyInputsBeforeTesting
}

public sealed record BlackBoxProbe(
    Guid ProbeId,
    Guid SubjectAlias,
    Guid EnvironmentAlias,
    Guid SessionAlias,
    BlackBoxSurface Surface,
    BlackBoxOperation Operation,
    BlackBoxInputClass InputClass,
    BlackBoxOutputClass OutputClass,
    DateTimeOffset ObservedAtUtc,
    string? ResultFingerprint = null);

public sealed record BlackBoxBehaviorClass(
    Guid SubjectAlias,
    Guid EnvironmentAlias,
    BlackBoxSurface Surface,
    BlackBoxOperation Operation,
    BlackBoxInputClass InputClass,
    int Samples,
    int DistinctSessions,
    BlackBoxModelStatus Status,
    BlackBoxSuggestedProbe SuggestedProbe,
    IReadOnlyList<BlackBoxOutputClass> ObservedOutcomes,
    IReadOnlyList<Guid> WitnessProbeIds)
{
    public string Mechanism => "INTERNAL_IMPLEMENTATION_UNKNOWN";
    public string EvidenceGrade => "CALLER_SUPPLIED_NOT_ATTESTED";
    public bool CanAuthorizeEffects => false;
    public bool ProvesCacheOrStatelessness => false;
    public bool ProvesClientSkillSelection => false;
}

public sealed record BlackBoxBehaviorReport(IReadOnlyList<BlackBoxBehaviorClass> Classes)
{
    public string Schema => "suprachat-behavior-inference/v1";
    public string InternalCausalModel => "NOT_IDENTIFIED_BY_IO_ONLY";
    public string Completeness => "BOUNDED_SAMPLE";
}

// A partial deterministic Mealy-like observational abstraction, not a learned
// internal automaton: unmodeled context, mutable upstream state, nondeterminism,
// and provider/harness caches remain competing explanations.
public static class BlackBoxBehaviorInference
{
    public const int MaximumObservations = 64;

    public static BlackBoxBehaviorReport Infer(IReadOnlyList<BlackBoxProbe> probes)
    {
        ArgumentNullException.ThrowIfNull(probes);
        if (probes.Count > MaximumObservations)
            throw new ArgumentOutOfRangeException(nameof(probes), "PROBE_SAMPLE_LIMIT");
        var seen = new HashSet<Guid>();
        foreach (var probe in probes)
        {
            if (probe is null || probe.ProbeId == Guid.Empty ||
                probe.SubjectAlias == Guid.Empty || probe.EnvironmentAlias == Guid.Empty ||
                probe.SessionAlias == Guid.Empty || !Enum.IsDefined(probe.Surface) ||
                !Enum.IsDefined(probe.Operation) || !Enum.IsDefined(probe.InputClass) ||
                !Enum.IsDefined(probe.OutputClass) ||
                probe.ObservedAtUtc.Offset != TimeSpan.Zero ||
                !ValidFingerprint(probe.ResultFingerprint) || !seen.Add(probe.ProbeId))
                throw new ArgumentException("INVALID_BLACKBOX_PROBE", nameof(probes));
        }

        var groups = probes.GroupBy(x => new
        {
            x.SubjectAlias, x.EnvironmentAlias, x.Surface, x.Operation, x.InputClass
        });
        var classes = new List<BlackBoxBehaviorClass>();
        foreach (var group in groups)
        {
            var samples = group.OrderBy(x => x.ObservedAtUtc)
                .ThenBy(x => x.ProbeId).ToArray();
            var outcomes = samples.Select(x => x.OutputClass).Distinct().Order().ToArray();
            var knownFingerprints = samples.Select(x => x.ResultFingerprint)
                .Where(x => x is not null).Distinct(StringComparer.Ordinal).ToArray();
            // A changing fingerprint under matched declared conditions is an
            // observable counterexample, but not proof of nondeterministic code.
            var conflict = outcomes.Length > 1 || knownFingerprints.Length > 1;
            var exact = samples.Length >= 2 && !conflict &&
                samples.All(x => x.ResultFingerprint is not null);
            var status = group.Key.InputClass == BlackBoxInputClass.Unknown
                ? BlackBoxModelStatus.InsufficientInputClassification
                : conflict ? BlackBoxModelStatus.ConflictingObservedOutputs
                : samples.Length == 1 ? BlackBoxModelStatus.OneObservation
                : exact ? BlackBoxModelStatus.RepeatedExactFingerprint
                : BlackBoxModelStatus.RepeatedOutcomeClass;
            var followup = status switch
            {
                BlackBoxModelStatus.InsufficientInputClassification =>
                    BlackBoxSuggestedProbe.ClassifyInputsBeforeTesting,
                BlackBoxModelStatus.ConflictingObservedOutputs =>
                    BlackBoxSuggestedProbe.ControlMissingInputDimensions,
                BlackBoxModelStatus.RepeatedExactFingerprint =>
                    BlackBoxSuggestedProbe.ProbeAuthorizedIndependentSession,
                _ => BlackBoxSuggestedProbe.ReplicateReadOnly
            };
            classes.Add(new BlackBoxBehaviorClass(group.Key.SubjectAlias,
                group.Key.EnvironmentAlias, group.Key.Surface, group.Key.Operation,
                group.Key.InputClass, samples.Length,
                samples.Select(x => x.SessionAlias).Distinct().Count(),
                status, followup, Array.AsReadOnly(outcomes),
                Array.AsReadOnly(samples.Select(x => x.ProbeId).ToArray())));
        }
        // Stable ordering makes the report suitable for later exact-digest
        // comparison without relying on dictionary iteration or timestamps.
        return new BlackBoxBehaviorReport(Array.AsReadOnly(classes
            .OrderBy(x => x.SubjectAlias)
            .ThenBy(x => x.EnvironmentAlias)
            .ThenBy(x => x.Surface)
            .ThenBy(x => x.Operation)
            .ThenBy(x => x.InputClass).ToArray()));
    }

    private static bool ValidFingerprint(string? fingerprint) =>
        fingerprint is null || fingerprint.Length is 40 or 64 &&
        fingerprint.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
}
