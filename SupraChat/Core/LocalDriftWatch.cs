using System.Text.Json.Serialization;

namespace SupraChat.Core;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum LocalDriftWatchObservationState { Unknown, PinMatch, VersionDifference }

public sealed record LocalDriftWatchSettings(
    string Schema, bool Enabled, int CadenceMinutes, Guid Revision, Guid PauseEpoch);

public sealed record LocalDriftWatchSource(
    string SourceId, string SourceUri, string? PinnedVersion, string PinSource, string? PinEvidenceDigest);

/// <summary>Public version metadata only. A previous observation keeps its original timestamp on failure.</summary>
public sealed record LocalDriftWatchObservation(
    string SourceId, string SourceUri, string? PinnedVersion, string PinSource, string? PinEvidenceDigest,
    LocalDriftWatchObservationState State, string? LastObservedVersion, DateTimeOffset? ObservedAtUtc,
    string? EvidenceDigest, bool Complete, string Reason);

public sealed record LocalDriftWatchReceipt(
    string Schema, Guid CheckId, DateTimeOffset AttemptedAtUtc, DateTimeOffset CompletedAtUtc,
    string Outcome, bool Complete, string Fingerprint, bool ChangedFromPrevious,
    IReadOnlyList<LocalDriftWatchObservation> Observations)
{
    public string EvidenceScope => "PUBLIC_UPSTREAM_VERSION_AVAILABILITY_ONLY";
    public bool RuntimeRegressionProven => false;
    public bool ModelBehaviorQualified => false;
    public bool UpgradeAuthorized => false;
    public bool PatchExecutionAuthorized => false;
    public bool ModelInvoked => false;
    public bool CredentialsUsed => false;
}

public sealed record LocalDriftWatchStatus(
    string Schema, string State, LocalDriftWatchSettings Settings, LocalDriftWatchReceipt? LatestReceipt,
    bool IsChecking, bool IsRunningInThisProcess, string RunnerPresence,
    DateTimeOffset? NextCheckDueAtUtc, bool LatestReceiptFresh)
{
    public string CheckDisposition { get; init; } = "NONE";
    public Guid? CommittedCheckId { get; init; }
    public bool EnabledIsSavedIntentOnly => true;
    public bool HostedAutomationUsed => false;
    public bool OperatingSystemTaskCreated => false;
}

public sealed record LocalDriftWatchContract(
    string Schema, bool DefaultEnabled, int DefaultCadenceMinutes, int MinimumCadenceMinutes,
    int MaximumCadenceMinutes, int MaximumResponseBytes, int RequestTimeoutSeconds,
    string DefaultStateLocation, IReadOnlyList<LocalDriftWatchSource> Sources)
{
    public string Authority => "LOCAL_SETTINGS_AND_EXISTING_PROJECT_AUTHORITY";
    public string Lifetime => "GUI_OR_EXPLICIT_FOREGROUND_RUN;_CHECK_NOW_IS_ONE_BOUNDED_PASS";
    public string Concurrency => "OS_HELD_CHECK_LEASE_AND_SHARED_DUE_TIME";
    public string EnabledMeaning => "SAVED_INTENT;_NOT_PROOF_A_RUNNER_IS_ALIVE";
    public bool ArbitraryUrlsAccepted => false;
    public bool RedirectsAllowed => false;
    public bool UsesCredentials => false;
    public bool InvokesModels => false;
    public bool ExecutesPatchesOrScripts => false;
    public bool InstallsUpdates => false;
    public bool CreatesOperatingSystemTasks => false;
}
