using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SupraChat.Core;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum RuntimeDriftSurface { Unknown, Browser, Harness, Model }

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum RuntimeDriftEvidenceKind { Unknown, Synthetic, RuntimeMetadata, ValidatorResults }

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum RuntimeDriftStatus { Unknown, Match, Drift }

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum RuntimeDriftBehaviorStatus { NotRequested, Unknown, Match, Regression }

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum RuntimeDriftAdaptationAction { Reobserve, Rebind, Requalify, ReviewAdapter, ReviewRequirements }

/// <summary>Opaque host identifiers, never an account identifier, URL, credential, or page text.</summary>
public sealed record RuntimeDriftSubject(string Id, string BindingId, long Generation);

/// <summary>
/// Collector assertions, not authentication. BindingVerified means the caller checked its current
/// host binding. This contract cannot authenticate a remote caller or independently attest a runtime.
/// </summary>
public sealed record RuntimeDriftProvenance(
    RuntimeDriftEvidenceKind Kind,
    string CollectorId,
    string CollectorVersion,
    DateTimeOffset ObservedAtUtc,
    bool Complete,
    int GapCount,
    bool BindingVerified);

/// <summary>Fixed validator and scenario cohort; a model's self-assessment is not validator evidence.</summary>
public sealed record RuntimeDriftBehaviorPolicy(
    string ScenarioDigest,
    string CohortDigest,
    string ValidatorId,
    string ValidatorVersion,
    int MinimumSamples,
    int MinimumConfirmedRegressions,
    int MaximumFailureRateIncreaseBasisPoints);

/// <summary>
/// Bounded metadata produced by an independent deterministic validator. ConfirmedRegressionCases
/// counts cases with repeated, paired baseline-to-current regression evidence, not individual
/// stochastic failures. Digests refer to evidence retained by its existing authority, not here.
/// </summary>
public sealed record RuntimeDriftBehaviorSummary(
    string ScenarioDigest,
    string CohortDigest,
    string ValidatorId,
    string ValidatorVersion,
    int Samples,
    int Failures,
    int ConfirmedRegressionCases,
    string ResultsDigest,
    string? RegressionEvidenceDigest,
    DateTimeOffset CompletedAtUtc,
    bool Complete,
    bool IndependentValidator);

/// <summary>
/// Comparison inputs only. Owner intent and acceptance remain with the existing mission/oracle
/// authority. Constructing or deserializing this object confers neither acceptance nor permission.
/// </summary>
public sealed record RuntimeDriftRequirements(
    string Id,
    string Revision,
    RuntimeDriftSurface Surface,
    RuntimeDriftSubject Subject,
    TimeSpan MaximumObservationAge,
    IReadOnlyList<string> RequiredCapabilities,
    IReadOnlyList<string> AllowedScopes)
{
    public TimeSpan MaximumBaselineAge { get; init; } = TimeSpan.FromDays(7);
    public RuntimeDriftBehaviorPolicy? Behavior { get; init; }
    public string AuthorityState => "CALLER_SUPPLIED_COMPARISON_REQUIREMENTS";
    public bool GrantsAuthority => false;
}

/// <summary>
/// Deliberately excludes prompts, responses, URLs, DOM text, cookies, tool arguments, and arbitrary
/// property bags. Capabilities describe observed support, never a grant to use that support.
/// </summary>
public sealed record RuntimeDriftObservation(
    RuntimeDriftSurface Surface,
    RuntimeDriftSubject Subject,
    RuntimeDriftProvenance Provenance,
    string RuntimeVersion,
    string ContractVersion,
    IReadOnlyList<string> Capabilities,
    IReadOnlyList<string> Scopes)
{
    public string? ModelIdentity { get; init; }
    public RuntimeDriftBehaviorSummary? Behavior { get; init; }
    // Performance is diagnostic only; it does not affect contract comparison or adaptation identity.
    public long? DiagnosticLatencyMilliseconds { get; init; }
}

