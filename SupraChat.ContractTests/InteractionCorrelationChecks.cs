using System.Text.Json;
using SupraChat.Core;

internal static class InteractionCorrelationChecks
{
    private static void Check(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }

    private static void Reject(Action action)
    {
        try { action(); }
        catch (ArgumentException) { return; }
        throw new InvalidOperationException("Correlation admitted an invalid observation.");
    }

    public static void Run()
    {
        var session = Guid.NewGuid();
        var turn = Guid.NewGuid();
        using var normalizer = new TraceNormalizer(capacityPerSession: 8, maxSessions: 2);
        var capability = normalizer.CreateSession(session);
        normalizer.SetCapture(capability, TraceCaptureMode.Metadata);
        Check(normalizer.TryObserve(capability,
            new TraceObservation(TraceSurface.Synthetic, TraceAdapter.Fixture,
                TraceDirection.Local, TraceEventKind.Request, Origin: "http://localhost/")),
            "Missing actual trace core observation.");
        var page = normalizer.Read(capability);
        Check(page.Events.Count == 1, "Trace fixture missing.");
        var e = page.Events[0];
        var first = new InteractionUiSignal(session, Guid.NewGuid(), turn, 2,
            InteractionUiKind.ToolActivityVisible, e.WallTimeUtc.AddMilliseconds(10), e.EventId);
        var temporal = new InteractionUiSignal(session, Guid.NewGuid(), turn, 1,
            InteractionUiKind.AssistantFirstVisible, e.WallTimeUtc.AddMilliseconds(20));
        var ready = new InteractionUiSignal(session, Guid.NewGuid(), turn, 3,
            InteractionUiKind.ComposerReady, e.WallTimeUtc.AddSeconds(5));
        var binding = new OperationBinding(session, Guid.NewGuid(), Guid.NewGuid(),
            Guid.NewGuid(), Guid.NewGuid(), 0, Guid.NewGuid());
        var work = OperationLifecycle.Initial(binding);
        var result = InteractionCorrelation.Project(page,
            new[] { first, ready, temporal }, new[] { work }, TimeSpan.FromSeconds(1));
        Check(result.SchemaVersion == InteractionCorrelation.SchemaVersion &&
              result.LocalSessionId == session && result.TraceNextCursor == page.NextCursor,
            "Failed to reuse actual trace identity and cursor.");
        Check(result.UiMatches.Select(x => x.SignalId).SequenceEqual(
                new[] { temporal.SignalId, first.SignalId, ready.SignalId }),
            "Did not deterministically preserve UI source order.");
        Check(result.UiMatches[0].Match == InteractionMatchKind.TemporalCandidateUnverified &&
              result.UiMatches[0].TraceEventId is null &&
              result.UiMatches[0].TraceSequence is null,
            "Clock proximity was promoted into exact causality.");
        Check(result.UiMatches[1].Match == InteractionMatchKind.ExplicitLocalReferenceUnattested &&
              result.UiMatches[1].TraceEventId == e.EventId &&
              result.UiMatches[1].TraceSequence == e.GlobalSequence,
            "Exact local reference was not preserved.");
        Check(result.UiMatches[2].Match == InteractionMatchKind.UiOnly &&
              result.UiComposerReadyObserved, "Composer-ready UI observation lost.");
        Check(!result.HostDeliveryConfirmed && !result.HostAwaitingUserConfirmed &&
              !result.DleReconciled && result.Completeness == "UNKNOWN" &&
              result.Provenance == "SUPPLIED_METADATA_NOT_AUTHENTICATED",
            "Visual readiness or adapter observation was incorrectly promoted to host/DLE proof.");
        Check(result.Operations.Count == 1 &&
              result.Operations[0].AttemptId == binding.AttemptId &&
              result.Operations[0].Phase == OperationPhase.Admitted &&
              result.Operations[0].NeedsFurtherReconciliation,
            "Existing operation lifecycle did not survive the projection.");
        var json = result.ToJson().GetRawText();
        Check(json.Contains("suprachat-interaction-correlation/v1", StringComparison.Ordinal) &&
              json.Contains("TEMPORAL_CANDIDATE_UNVERIFIED", StringComparison.Ordinal) &&
              !json.Contains("localhost", StringComparison.Ordinal) &&
              !json.Contains("authorization", StringComparison.OrdinalIgnoreCase),
            "Projection serialization disclosed unallowed browser/traffic material.");

        Reject(() => InteractionCorrelation.Project(page,
            new[] { first with { LocalSessionId = Guid.NewGuid() } },
            Array.Empty<OperationLifecycleState>(), TimeSpan.FromSeconds(1)));
        Reject(() => InteractionCorrelation.Project(page,
            new[] { first, first with { LocalSequence = 9 } },
            Array.Empty<OperationLifecycleState>(), TimeSpan.FromSeconds(1)));
        Reject(() => InteractionCorrelation.Project(page,
            new[] { first, first with { SignalId = Guid.NewGuid() } },
            Array.Empty<OperationLifecycleState>(), TimeSpan.FromSeconds(1)));
        Reject(() => InteractionCorrelation.Project(page,
            new[] { first with { LocalTurnId = Guid.Empty } },
            Array.Empty<OperationLifecycleState>(), TimeSpan.FromSeconds(1)));
        Reject(() => InteractionCorrelation.Project(page,
            new[] { first with { ObservedAtUtc = first.ObservedAtUtc.ToOffset(TimeSpan.FromHours(1)) } },
            Array.Empty<OperationLifecycleState>(), TimeSpan.FromSeconds(1)));
        Reject(() => InteractionCorrelation.Project(page,
            new[] { first with { Kind = (InteractionUiKind)999 } },
            Array.Empty<OperationLifecycleState>(), TimeSpan.FromSeconds(1)));
        Reject(() => InteractionCorrelation.Project(page,
            new[] { first }, new[] { OperationLifecycle.Initial(
                binding with { SessionId = Guid.NewGuid() }) }, TimeSpan.FromSeconds(1)));
        Reject(() => InteractionCorrelation.Project(page,
            new[] { first }, new[] { work, work }, TimeSpan.FromSeconds(1)));
        Reject(() => InteractionCorrelation.Project(page,
            new[] { first }, Array.Empty<OperationLifecycleState>(), TimeSpan.Zero));
        Reject(() => InteractionCorrelation.Project(page,
            Enumerable.Range(1, 129).Select(i => new InteractionUiSignal(
                session, Guid.NewGuid(), turn, i, InteractionUiKind.TabVisible,
                e.WallTimeUtc)).ToArray(),
            Array.Empty<OperationLifecycleState>(), TimeSpan.FromSeconds(1)));
        Reject(() => InteractionCorrelation.Project(page,
            new[] { first }, Array.Empty<OperationLifecycleState>(), TimeSpan.FromMinutes(3)));
        var missing = InteractionCorrelation.Project(page,
            new[] { first with { LinkedTraceEventId = Guid.NewGuid() } },
            Array.Empty<OperationLifecycleState>(), TimeSpan.FromSeconds(1));
        Check(missing.UiMatches.Single().Match == InteractionMatchKind.ExplicitReferenceMissing &&
              missing.UiMatches.Single().TraceEventId is null,
            "Unresolved explicit reference silently fell back to temporal matching.");
        var conflict = InteractionCorrelation.Project(page,
            new[] { first with { ObservedAtUtc = e.WallTimeUtc.AddMinutes(5) } },
            Array.Empty<OperationLifecycleState>(), TimeSpan.FromSeconds(1));
        Check(conflict.UiMatches.Single().Match == InteractionMatchKind.ExplicitReferenceTimeConflict &&
              conflict.UiMatches.Single().TraceEventId is null,
            "Clock contradiction was promoted into verified linkage.");
        var gap = page with { CaptureGap = true };
        Check(InteractionCorrelation.Project(gap, Array.Empty<InteractionUiSignal>(),
            Array.Empty<OperationLifecycleState>(), TimeSpan.FromSeconds(1)).TraceCaptureGap,
            "Trace loss was concealed.");
        var badTrace = page with { Events = new[] { e with { SessionId = Guid.NewGuid() } } };
        Reject(() => InteractionCorrelation.Project(badTrace, Array.Empty<InteractionUiSignal>(),
            Array.Empty<OperationLifecycleState>(), TimeSpan.FromSeconds(1)));
        var noUi = InteractionCorrelation.Project(page, Array.Empty<InteractionUiSignal>(),
            new[] { work }, TimeSpan.FromSeconds(1));
        Check(noUi.UiMatches.Count == 0 && !noUi.UiComposerReadyObserved &&
              noUi.Operations.Count == 1, "No-DOM capture fabricated user interaction.");

        InteractionCorrelationPage ProjectPage(TracePage candidate) => InteractionCorrelation.Project(candidate,
            Array.Empty<InteractionUiSignal>(), Array.Empty<OperationLifecycleState>(), TimeSpan.FromSeconds(1));
        Reject(() => ProjectPage(page with { Events = new[] { e with { HostRunId = Guid.Empty } } }));
        Reject(() => ProjectPage(page with { Events = new[] { e with { MonotonicOffsetMilliseconds = double.PositiveInfinity } } }));
        Reject(() => ProjectPage(page with { NextCursor = 0 }));
        Reject(() => ProjectPage(page with { CaptureGap = false, Events = new[] { e with { CaptureGap = true } } }));
        using var ring = new TraceNormalizer(capacityPerSession: 2, maxSessions: 2);
        var left = ring.CreateSession(session);
        var right = ring.CreateSession();
        ring.SetCapture(left, TraceCaptureMode.Metadata);
        ring.SetCapture(right, TraceCaptureMode.Metadata);
        var sample = new TraceObservation(TraceSurface.Synthetic, TraceAdapter.Fixture,
            TraceDirection.Local, TraceEventKind.Request, SourceSequence: 4);
        Check(ring.TryObserve(left, sample) && ring.TryObserve(right, sample) &&
              ring.TryObserve(left, sample) && ring.TryObserve(left, sample),
            "Interleaved ring fixture failed");
        var overflow = ring.Read(left);
        Check(ProjectPage(overflow).TraceCaptureGap && overflow.TotalEvictedEvents == 1,
            "Legitimate ring loss rejected or hidden");
        var tail = ring.Read(left, overflow.NextCursor);
        Check(!ProjectPage(tail).TraceCaptureGap && tail.TotalEvictedEvents == 1 && tail.Events.Count == 0,
            "Historical eviction incorrectly became new tail loss");
        var firstPage = ring.Read(left, limit: 1);
        Check(ProjectPage(firstPage).TraceNextCursor == firstPage.Events.Single().GlobalSequence,
            "Legitimate pagination rejected");
        Reject(() => ProjectPage(overflow with { Events = new[] {
            overflow.Events[0], overflow.Events[1] with { HostRunId = Guid.NewGuid() } } }));
        Console.WriteLine("SupraChat interaction correlation checks PASS (source-bound synthetic metadata only)");
    }
}
