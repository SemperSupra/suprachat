using System.Text.Json;

namespace SupraChat.Core;

// Read-only consumer of externally scoped harness, transport and backend
// observations. Resource ownership, admission, token accounting and release
// remain with the originating services. No scheduler or allocator.
public sealed record RuntimeObservationScope(OperationBinding Binding,
    Guid ActorIncarnation, Guid BackendInstance, long BackendEpoch,
    Guid HarnessSource, Guid TransportSource, Guid BackendSource);
public sealed record RuntimeObservationStamp(RuntimeObservationScope Scope,
    Guid SourceId, long Sequence, DateTimeOffset ObservedAtUtc, bool CaptureGap);
public sealed record HarnessTokenSample(RuntimeObservationStamp Stamp,
    string TokenizerManifestSha256, int ContextLimit, int OccupiedTokens,
    int ReservedOutputTokens, int CheckpointReserveTokens);
public enum RuntimeTransportStatus { Open, Closed }
public sealed record RuntimeTransportSample(RuntimeObservationStamp Stamp,
    RuntimeTransportStatus Status);
public enum RuntimeBackendStatus { Busy, Idle }
public sealed record RuntimeBackendSample(RuntimeObservationStamp Stamp,
    int Slot, long? NativeTaskId, RuntimeBackendStatus Status);
public enum RuntimeObservationFreshness { Unknown, Fresh, Stale, Gap }
public enum RuntimePressure { Unknown, HeadroomObserved, CheckpointReserveThreatened }
public sealed record RuntimeCapacityReadout(RuntimeObservationScope Scope,
    OperationPhase OperationPhase, OperationAcceptance OperationAcceptance,
    string? OperationCheckpointSha256,
    RuntimeObservationFreshness HarnessFreshness, RuntimeObservationFreshness TransportFreshness,
    RuntimeObservationFreshness BackendFreshness, RuntimePressure ContextPressure,
    long? HeadroomBeforeCheckpointReserve, RuntimeTransportStatus? TransportStatus,
    RuntimeBackendStatus? BackendStatus, int? BackendSlot, long? NativeTaskId)
{
    public string Schema => "suprachat-runtime-capacity-observation/v1";
    public string Provenance => "EXTERNAL_SCOPE_AND_SOURCE_ASSERTIONS_NOT_AUTHENTICATED";
    public bool CanAuthorizeEffects => false;
    public bool CanReleaseBackendCredit => false;
    public bool CanAuthorizeReincarnation => false;
    public bool ProviderTerminalVerified => false;
    public bool CheckpointCustodyVerified => false;
    public bool DleReconciled => false;
    public JsonElement ToJson() => JsonSerializer.SerializeToElement(this, TraceNormalizer.JsonOptions);
}

public static class RuntimeCapacityProjection
{
    // One latest supplied observation per plane; freshness is relative to an
    // external observation clock, not a proof of current native state.
    public static RuntimeCapacityReadout Project(RuntimeObservationScope scope,
        OperationLifecycleState operation, DateTimeOffset nowUtc, TimeSpan maxAge,
        HarnessTokenSample? harness = null, RuntimeTransportSample? transport = null,
        RuntimeBackendSample? backend = null)
    {
        ArgumentNullException.ThrowIfNull(scope);
        if (!OperationLifecycle.IsValidState(operation) || operation.Binding != scope.Binding ||
            scope.ActorIncarnation == Guid.Empty || scope.BackendInstance == Guid.Empty ||
            scope.BackendEpoch <= 0 ||
            new[] { scope.HarnessSource, scope.TransportSource, scope.BackendSource }.Any(x => x == Guid.Empty) ||
            new[] { scope.HarnessSource, scope.TransportSource, scope.BackendSource }.Distinct().Count() != 3 ||
            nowUtc.Offset != TimeSpan.Zero || maxAge <= TimeSpan.Zero || maxAge > TimeSpan.FromMinutes(5))
            throw new ArgumentException("UNTRUSTED_RUNTIME_SCOPE");

        RuntimeObservationFreshness Freshness(RuntimeObservationStamp? stamp, Guid source)
        {
            if (stamp is null) return RuntimeObservationFreshness.Unknown;
            if (stamp.Scope != scope || stamp.SourceId != source || stamp.Sequence <= 0 ||
                stamp.ObservedAtUtc.Offset != TimeSpan.Zero || stamp.ObservedAtUtc > nowUtc)
                throw new ArgumentException("UNTRUSTED_RUNTIME_OBSERVATION");
            if (stamp.CaptureGap) return RuntimeObservationFreshness.Gap;
            return nowUtc - stamp.ObservedAtUtc > maxAge
                ? RuntimeObservationFreshness.Stale : RuntimeObservationFreshness.Fresh;
        }

        if (harness is not null && (harness.Stamp is null || !Digest(harness.TokenizerManifestSha256) ||
            harness.ContextLimit <= 0 || harness.OccupiedTokens < 0 ||
            harness.OccupiedTokens > harness.ContextLimit || harness.ReservedOutputTokens < 0 ||
            harness.ReservedOutputTokens > harness.ContextLimit || harness.CheckpointReserveTokens <= 0 ||
            harness.CheckpointReserveTokens > harness.ContextLimit))
            throw new ArgumentException("INVALID_TOKEN_SAMPLE");
        if (transport is not null && (transport.Stamp is null || !Enum.IsDefined(transport.Status)))
            throw new ArgumentException("INVALID_TRANSPORT_SAMPLE");
        if (backend is not null && (backend.Stamp is null || !Enum.IsDefined(backend.Status) ||
            backend.Slot < 0 || backend.NativeTaskId is < 0 ||
            (backend.Status == RuntimeBackendStatus.Busy && backend.NativeTaskId is null)))
            throw new ArgumentException("INVALID_BACKEND_SAMPLE");

        var hf = Freshness(harness?.Stamp, scope.HarnessSource);
        var tf = Freshness(transport?.Stamp, scope.TransportSource);
        var bf = Freshness(backend?.Stamp, scope.BackendSource);
        long? headroom = hf == RuntimeObservationFreshness.Fresh && harness is not null
            ? (long)harness.ContextLimit - harness.OccupiedTokens - harness.ReservedOutputTokens : null;
        var pressure = headroom is null ? RuntimePressure.Unknown :
            headroom.Value <= harness!.CheckpointReserveTokens ? RuntimePressure.CheckpointReserveThreatened :
            RuntimePressure.HeadroomObserved;

        return new(scope, operation.Phase, operation.Acceptance, operation.CheckpointSha256,
            hf, tf, bf, pressure, headroom,
            tf == RuntimeObservationFreshness.Fresh ? transport!.Status : null,
            bf == RuntimeObservationFreshness.Fresh ? backend!.Status : null,
            bf == RuntimeObservationFreshness.Fresh ? backend!.Slot : null,
            bf == RuntimeObservationFreshness.Fresh ? backend!.NativeTaskId : null);
    }

    private static bool Digest(string? value) => value is { Length: 64 } &&
        value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
}