/// <summary>
/// A candidate comparison reference, not an accepted qualification. It may be held by the existing
/// inspector/session lifecycle; this evaluator provides no registry, persistence, or scheduler.
/// </summary>
public sealed record RuntimeDriftBaseline(string RequirementsDigest, RuntimeDriftObservation Observation)
{
    public bool CandidateComparisonOnly => true;
    public string AcceptanceState => "CANDIDATE_REFERENCE_NOT_ACCEPTANCE";
}

public sealed class RuntimeDriftAssessment
{
    internal RuntimeDriftAssessment(
        RuntimeDriftSurface? surface, RuntimeDriftStatus status, string evidenceGrade,
        string? requirementsDigest, string? baselineDigest, string? observationDigest,
        string? baselineContractDigest, string? currentContractDigest,
        RuntimeDriftBehaviorStatus behaviorStatus, string[] reasons, string[] changes,
        RuntimeDriftAdaptationAction[] actions, string assessmentDigest, string comparisonDigest)
    {
        Surface = surface;
        Status = status;
        EvidenceGrade = evidenceGrade;
        RequirementsDigest = requirementsDigest;
        BaselineDigest = baselineDigest;
        ObservationDigest = observationDigest;
        BaselineContractDigest = baselineContractDigest;
        CurrentContractDigest = currentContractDigest;
        BehaviorStatus = behaviorStatus;
        Reasons = Array.AsReadOnly(reasons);
        Changes = Array.AsReadOnly(changes);
        SuggestedActions = Array.AsReadOnly(actions);
        AssessmentDigest = assessmentDigest;
        ComparisonDigest = comparisonDigest;
    }

    public string Schema => RuntimeDrift.AssessmentSchema;
    public RuntimeDriftSurface? Surface { get; }
    public RuntimeDriftStatus Status { get; }
    public string EvidenceGrade { get; }
    public string? RequirementsDigest { get; }
    public string? BaselineDigest { get; }
    public string? ObservationDigest { get; }
    public string? BaselineContractDigest { get; }
    public string? CurrentContractDigest { get; }
    public RuntimeDriftBehaviorStatus BehaviorStatus { get; }
    public IReadOnlyList<string> Reasons { get; }
    public IReadOnlyList<string> Changes { get; }
    public IReadOnlyList<RuntimeDriftAdaptationAction> SuggestedActions { get; }
    public string AssessmentDigest { get; }
    public string ComparisonDigest { get; }
    public string QualificationState => "NOT_QUALIFIED";
    public string AcceptanceState => "CANDIDATE_COMPARISON_ONLY";
    public bool CandidateComparisonOnly => true;
    public bool ActuationPermitted => false;
    public bool ToolAuthorityGranted => false;
    public bool ActivationPermitted => false;
    public bool ReleasePermitted => false;
    public bool RequirementsModificationPermitted => false;
    public bool OracleModificationPermitted => false;
}

/// <summary>
/// A work proposal for the existing workset, not executable code, an instruction to a tool, an
/// approval, or a new work authority. Repeated semantic drift has the same RequestId.
/// </summary>
public sealed class RuntimeDriftAdaptationRequest
{
    internal RuntimeDriftAdaptationRequest(RuntimeDriftAssessment assessment)
    {
        RequestId = "drift-" + assessment.ComparisonDigest;
        Assessment = assessment;
    }

    public string Schema => RuntimeDrift.AdaptationSchema;
    public string RequestId { get; }
    public RuntimeDriftAssessment Assessment { get; }
    public string PayloadScope => "METADATA_ONLY";
    public string IntendedRoute => "EXISTING_WORKSET_AND_INDEPENDENT_QUALIFICATION";
    public string CandidateChangeScope => "ADAPTER_OR_INTEGRATION_ONLY";
    public bool RequiresIndependentAcceptance => true;
    public bool MayExecuteTools => false;
    public bool MayActivate => false;
    public bool MayRelease => false;
    public bool MayChangeRequirements => false;
    public bool MayChangeOracle => false;
    public bool MayChangePermissions => false;
    public bool MayApplyGeneratedPatch => false;
}

