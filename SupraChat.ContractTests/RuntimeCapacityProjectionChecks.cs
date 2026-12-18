using SupraChat.Core;

internal static class RuntimeCapacityProjectionChecks
{
    private static int _checks;
    private static void Check(bool success, string reason)
    {
        _checks++;
        if (!success) throw new InvalidOperationException(reason);
    }
    private static void Reject(Action action)
    {
        _checks++;
        try { action(); } catch (ArgumentException) { return; }
        throw new InvalidOperationException("Invalid resource observation accepted");
    }

    public static void Run()
    {
        var t = DateTimeOffset.UnixEpoch.AddDays(1);
        var binding = new OperationBinding(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            Guid.NewGuid(), Guid.NewGuid(), 1, Guid.NewGuid());
        var scope = new RuntimeObservationScope(binding, Guid.NewGuid(), Guid.NewGuid(), 1,
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var op = OperationLifecycle.Initial(binding);
        var started = OperationLifecycle.Apply(op, new(binding, 1, OperationEventKind.Started, t), binding);
        Check(started.Applied, "Operation fixture did not start");
        op = started.State;
        var checkpoint = new string('a', 64);
        var saved = OperationLifecycle.Apply(op, new(binding, 2, OperationEventKind.Checkpoint, t, checkpoint), binding);
        Check(saved.Applied, "Operation checkpoint fixture refused");
        op = saved.State;
        RuntimeObservationStamp Stamp(Guid source) => new(scope, source, 1, t, false);
        var h = new HarnessTokenSample(Stamp(scope.HarnessSource), new string('b', 64), 2048, 1024, 256, 128);
        var c = new RuntimeTransportSample(Stamp(scope.TransportSource), RuntimeTransportStatus.Closed);
        var b = new RuntimeBackendSample(Stamp(scope.BackendSource), 0, 7, RuntimeBackendStatus.Busy);
        RuntimeCapacityReadout Project(HarnessTokenSample? hs = null, RuntimeTransportSample? ts = null,
            RuntimeBackendSample? bs = null, DateTimeOffset? now = null, OperationLifecycleState? state = null,
            RuntimeObservationScope? suppliedScope = null) =>
            RuntimeCapacityProjection.Project(suppliedScope ?? scope, state ?? op, now ?? t,
                TimeSpan.FromSeconds(10), hs, ts, bs);

        var missing = Project();
        Check(missing.ContextPressure == RuntimePressure.Unknown && missing.BackendStatus is null &&
            missing.TransportStatus is null && missing.HeadroomBeforeCheckpointReserve is null,
            "Missing metrics fabricated capacity");
        var observed = Project(h, c, b);
        Check(observed.ContextPressure == RuntimePressure.HeadroomObserved &&
            observed.HeadroomBeforeCheckpointReserve == 768, "Headroom calculation incorrect");
        // Matches the native donor's busy-after-client-close observation.
        Check(observed.TransportStatus == RuntimeTransportStatus.Closed &&
            observed.BackendStatus == RuntimeBackendStatus.Busy && observed.NativeTaskId == 7 &&
            observed.OperationPhase == OperationPhase.Running && !observed.ProviderTerminalVerified &&
            !observed.CanReleaseBackendCredit, "Transport closure released backend credit");
        var idle = Project(h, c, b with { Status = RuntimeBackendStatus.Idle });
        Check(idle.BackendStatus == RuntimeBackendStatus.Idle && !idle.ProviderTerminalVerified &&
            !idle.CanReleaseBackendCredit && idle.OperationPhase == OperationPhase.Running,
            "Idle poll fabricated terminal outcome or credit");
        Check(observed.OperationCheckpointSha256 == checkpoint && !observed.CheckpointCustodyVerified &&
            !observed.CanAuthorizeReincarnation && !observed.DleReconciled, "Checkpoint reference fabricated custody");
        var pressure = Project(h with { OccupiedTokens = 1664 });
        Check(pressure.HeadroomBeforeCheckpointReserve == 128 &&
            pressure.ContextPressure == RuntimePressure.CheckpointReserveThreatened,
            "Exact reserve boundary not identified");
        Check(Project(h with { OccupiedTokens = 2048 }).HeadroomBeforeCheckpointReserve == -256,
            "Over-reserved pressure hidden");
        var stale = Project(h, c, b, t.AddSeconds(11));
        Check(stale.HarnessFreshness == RuntimeObservationFreshness.Stale &&
            stale.TransportFreshness == RuntimeObservationFreshness.Stale &&
            stale.BackendFreshness == RuntimeObservationFreshness.Stale &&
            stale.ContextPressure == RuntimePressure.Unknown && stale.BackendStatus is null &&
            stale.TransportStatus is null, "Old observations represented as fresh");
        var gap = Project(h with { Stamp = h.Stamp with { CaptureGap = true } }, c,
            b with { Stamp = b.Stamp with { CaptureGap = true } });
        Check(gap.HarnessFreshness == RuntimeObservationFreshness.Gap && gap.HeadroomBeforeCheckpointReserve is null &&
            gap.BackendFreshness == RuntimeObservationFreshness.Gap && gap.BackendStatus is null &&
            gap.TransportStatus == RuntimeTransportStatus.Closed, "One gap erased or invented another plane");
        var successor = scope with { ActorIncarnation = Guid.NewGuid() };
        Reject(() => Project(h, suppliedScope: successor));
        Reject(() => Project(bs: b with { Stamp = b.Stamp with {
            Scope = scope with { BackendEpoch = 2 } } }));
        Reject(() => Project(ts: c with { Stamp = c.Stamp with { Scope = scope with {
            Binding = binding with { AttemptId = Guid.NewGuid() } } } }));
        Reject(() => Project(h with { Stamp = h.Stamp with { SourceId = scope.BackendSource } }));
        Reject(() => Project(h with { Stamp = h.Stamp with { Sequence = 0 } }));
        Reject(() => Project(h with { Stamp = h.Stamp with { ObservedAtUtc = t.AddSeconds(1) } }));
        Reject(() => Project(h with { TokenizerManifestSha256 = "arbitrary-label" }));
        Reject(() => Project(h with { OccupiedTokens = 2049 }));
        Reject(() => Project(h with { CheckpointReserveTokens = 0 }));
        Reject(() => Project(bs: b with { NativeTaskId = null }));
        Reject(() => Project(bs: b with { Slot = -1 }));
        Reject(() => Project(bs: b with { Status = (RuntimeBackendStatus)900 }));
        Reject(() => Project(suppliedScope: scope with { TransportSource = scope.HarnessSource }));
        var completed = OperationLifecycle.Apply(op,
            new(binding, 3, OperationEventKind.Completed, t, new string('c', 64)), binding);
        Check(completed.Applied, "Completion fixture rejected");
        var stillBusy = Project(h, c, b, state: completed.State);
        Check(stillBusy.OperationPhase == OperationPhase.Completed &&
            stillBusy.OperationAcceptance == OperationAcceptance.NotEvaluated &&
            stillBusy.BackendStatus == RuntimeBackendStatus.Busy &&
            !stillBusy.CanReleaseBackendCredit, "Operation completion overrode backend");
        var json = observed.ToJson();
        Check(json.GetProperty("schema").GetString() == "suprachat-runtime-capacity-observation/v1" &&
            !json.GetProperty("can_authorize_effects").GetBoolean() &&
            !json.GetProperty("can_release_backend_credit").GetBoolean(),
            "Automation projection overclaimed authority");
        Console.WriteLine($"SupraChat R9 runtime capacity observation PASS ({_checks} checks; synthetic projection only; no backend credit)");
    }
}
