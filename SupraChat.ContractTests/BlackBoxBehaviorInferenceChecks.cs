using SupraChat.Core;

// Model-free, synthetic contract tests. No real provider/plugin mutations.
internal static class BlackBoxBehaviorChecks
{
    private static int _checks;

    private static void Check(bool condition, string name)
    {
        _checks++;
        if (!condition) throw new InvalidOperationException(name);
    }

    private static void Refuses(Action action)
    {
        _checks++;
        try { action(); }
        catch (ArgumentException) { return; }
        throw new InvalidOperationException("Bad behavior probe accepted");
    }

    public static void Run()
    {
        const string sha1 = "d9a29f5a8a227622762afd49d8dc97283c09f40f";
        const string differentSha1 = "2c56a181c5b75bdb5c162655b1b96b0cf4056254";
        var subject = Guid.NewGuid();
        var environment = Guid.NewGuid();
        var session = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        BlackBoxProbe Probe(BlackBoxSurface surface, BlackBoxOperation operation,
            BlackBoxInputClass input, BlackBoxOutputClass output, string? fingerprint = null) =>
            new(Guid.NewGuid(), subject, environment, session, surface, operation,
                input, output, now, fingerprint);
        var a = Probe(BlackBoxSurface.PluginTool, BlackBoxOperation.FetchResource,
            BlackBoxInputClass.PinnedExisting, BlackBoxOutputClass.Success, sha1);
        var b = a with { ProbeId = Guid.NewGuid() };
        var unavailable = Probe(BlackBoxSurface.PluginTool, BlackBoxOperation.FetchResource,
            BlackBoxInputClass.MissingResource, BlackBoxOutputClass.NotFound);
        var skills1 = Probe(BlackBoxSurface.SkillInventory, BlackBoxOperation.EnumerateCapabilities,
            BlackBoxInputClass.ValidParameters, BlackBoxOutputClass.Success);
        var skills2 = skills1 with { ProbeId = Guid.NewGuid() };
        var skillsRead1 = Probe(BlackBoxSurface.SkillInstructions, BlackBoxOperation.ReadInstructions,
            BlackBoxInputClass.PinnedExisting, BlackBoxOutputClass.Success);
        var skillsRead2 = skillsRead1 with { ProbeId = Guid.NewGuid() };
        var report = BlackBoxBehaviorInference.Infer(new[]
            { a, b, unavailable, skills1, skills2, skillsRead1, skillsRead2 });
        Check(report.Classes.Count == 4, "Expected four input partitions");
        var pinned = report.Classes.Single(x => x.InputClass == BlackBoxInputClass.PinnedExisting &&
            x.Surface == BlackBoxSurface.PluginTool);
        Check(pinned.Status == BlackBoxModelStatus.RepeatedExactFingerprint,
            "Repeated same blob should be observed without mechanistic inference");
        Check(pinned.Samples == 2 && pinned.DistinctSessions == 1,
            "Repeated observations are same session only");
        Check(!pinned.ProvesCacheOrStatelessness && !pinned.CanAuthorizeEffects &&
              !pinned.ProvesClientSkillSelection && pinned.Mechanism == "INTERNAL_IMPLEMENTATION_UNKNOWN",
              "Model fabricated an internal mechanism or authority");
        Check(pinned.SuggestedProbe == BlackBoxSuggestedProbe.ProbeAuthorizedIndependentSession,
            "Independent session discrimination missing");
        Check(report.Classes.Single(x => x.InputClass == BlackBoxInputClass.MissingResource)
            .Status == BlackBoxModelStatus.OneObservation,
            "One 404 does not establish a universal rule");
        Check(report.Classes.Single(x => x.Surface == BlackBoxSurface.SkillInventory)
            .Status == BlackBoxModelStatus.RepeatedOutcomeClass,
            "Skill inventory agreement without digest is class-only");
        Check(report.Classes.Single(x => x.Surface == BlackBoxSurface.SkillInstructions)
            .Status == BlackBoxModelStatus.RepeatedOutcomeClass,
            "Skill content was not cryptographically attested by these probes");
        Check(report.InternalCausalModel == "NOT_IDENTIFIED_BY_IO_ONLY" &&
              report.Completeness == "BOUNDED_SAMPLE",
            "Behavior inference claimed inaccessible internal states");

        var conflict = BlackBoxBehaviorInference.Infer(new[]
            { a, b with { ProbeId = Guid.NewGuid(), ResultFingerprint = differentSha1 } });
        Check(conflict.Classes[0].Status == BlackBoxModelStatus.ConflictingObservedOutputs &&
              conflict.Classes[0].SuggestedProbe == BlackBoxSuggestedProbe.ControlMissingInputDimensions,
              "Observed content counterexample was discarded");
        Check(conflict.Classes[0].WitnessProbeIds.Count == 2,
            "Counterexample provenance lost");
        var outcomeChange = BlackBoxBehaviorInference.Infer(new[]
            { a, b with { ProbeId = Guid.NewGuid(), OutputClass = BlackBoxOutputClass.NotFound } });
        Check(outcomeChange.Classes[0].Status == BlackBoxModelStatus.ConflictingObservedOutputs,
            "Outcome conflict suppressed");
        var newSession = BlackBoxBehaviorInference.Infer(new[]
            { a, b with { ProbeId = Guid.NewGuid(), SessionAlias = Guid.NewGuid() } });
        Check(newSession.Classes[0].DistinctSessions == 2 &&
              !newSession.Classes[0].ProvesCacheOrStatelessness,
              "Cross-session repeat mislabeled as proof of cache");
        var unknown = BlackBoxBehaviorInference.Infer(new[]
            { a with { InputClass = BlackBoxInputClass.Unknown } });
        Check(unknown.Classes[0].Status == BlackBoxModelStatus.InsufficientInputClassification,
            "Unknown input classified as predictive");

        Refuses(() => BlackBoxBehaviorInference.Infer(new[] { a, a }));
        Refuses(() => BlackBoxBehaviorInference.Infer(new[] { a with { ProbeId = Guid.Empty } }));
        Refuses(() => BlackBoxBehaviorInference.Infer(new[] { a with { SubjectAlias = Guid.Empty } }));
        Refuses(() => BlackBoxBehaviorInference.Infer(new[] { a with { EnvironmentAlias = Guid.Empty } }));
        Refuses(() => BlackBoxBehaviorInference.Infer(new[] { a with { SessionAlias = Guid.Empty } }));
        Refuses(() => BlackBoxBehaviorInference.Infer(new[]
            { a with { Surface = (BlackBoxSurface)99 } }));
        Refuses(() => BlackBoxBehaviorInference.Infer(new[]
            { a with { Operation = (BlackBoxOperation)99 } }));
        Refuses(() => BlackBoxBehaviorInference.Infer(new[]
            { a with { InputClass = (BlackBoxInputClass)99 } }));
        Refuses(() => BlackBoxBehaviorInference.Infer(new[]
            { a with { OutputClass = (BlackBoxOutputClass)99 } }));
        Refuses(() => BlackBoxBehaviorInference.Infer(new[]
            { a with { ResultFingerprint = "DO_NOT_INCLUDE_PRIVATE_TEXT" } }));
        Refuses(() => BlackBoxBehaviorInference.Infer(new[]
            { a with { ObservedAtUtc = now.ToOffset(TimeSpan.FromHours(2)) } }));
        Refuses(() => BlackBoxBehaviorInference.Infer(Enumerable.Range(0, 65)
            .Select(_ => a with { ProbeId = Guid.NewGuid() }).ToArray()));

        Check(BlackBoxBehaviorInference.Infer(Array.Empty<BlackBoxProbe>()).Classes.Count == 0,
            "Empty observations should produce no claims");
        Check(report.Schema == "suprachat-behavior-inference/v1", "Schema changed");
        Console.WriteLine($"SupraChat black-box inference checks PASS ({_checks} checks; synthetic only)");
    }
}