/// <summary>
/// Pure bounded comparison and metadata-only proposal construction. No IO, model calls, timers,
/// persistent state, executable output, or activation path. MATCH means only comparison agreement.
/// The caller must bound its transport before JSON parsing; these bounds apply to decoded inputs.
/// </summary>
public static class RuntimeDrift
{
    public const string AssessmentSchema = "suprachat-runtime-drift-assessment/v1";
    public const string AdaptationSchema = "suprachat-runtime-drift-adaptation/v1";
    public const int MaximumCapabilities = 128;
    public const int MaximumScopes = 32;
    public const int MaximumMetadataCharacters = 128;
    public const int MaximumSamples = 1_000_000;
    private static readonly TimeSpan FutureSkew = TimeSpan.FromSeconds(5);

    public static string? RequirementsDigest(RuntimeDriftRequirements? requirements) =>
        TryNormalizeRequirements(requirements, out var normalized) ? DigestRequirements(normalized!) : null;

    public static string? ObservationDigest(RuntimeDriftObservation? observation) =>
        TryNormalizeObservation(observation, out var normalized) ? DigestObservation(normalized!) : null;

    public static RuntimeDriftAdaptationRequest? CreateAdaptationRequest(RuntimeDriftAssessment? assessment) =>
        assessment is null || assessment.Status == RuntimeDriftStatus.Match ? null : new(assessment);

