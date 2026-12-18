using SupraChat.Core;

internal static class UsageCorrelationChecks
{
    private static int _checks;
    private static void Check(bool condition, string description)
    {
        _checks++;
        if (!condition) throw new InvalidOperationException(description);
    }
    private static void Refused(Action action)
    {
        _checks++;
        try { action(); }
        catch (ArgumentException) { return; }
        catch (UnauthorizedAccessException) { return; }
        throw new InvalidOperationException("Bad usage observation accepted.");
    }
    public static void Run()
    {
        var session = Guid.NewGuid();
        var otherSession = Guid.NewGuid();
        var attempt = Guid.NewGuid();
        var producer = Guid.NewGuid();
        var resource = Guid.NewGuid();
        var correlation = Guid.NewGuid();
        var timestamp = DateTimeOffset.UtcNow;
        const string digest = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

        using var normalizer = new TraceNormalizer(capacityPerSession: 4, maxSessions: 2);
        var capability = normalizer.CreateSession(session);
        normalizer.SetCapture(capability, TraceCaptureMode.Metadata);
        Check(normalizer.TryObserve(capability, new TraceObservation(
            TraceSurface.Synthetic, TraceAdapter.Fixture, TraceDirection.Local,
            TraceEventKind.Request)), "Synthetic trace observation failed");
        var trace = normalizer.Read(capability);
        var seq = trace.Events[0].GlobalSequence;
        UsageObservation Make(UsageSurface surface, UsageEventKind kind) =>
            new(Guid.NewGuid(), session, attempt, producer, resource, correlation,
                surface, kind, timestamp);
        var selected = Make(UsageSurface.Skill, UsageEventKind.SkillSelectionDeclared);
        var loaded = Make(UsageSurface.Skill, UsageEventKind.SkillContentRead) with {
            EvidenceSha256 = digest, TraceGlobalSequence = seq,
            TraceHostRunId = trace.Events[0].HostRunId
        };
        var requested = Make(UsageSurface.Plugin, UsageEventKind.PluginToolRequested);
        var returned = Make(UsageSurface.Plugin, UsageEventKind.PluginToolReturned);
        var ui = Make(UsageSurface.BrowserUi, UsageEventKind.UiComposerReady);
        var page = UsageCorrelationProjection.Project(session, trace,
            new[] { selected, loaded, requested, returned, ui });
        Check(page.Schema == "suprachat-usage-correlation/v1", "Schema drift");
        Check(page.Events.Count == 5, "Event loss");
        Check(page.Events.Single(x => x.Observation.EventId == loaded.EventId).TraceMatch ==
            UsageTraceMatch.TraceReferencePresent, "Exact trace reference lost");
        Check(page.Events.Single(x => x.Observation.EventId == selected.EventId).TraceMatch ==
            UsageTraceMatch.NoTraceReference, "Unbound selection invented trace evidence");
        Check(!page.CanProveSkillRouting && !page.CanAuthorizeEffects &&
              !page.CanProveProviderInternals && page.Completeness == "UNKNOWN" &&
              page.EvidenceGrade == "CALLER_SUPPLIED_NOT_ATTESTED",
              "Observation claimed internal capability/authority");
        Check(page.Events.Any(x => x.Observation.Kind == UsageEventKind.SkillSelectionDeclared) &&
              !page.Events.Any(x => x.Observation.Kind == UsageEventKind.SkillApplicationDeclared),
              "Skill selection promoted to application");
        Check(page.Events.Any(x => x.Observation.Kind == UsageEventKind.PluginToolReturned) &&
              !page.Events.Any(x => x.Observation.Kind == UsageEventKind.PluginEffectVerified),
              "Tool return promoted to verified effect");

        // Malformed trace pages must not manufacture a matched usage sequence.
        // Reuse the same TracePageStructure oracle as the other correlation projections.
        var firstTraceEvent = trace.Events[0];
        Refused(() => UsageCorrelationProjection.Project(session,
            trace with { NextCursor = seq + 1 }, new[] { loaded }));
        Refused(() => UsageCorrelationProjection.Project(session,
            trace with { TotalEvictedEvents = 1, EvictedThroughSequence = 0 },
            new[] { loaded }));
        Refused(() => UsageCorrelationProjection.Project(session,
            trace with { Events = new[] { firstTraceEvent with { SessionId = otherSession } } },
            new[] { loaded }));
        Refused(() => UsageCorrelationProjection.Project(session,
            trace with {
                Events = new[] { firstTraceEvent,
                    firstTraceEvent with { GlobalSequence = seq + 1 } },
                NextCursor = seq + 1
            }, new[] { loaded }));
        Refused(() => UsageCorrelationProjection.Project(session,
            trace with {
                Events = new[] { firstTraceEvent,
                    firstTraceEvent with { EventId = Guid.NewGuid(), HostRunId = Guid.NewGuid(),
                        GlobalSequence = seq + 1 } },
                NextCursor = seq + 1
            }, new[] { loaded }));
        Refused(() => UsageCorrelationProjection.Project(session,
            trace with {
                Events = new[] { firstTraceEvent with { CaptureGap = true } },
                CaptureGap = false
            }, new[] { loaded }));
        var validInterleaved = trace with {
            Events = new[] { firstTraceEvent with { GlobalSequence = seq + 2 } },
            NextCursor = seq + 2
        };
        var validInterleavedPage = UsageCorrelationProjection.Project(session,
            validInterleaved, new[] { loaded with { TraceGlobalSequence = seq + 2 } });
        Check(validInterleavedPage.Events[0].TraceMatch == UsageTraceMatch.TraceReferencePresent,
            "Legitimate global trace sequence gaps were rejected");

        Refused(() => UsageCorrelationProjection.Project(otherSession, trace, new[] { selected }));
        Refused(() => UsageCorrelationProjection.Project(session, trace,
            new[] { selected with { SessionId = otherSession } }));
        Refused(() => UsageCorrelationProjection.Project(session, trace,
            new[] { selected with { AttemptId = Guid.Empty } }));
        Refused(() => UsageCorrelationProjection.Project(session, trace,
            new[] { selected with { ProducerIncarnation = Guid.Empty } }));
        Refused(() => UsageCorrelationProjection.Project(session, trace,
            new[] { selected with { ResourceAlias = Guid.Empty } }));
        Refused(() => UsageCorrelationProjection.Project(session, trace,
            new[] { selected with { CorrelationId = Guid.Empty } }));
        Refused(() => UsageCorrelationProjection.Project(session, trace,
            new[] { selected with { EventId = Guid.Empty } }));
        Refused(() => UsageCorrelationProjection.Project(session, trace,
            new[] { selected, selected }));
        Refused(() => UsageCorrelationProjection.Project(session, trace,
            new[] { selected with { Kind = (UsageEventKind)999 } }));
        Refused(() => UsageCorrelationProjection.Project(session, trace,
            new[] { selected with { Surface = UsageSurface.Plugin } }));
        Refused(() => UsageCorrelationProjection.Project(session, trace,
            new[] { loaded with { EvidenceSha256 = null } }));
        Refused(() => UsageCorrelationProjection.Project(session, trace,
            new[] { loaded with { EvidenceSha256 = "PRIVATE-NOT-A-DIGEST" } }));
        Refused(() => UsageCorrelationProjection.Project(session, trace,
            new[] { selected with { TraceGlobalSequence = 0 } }));
        Refused(() => UsageCorrelationProjection.Project(session, trace,
            new[] { loaded with { TraceHostRunId = null } }));
        Refused(() => UsageCorrelationProjection.Project(session, trace,
            new[] { loaded with { TraceHostRunId = Guid.Empty } }));
        Refused(() => UsageCorrelationProjection.Project(session, trace,
            new[] { selected with { TraceHostRunId = trace.Events[0].HostRunId } }));
        Refused(() => UsageCorrelationProjection.Project(session, trace,
            new[] { selected with { ObservedAtUtc = timestamp.ToOffset(TimeSpan.FromHours(2)) } }));
        Refused(() => UsageCorrelationProjection.Project(session, trace,
            Enumerable.Range(0, 65).Select(_ => Make(UsageSurface.Plugin,
                UsageEventKind.PluginDiscovered)).ToArray()));
        var missing = UsageCorrelationProjection.Project(session, trace,
            new[] { loaded with { TraceGlobalSequence = seq + 200 } });
        Check(missing.Events[0].TraceMatch == UsageTraceMatch.TraceReferenceAbsent,
            "Missing trace observation fabricated a join");

        // The same session and numeric sequence can recur after a host restart.
        // Sequence membership alone must not fabricate a cross-run link.
        using var restartedNormalizer = new TraceNormalizer(capacityPerSession: 4, maxSessions: 1);
        var restartedCapability = restartedNormalizer.CreateSession(session);
        restartedNormalizer.SetCapture(restartedCapability, TraceCaptureMode.Metadata);
        Check(restartedNormalizer.TryObserve(restartedCapability, new TraceObservation(
            TraceSurface.Synthetic, TraceAdapter.Fixture, TraceDirection.Local,
            TraceEventKind.Request)), "Restarted synthetic recorder observation failed");
        var restartedTrace = restartedNormalizer.Read(restartedCapability);
        Check(restartedTrace.Events[0].GlobalSequence == seq &&
              restartedTrace.Events[0].HostRunId != trace.Events[0].HostRunId,
            "Restart fixture failed to reproduce sequence collision across host runs");
        var crossRun = UsageCorrelationProjection.Project(session, restartedTrace,
            new[] { loaded });
        Check(crossRun.Events[0].TraceMatch == UsageTraceMatch.TraceReferenceAbsent,
            "Cross-run numeric sequence collision fabricated exact trace membership");
        var rebound = UsageCorrelationProjection.Project(session, restartedTrace,
            new[] { loaded with { TraceHostRunId = restartedTrace.Events[0].HostRunId } });
        Check(rebound.Events[0].TraceMatch == UsageTraceMatch.TraceReferencePresent &&
              !rebound.CanAuthorizeEffects && rebound.EvidenceGrade == "CALLER_SUPPLIED_NOT_ATTESTED",
            "Run-scoped reference incorrectly promoted to proven causality or authority");

        // A structurally valid empty tail is not a match even with the correct
        // host-run identity. The missing event does not imply a failed effect.
        var emptyTail = restartedNormalizer.Read(restartedCapability, afterSequence: seq);
        var emptyTailJoin = UsageCorrelationProjection.Project(session, emptyTail,
            new[] { loaded with { TraceHostRunId = restartedTrace.Events[0].HostRunId } });
        Check(emptyTailJoin.Events.Single().TraceMatch == UsageTraceMatch.TraceReferenceAbsent &&
              emptyTailJoin.Completeness == "UNKNOWN" && !emptyTailJoin.CanAuthorizeEffects,
            "Empty trace tail fabricated a run-scoped witness");
        var wrongRunAbsent = UsageCorrelationProjection.Project(session, restartedTrace,
            new[] { loaded with { TraceGlobalSequence = seq + 1 } });
        Check(wrongRunAbsent.Events.Single().TraceMatch == UsageTraceMatch.TraceReferenceAbsent,
            "Different host run and missing sequence fabricated membership");

        // Ring eviction produces a capture gap, never evidence that the old
        // event did not occur. A formerly valid run-scoped reference is absent
        // from the retained page and cannot authorize an effect.
        using var evicting = new TraceNormalizer(capacityPerSession: 1, maxSessions: 1);
        var evictCap = evicting.CreateSession(session);
        evicting.SetCapture(evictCap, TraceCaptureMode.Metadata);
        var fixture = new TraceObservation(TraceSurface.Synthetic, TraceAdapter.Fixture,
            TraceDirection.Local, TraceEventKind.Request);
        Check(evicting.TryObserve(evictCap, fixture), "Eviction first observation failed");
        var oldPage = evicting.Read(evictCap);
        Check(evicting.TryObserve(evictCap, fixture), "Eviction replacement observation failed");
        var oldEvent = oldPage.Events.Single();
        var evictedPage = evicting.Read(evictCap);
        var evictedJoin = UsageCorrelationProjection.Project(session, evictedPage,
            new[] { loaded with {
                TraceHostRunId = oldEvent.HostRunId, TraceGlobalSequence = oldEvent.GlobalSequence
            } });
        Check(evictedJoin.Events.Single().TraceMatch == UsageTraceMatch.TraceReferenceAbsent &&
              evictedJoin.TraceCaptureGap && evictedJoin.TraceEvictedEvents == 1 &&
              evictedJoin.Completeness == "UNKNOWN" && !evictedJoin.CanAuthorizeEffects,
            "Eviction hid gap or fabricated an exact causal witness");
        normalizer.SetCapture(capability, TraceCaptureMode.Off);
        normalizer.SetCapture(capability, TraceCaptureMode.Metadata);
        var gap = UsageCorrelationProjection.Project(session, normalizer.Read(capability),
            new[] { selected });
        Check(gap.TraceCaptureGap && gap.Completeness == "UNKNOWN",
            "Capture gap not preserved");
        Check(page.Events[0].Observation.AttemptId == attempt,
            "Attempt context changed in correlation");
        Check(page.Events[0].Observation.ResourceAlias == resource,
            "Opaque resource alias lost");
        Check(page.TraceEvictedEvents == 0, "Synthetic history claimed eviction");
        Console.WriteLine($"SupraChat usage-correlation checks PASS ({_checks} checks; synthetic only)");
    }
}