    public static RuntimeDriftAssessment Assess(
        RuntimeDriftRequirements? requirements,
        RuntimeDriftBaseline? baseline,
        RuntimeDriftObservation? current,
        DateTimeOffset now)
    {
        var reasons = new HashSet<string>(StringComparer.Ordinal);
        var changes = new HashSet<string>(StringComparer.Ordinal);
        var actions = new HashSet<RuntimeDriftAdaptationAction>();
        var status = RuntimeDriftStatus.Unknown;
        var behaviorStatus = RuntimeDriftBehaviorStatus.NotRequested;
        RuntimeDriftRequirements? req = null;
        RuntimeDriftObservation? obs = null;
        RuntimeDriftObservation? reference = null;

        if (!TryNormalizeRequirements(requirements, out req))
        {
            reasons.Add(requirements is null ? "REQUIREMENTS_MISSING" : "REQUIREMENTS_INVALID");
            actions.Add(RuntimeDriftAdaptationAction.ReviewRequirements);
            return Finish();
        }
        if (req!.Behavior is not null) behaviorStatus = RuntimeDriftBehaviorStatus.Unknown;
        if (!TryNormalizeObservation(current, out obs))
        {
            reasons.Add(current is null ? "OBSERVATION_MISSING" : "OBSERVATION_INVALID");
            actions.Add(RuntimeDriftAdaptationAction.Reobserve);
            return Finish();
        }
        ValidateProvenance(obs!, false);
        if (baseline is null)
        {
            reasons.Add("BASELINE_MISSING");
            actions.Add(RuntimeDriftAdaptationAction.Requalify);
        }
        else if (!IsDigest(baseline.RequirementsDigest) ||
                 !StringComparer.OrdinalIgnoreCase.Equals(baseline.RequirementsDigest, DigestRequirements(req)))
        {
            reasons.Add("BASELINE_REQUIREMENTS_MISMATCH");
            actions.Add(RuntimeDriftAdaptationAction.ReviewRequirements);
            actions.Add(RuntimeDriftAdaptationAction.Requalify);
        }
        else if (!TryNormalizeObservation(baseline.Observation, out reference))
        {
            reasons.Add("BASELINE_INVALID");
            actions.Add(RuntimeDriftAdaptationAction.Requalify);
        }
        else
        {
            ValidateProvenance(reference!, true);
            if (reference!.Provenance.Kind != obs!.Provenance.Kind)
            {
                reasons.Add("EVIDENCE_KIND_MISMATCH");
                actions.Add(RuntimeDriftAdaptationAction.Requalify);
            }
            if (!StringComparer.Ordinal.Equals(reference.Provenance.CollectorId, obs.Provenance.CollectorId))
            {
                reasons.Add("COLLECTOR_IDENTITY_MISMATCH");
                actions.Add(RuntimeDriftAdaptationAction.Requalify);
            }
            if (obs.Provenance.ObservedAtUtc < reference.Provenance.ObservedAtUtc)
            {
                reasons.Add("OBSERVATION_PRECEDES_BASELINE");
                actions.Add(RuntimeDriftAdaptationAction.Reobserve);
            }
            if ((reference.ModelIdentity is null) != (obs.ModelIdentity is null))
            {
                reasons.Add("MODEL_IDENTITY_UNOBSERVED");
                actions.Add(RuntimeDriftAdaptationAction.Reobserve);
            }
        }
        if (reasons.Count != 0) return Finish();

        // Only complete, current, comparable observations reach set/version comparison.
        if (reference!.RuntimeVersion != obs!.RuntimeVersion) changes.Add("RUNTIME_VERSION_CHANGED");
        if (reference.ContractVersion != obs.ContractVersion) changes.Add("CONTRACT_VERSION_CHANGED");
        if (reference.Provenance.CollectorVersion != obs.Provenance.CollectorVersion)
            changes.Add("COLLECTOR_VERSION_CHANGED");
        if (reference.ModelIdentity != obs.ModelIdentity) changes.Add("MODEL_IDENTITY_CHANGED");
        if (reference.Capabilities.Except(obs.Capabilities, StringComparer.Ordinal).Any()) changes.Add("CAPABILITY_REMOVED");
        if (obs.Capabilities.Except(reference.Capabilities, StringComparer.Ordinal).Any()) changes.Add("CAPABILITY_ADDED");
        if (req.RequiredCapabilities.Except(obs.Capabilities, StringComparer.Ordinal).Any()) changes.Add("REQUIRED_CAPABILITY_MISSING");
        if (reference.Scopes.Except(obs.Scopes, StringComparer.Ordinal).Any()) changes.Add("SCOPE_REMOVED");
        if (obs.Scopes.Except(reference.Scopes, StringComparer.Ordinal).Any()) changes.Add("SCOPE_ADDED");
        if (obs.Scopes.Except(req.AllowedScopes, StringComparer.Ordinal).Any()) changes.Add("SCOPE_OUTSIDE_REQUIREMENTS");

        if (req.Behavior is not null)
        {
            behaviorStatus = CompareBehavior(req.Behavior, reference, obs, now,
                req.MaximumBaselineAge, req.MaximumObservationAge, reasons);
            if (behaviorStatus == RuntimeDriftBehaviorStatus.Regression) changes.Add("VALIDATOR_REPORTED_BEHAVIOR_REGRESSION");
            if (behaviorStatus == RuntimeDriftBehaviorStatus.Unknown)
                actions.Add(RuntimeDriftAdaptationAction.Requalify);
        }

        if (changes.Count != 0)
        {
            actions.Add(RuntimeDriftAdaptationAction.Requalify);
            if (changes.Contains("CONTRACT_VERSION_CHANGED") || changes.Contains("CAPABILITY_REMOVED") ||
                changes.Contains("REQUIRED_CAPABILITY_MISSING") || changes.Contains("COLLECTOR_VERSION_CHANGED"))
                actions.Add(RuntimeDriftAdaptationAction.ReviewAdapter);
            if (changes.Any(c => c.StartsWith("SCOPE_", StringComparison.Ordinal)))
                actions.Add(RuntimeDriftAdaptationAction.Rebind);
        }
        // A known metadata change is retained, but incomplete requested behavior never becomes PASS.
        status = behaviorStatus == RuntimeDriftBehaviorStatus.Unknown
            ? RuntimeDriftStatus.Unknown
            : changes.Count == 0 ? RuntimeDriftStatus.Match : RuntimeDriftStatus.Drift;
        if (status == RuntimeDriftStatus.Match) reasons.Add("COMPARISON_MATCH_ONLY");
        if (status == RuntimeDriftStatus.Drift) reasons.Add("REQUALIFICATION_REQUIRED");
        return Finish();

        void ValidateProvenance(RuntimeDriftObservation value, bool isBaseline)
        {
            string prefix = isBaseline ? "BASELINE_" : "";
            if (value.Surface != req!.Surface)
            {
                reasons.Add(prefix + "SURFACE_MISMATCH");
                actions.Add(RuntimeDriftAdaptationAction.Rebind);
            }
            if (value.Subject != req.Subject)
            {
                reasons.Add(prefix + "SUBJECT_BINDING_MISMATCH");
                actions.Add(RuntimeDriftAdaptationAction.Rebind);
            }
            if (!value.Provenance.BindingVerified)
            {
                reasons.Add(prefix + "BINDING_UNVERIFIED");
                actions.Add(RuntimeDriftAdaptationAction.Rebind);
            }
            if (!value.Provenance.Complete || value.Provenance.GapCount != 0)
            {
                reasons.Add(prefix + "PROVENANCE_INCOMPLETE");
                actions.Add(RuntimeDriftAdaptationAction.Reobserve);
            }
            if (IsUnobserved(value.Provenance.CollectorId) || IsUnobserved(value.Provenance.CollectorVersion))
            {
                reasons.Add(prefix + "PROVENANCE_COLLECTOR_UNOBSERVED");
                actions.Add(RuntimeDriftAdaptationAction.Reobserve);
            }
            if (!IsFresh(value.Provenance.ObservedAtUtc, now,
                    isBaseline ? req.MaximumBaselineAge : req.MaximumObservationAge))
            {
                reasons.Add(prefix + "PROVENANCE_STALE_OR_FUTURE");
                actions.Add(RuntimeDriftAdaptationAction.Reobserve);
            }
            if (IsUnobserved(value.RuntimeVersion))
            {
                reasons.Add(prefix + "RUNTIME_VERSION_UNOBSERVED");
                actions.Add(RuntimeDriftAdaptationAction.Reobserve);
            }
            if (IsUnobserved(value.ContractVersion))
            {
                reasons.Add(prefix + "CONTRACT_VERSION_UNOBSERVED");
                actions.Add(RuntimeDriftAdaptationAction.Reobserve);
            }
            if ((value.Surface == RuntimeDriftSurface.Model && value.ModelIdentity is null) ||
                (value.ModelIdentity is not null && IsUnobserved(value.ModelIdentity)))
            {
                reasons.Add(prefix + "MODEL_IDENTITY_UNOBSERVED");
                actions.Add(RuntimeDriftAdaptationAction.Reobserve);
            }
        }

        RuntimeDriftAssessment Finish()
        {
            string? requirementsDigest = req is null ? null : DigestRequirements(req);
            string? baselineDigest = reference is null ? null : DigestObservation(reference);
            string? observationDigest = obs is null ? null : DigestObservation(obs);
            string? baselineContractDigest = reference is null ? null : DigestContract(reference);
            string? currentContractDigest = obs is null ? null : DigestContract(obs);
            string grade = obs?.Provenance.Kind switch
            {
                RuntimeDriftEvidenceKind.Synthetic => "SYNTHETIC_ONLY",
                RuntimeDriftEvidenceKind.RuntimeMetadata => "ADAPTER_REPORTED_METADATA",
                RuntimeDriftEvidenceKind.ValidatorResults => "VALIDATOR_REPORTED_METADATA",
                _ => "UNKNOWN"
            };
            var reasonArray = reasons.OrderBy(x => x, StringComparer.Ordinal).ToArray();
            var changeArray = changes.OrderBy(x => x, StringComparer.Ordinal).ToArray();
            var actionArray = actions.OrderBy(x => x).ToArray();
            // Observation timestamps, latency, and result-run digests do not create new requests
            // for the same contract/cohort drift. Full evidence remains bound by AssessmentDigest.
            string comparisonDigest = Hash(new
            {
                Schema = AssessmentSchema + "/comparison", requirementsDigest,
                baselineContractDigest, currentContractDigest, status, behaviorStatus,
                Reasons = reasonArray, Changes = changeArray, Actions = actionArray
            });
            string assessmentDigest = Hash(new
            {
                Schema = AssessmentSchema, comparisonDigest, baselineDigest, observationDigest, grade
            });
            return new RuntimeDriftAssessment(req?.Surface, status, grade,
                requirementsDigest, baselineDigest, observationDigest, baselineContractDigest,
                currentContractDigest, behaviorStatus, reasonArray, changeArray, actionArray,
                assessmentDigest, comparisonDigest);
        }
    }

    private static RuntimeDriftBehaviorStatus CompareBehavior(
        RuntimeDriftBehaviorPolicy policy, RuntimeDriftObservation reference,
        RuntimeDriftObservation current, DateTimeOffset now, TimeSpan baselineAge,
        TimeSpan observationAge, HashSet<string> reasons)
    {
        var a = reference.Behavior;
        var b = current.Behavior;
        if (a is null || b is null)
            return Unknown("BEHAVIOR_EVIDENCE_MISSING");
        if (!a.Complete || !b.Complete || !a.IndependentValidator || !b.IndependentValidator ||
            (current.Provenance.Kind != RuntimeDriftEvidenceKind.Synthetic &&
             current.Provenance.Kind != RuntimeDriftEvidenceKind.ValidatorResults))
            return Unknown("BEHAVIOR_VALIDATOR_EVIDENCE_INCOMPLETE");
        if (!MatchesPolicy(a, policy) || !MatchesPolicy(b, policy))
            return Unknown("BEHAVIOR_COHORT_OR_VALIDATOR_MISMATCH");
        if (!IsFresh(a.CompletedAtUtc, now, baselineAge) || !IsFresh(b.CompletedAtUtc, now, observationAge) ||
            a.CompletedAtUtc - reference.Provenance.ObservedAtUtc > FutureSkew ||
            b.CompletedAtUtc - current.Provenance.ObservedAtUtc > FutureSkew)
            return Unknown("BEHAVIOR_EVIDENCE_STALE_OR_FUTURE");
        if (b.CompletedAtUtc < a.CompletedAtUtc)
            return Unknown("BEHAVIOR_EVIDENCE_PRECEDES_BASELINE");
        if (a.ResultsDigest == b.ResultsDigest &&
            (a.Samples != b.Samples || a.Failures != b.Failures || a.ConfirmedRegressionCases != b.ConfirmedRegressionCases ||
             a.RegressionEvidenceDigest != b.RegressionEvidenceDigest))
            return Unknown("BEHAVIOR_RESULTS_DIGEST_CONFLICT");
        if (a.Samples < policy.MinimumSamples || b.Samples < policy.MinimumSamples)
            return Unknown("BEHAVIOR_SAMPLE_COUNT_INSUFFICIENT");
        if (a.Samples != b.Samples)
            return Unknown("BEHAVIOR_COHORT_SAMPLE_COUNT_MISMATCH");

        // Regression is a validator's evidence-backed paired finding. Aggregate noise alone only
        // asks for more qualification; it cannot establish a regression or a model-quality claim.
        if (b.ConfirmedRegressionCases >= policy.MinimumConfirmedRegressions &&
            b.RegressionEvidenceDigest is not null)
            return RuntimeDriftBehaviorStatus.Regression;
        decimal rateIncrease = (decimal)b.Failures * 10_000 / b.Samples -
                               (decimal)a.Failures * 10_000 / a.Samples;
        if (b.ConfirmedRegressionCases != 0 || rateIncrease > policy.MaximumFailureRateIncreaseBasisPoints)
            return Unknown("BEHAVIOR_REGRESSION_NOT_ESTABLISHED");
        return RuntimeDriftBehaviorStatus.Match;

        RuntimeDriftBehaviorStatus Unknown(string reason)
        {
            reasons.Add(reason);
            return RuntimeDriftBehaviorStatus.Unknown;
        }
    }

    private static bool MatchesPolicy(RuntimeDriftBehaviorSummary summary, RuntimeDriftBehaviorPolicy policy) =>
        summary.ScenarioDigest == policy.ScenarioDigest && summary.CohortDigest == policy.CohortDigest &&
        summary.ValidatorId == policy.ValidatorId && summary.ValidatorVersion == policy.ValidatorVersion;

    private static bool TryNormalizeRequirements(RuntimeDriftRequirements? input, out RuntimeDriftRequirements? normalized)
    {
        normalized = null;
        if (input is null || !IsMetadata(input.Id) || !IsMetadata(input.Revision) ||
            IsUnobserved(input.Id) || IsUnobserved(input.Revision) ||
            !Enum.IsDefined(input.Surface) || input.Surface == RuntimeDriftSurface.Unknown || !ValidSubject(input.Subject) ||
            input.MaximumObservationAge < TimeSpan.FromSeconds(1) || input.MaximumObservationAge > TimeSpan.FromDays(30) ||
            input.MaximumBaselineAge < input.MaximumObservationAge || input.MaximumBaselineAge > TimeSpan.FromDays(366) ||
            !NormalizeSet(input.RequiredCapabilities, MaximumCapabilities, out var capabilities) ||
            !NormalizeSet(input.AllowedScopes, MaximumScopes, out var scopes) ||
            !TryNormalizePolicy(input.Behavior, out var policy)) return false;
        normalized = input with { RequiredCapabilities = capabilities, AllowedScopes = scopes, Behavior = policy };
        return true;
    }

    private static bool TryNormalizeObservation(RuntimeDriftObservation? input, out RuntimeDriftObservation? normalized)
    {
        normalized = null;
        if (input is null || !Enum.IsDefined(input.Surface) || input.Surface == RuntimeDriftSurface.Unknown ||
            !ValidSubject(input.Subject) || input.Provenance is null ||
            !Enum.IsDefined(input.Provenance.Kind) || input.Provenance.Kind == RuntimeDriftEvidenceKind.Unknown ||
            !IsMetadata(input.Provenance.CollectorId) ||
            !IsMetadata(input.Provenance.CollectorVersion) || input.Provenance.GapCount < 0 ||
            input.Provenance.GapCount > MaximumSamples || !IsMetadata(input.RuntimeVersion) ||
            !IsMetadata(input.ContractVersion) || (input.ModelIdentity is not null && !IsMetadata(input.ModelIdentity)) ||
            input.DiagnosticLatencyMilliseconds is < 0 or > 86_400_000 ||
            !NormalizeSet(input.Capabilities, MaximumCapabilities, out var capabilities) ||
            !NormalizeSet(input.Scopes, MaximumScopes, out var scopes) ||
            !TryNormalizeSummary(input.Behavior, out var summary)) return false;
        normalized = input with { Capabilities = capabilities, Scopes = scopes, Behavior = summary };
        return true;
    }

    private static bool TryNormalizePolicy(RuntimeDriftBehaviorPolicy? value, out RuntimeDriftBehaviorPolicy? normalized)
    {
        normalized = value;
        if (value is null) return true;
        if (!IsDigest(value.ScenarioDigest) || !IsDigest(value.CohortDigest) ||
            !IsMetadata(value.ValidatorId) || !IsMetadata(value.ValidatorVersion) ||
            IsUnobserved(value.ValidatorId) || IsUnobserved(value.ValidatorVersion) ||
            value.MinimumSamples < 10 || value.MinimumSamples > MaximumSamples ||
            value.MinimumConfirmedRegressions < 2 || value.MinimumConfirmedRegressions > value.MinimumSamples ||
            value.MaximumFailureRateIncreaseBasisPoints is < 0 or > 10_000) return false;
        normalized = value with { ScenarioDigest = value.ScenarioDigest.ToLowerInvariant(), CohortDigest = value.CohortDigest.ToLowerInvariant() };
        return true;
    }

    private static bool TryNormalizeSummary(RuntimeDriftBehaviorSummary? value, out RuntimeDriftBehaviorSummary? normalized)
    {
        normalized = value;
        if (value is null) return true;
        if (!IsDigest(value.ScenarioDigest) || !IsDigest(value.CohortDigest) ||
            !IsMetadata(value.ValidatorId) || !IsMetadata(value.ValidatorVersion) || !IsDigest(value.ResultsDigest) ||
            value.Samples < 0 || value.Samples > MaximumSamples || value.Failures < 0 || value.Failures > value.Samples ||
            value.ConfirmedRegressionCases < 0 || value.ConfirmedRegressionCases > value.Failures ||
            (value.RegressionEvidenceDigest is not null && !IsDigest(value.RegressionEvidenceDigest)) ||
            (value.ConfirmedRegressionCases != 0 && value.RegressionEvidenceDigest is null)) return false;
        normalized = value with
        {
            ScenarioDigest = value.ScenarioDigest.ToLowerInvariant(), CohortDigest = value.CohortDigest.ToLowerInvariant(),
            ResultsDigest = value.ResultsDigest.ToLowerInvariant(), RegressionEvidenceDigest = value.RegressionEvidenceDigest?.ToLowerInvariant()
        };
        return true;
    }

    private static bool NormalizeSet(IReadOnlyList<string>? source, int maximum, out IReadOnlyList<string> normalized)
    {
        normalized = Array.Empty<string>();
        if (source is null || source.Count > maximum) return false;
        var values = new string[source.Count];
        for (int i = 0; i < values.Length; i++)
        {
            if (!IsMetadata(source[i])) return false;
            values[i] = source[i];
        }
        normalized = Array.AsReadOnly(values.Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToArray());
        return true;
    }

    private static bool ValidSubject(RuntimeDriftSubject? subject) => subject is not null &&
        IsMetadata(subject.Id) && IsMetadata(subject.BindingId) && !IsUnobserved(subject.Id) &&
        !IsUnobserved(subject.BindingId) && subject.Generation > 0;

    private static bool IsMetadata(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > MaximumMetadataCharacters) return false;
        foreach (char c in value)
            if (!(c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '.' or '_' or '-' or ':' or '+' or '/'))
                return false;
        return true;
    }

    private static bool IsDigest(string? value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);

    private static bool IsUnobserved(string value) =>
        value.Equals("unknown", StringComparison.OrdinalIgnoreCase) ||
        value.Equals("unavailable", StringComparison.OrdinalIgnoreCase) ||
        value.Equals("unobserved", StringComparison.OrdinalIgnoreCase) ||
        value.Equals("not-observed", StringComparison.OrdinalIgnoreCase) ||
        value.Equals("n/a", StringComparison.OrdinalIgnoreCase);

    private static bool IsFresh(DateTimeOffset timestamp, DateTimeOffset now, TimeSpan maximumAge) =>
        timestamp != DateTimeOffset.MinValue && timestamp != DateTimeOffset.MaxValue &&
        timestamp - now <= FutureSkew && now - timestamp <= maximumAge;

    private static string DigestRequirements(RuntimeDriftRequirements value) => Hash(new
    {
        Schema = "suprachat-runtime-drift-requirements/v1",
        value.Id, value.Revision, value.Surface, value.Subject,
        ObservationAgeTicks = value.MaximumObservationAge.Ticks,
        BaselineAgeTicks = value.MaximumBaselineAge.Ticks,
        value.RequiredCapabilities, value.AllowedScopes, value.Behavior
    });

    private static string DigestContract(RuntimeDriftObservation value) => Hash(new
    {
        Schema = "suprachat-runtime-drift-contract/v1",
        value.Surface, value.Subject, value.Provenance.Kind, value.Provenance.CollectorId,
        value.Provenance.CollectorVersion, value.RuntimeVersion, value.ContractVersion,
        value.Capabilities, value.Scopes, value.ModelIdentity,
        BehaviorCohort = value.Behavior is null ? null : new
        {
            value.Behavior.ScenarioDigest, value.Behavior.CohortDigest,
            value.Behavior.ValidatorId, value.Behavior.ValidatorVersion
        }
    });

    private static string DigestObservation(RuntimeDriftObservation value) => Hash(new
    {
        Schema = "suprachat-runtime-drift-observation/v1",
        Contract = DigestContract(value),
        ObservedUtcTicks = value.Provenance.ObservedAtUtc.UtcTicks,
        value.Provenance.Complete, value.Provenance.GapCount, value.Provenance.BindingVerified,
        Behavior = value.Behavior is null ? null : new
        {
            value.Behavior.Samples, value.Behavior.Failures, value.Behavior.ConfirmedRegressionCases,
            value.Behavior.ResultsDigest, value.Behavior.RegressionEvidenceDigest,
            CompletedUtcTicks = value.Behavior.CompletedAtUtc.UtcTicks,
            value.Behavior.Complete, value.Behavior.IndependentValidator
        },
        value.DiagnosticLatencyMilliseconds
    });

    private static string Hash<T>(T value) =>
        Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));
}
