using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SupraChat.Core;

namespace SupraChat.ContractTests;

/// <summary>Isolated local files and synthetic HTTP only. No actual upstream or account/model calls.</summary>
public static class LocalDriftWatchTests
{
    private static int _checks;
    private static void Check(bool value, string message)
    {
        _checks++;
        if (!value) throw new InvalidOperationException("LocalDriftWatch: " + message);
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = new(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Responses : HttpMessageHandler
    {
        private readonly IReadOnlyList<LocalDriftWatchSource> _sources = LocalDriftWatchService.DescribeContract().Sources;
        public readonly ConcurrentQueue<string> Requests = new();
        public string Mode = "match";
        public int Cancelled;
        public int CancellationStarted;
        public Task? CancellationCleanup;
        public int BodyReads;
        public int BodyCancelled;
        public TaskCompletionSource BodyRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Churn;
        public int Calls => Requests.Count;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var source = _sources.Single(value => value.SourceUri == request.RequestUri!.AbsoluteUri);
            if (request.Method != HttpMethod.Get || request.Content is not null || request.Headers.Authorization is not null || request.Headers.Contains("Cookie"))
                throw new InvalidOperationException("Synthetic transport received credentials, a body, or a non-GET request.");
            Requests.Enqueue(source.SourceUri);
            if (Mode == "hold-body") return new(HttpStatusCode.OK) { Content = new StreamContent(new GatedCancellationStream(this)) };
            if (Mode == "hold")
            {
                try { await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken); }
                catch (OperationCanceledException)
                {
                    Interlocked.Increment(ref CancellationStarted);
                    if (CancellationCleanup is { } cleanup) await cleanup;
                    Interlocked.Increment(ref Cancelled);
                    throw;
                }
            }
            if (Mode == "failure") throw new HttpRequestException("PRIVATE_EXCEPTION_SENTINEL_MUST_NOT_EXPORT");
            if (Mode == "redirect")
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.Redirect);
                redirect.Headers.Location = new Uri("https://untrusted.invalid/private-sentinel");
                return redirect;
            }
            if (Mode == "oversize") return new(HttpStatusCode.OK)
            {
                Content = new UnmeasuredContent(new byte[LocalDriftWatchService.MaximumResponseBytes + 1])
            };
            string version = Mode == "different" ? "999.0.0" : source.PinnedVersion!;
            string json;
            if (source.SourceId.StartsWith("nuget:", StringComparison.Ordinal))
                json = Mode switch
                {
                    "injection" => "{\"versions\":[\"PRIVATE_SENTINEL;execute-code\"]}",
                    "duplicate" => "{\"versions\":[\"1.0.0\"],\"versions\":[\"2.0.0\"]}",
                    "prerelease-only" => "{\"versions\":[\"999.0.0-preview.1\"]}",
                    _ => JsonSerializer.Serialize(new { versions = new[] { "9999.0.0-preview.7", version, "0.0.1" } })
                };
            else json = JsonSerializer.Serialize(new
            {
                tag_name = "rust-v" + version, draft = Mode == "draft", prerelease = false,
                published_at = "2026-11-28T00:00:00Z",
                // Real latest release metadata can exceed 338 KiB. This ignored field must fit the bound.
                body = Mode == "large-github" ? new string('x', 350000) : "ignored-release-body-" + Churn,
                assets = new[] { new { download_count = Churn, name = "PRIVATE_RELEASE_NAME_NOT_EXPORTED" } }
            });
            return new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        }
    }

    // Hold the *body read*, not SendAsync: the production sensor's WaitAsync can
    // settle a cancelled header request before the underlying handler cleanup.
    private sealed class GatedCancellationStream(Responses owner) : MemoryStream
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref owner.BodyReads);
            try { await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken); }
            catch (OperationCanceledException)
            {
                Interlocked.Increment(ref owner.BodyCancelled);
                await owner.BodyRelease.Task;
                throw;
            }
            return 0;
        }
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }

    private sealed class UnmeasuredContent(byte[] bytes) : HttpContent
    {
        protected override bool TryComputeLength(out long length) { length = 0; return false; }
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => stream.WriteAsync(bytes).AsTask();
        protected override Task<Stream> CreateContentReadStreamAsync() => Task.FromResult<Stream>(new MemoryStream(bytes));
    }

    private sealed class StateDirectory : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "suprachat-watch-test-" + Guid.NewGuid().ToString("N"));
        public void Dispose()
        {
            try { if (Directory.Exists(Path)) Directory.Delete(Path, true); }
            catch (IOException) { }
        }
    }

    private static async Task Until(Func<Task<bool>> predicate, string message)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try { while (!await predicate()) await Task.Delay(10, deadline.Token); }
        catch (OperationCanceledException) { throw new InvalidOperationException("LocalDriftWatch: " + message); }
    }

    private static async Task Refused(Func<Task> action, string message)
    {
        bool refused = false;
        try { await action(); }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException) { refused = true; }
        Check(refused, message);
    }

    public static async Task RunAsync()
    {
        _checks = 0;
        await LeaseErrorClassificationAsync();
        await StatusProbesAsync();
        await DefaultsAndSettingsAsync();
        await EvidenceAndBoundsAsync();
        await ReceiptIntegrityAsync();
        CheckCommitCancellationFence();
        await RecoveredSettingsCannotReviveCancelledCohortAsync();
        await LoopAndPauseAsync();
        await CrossProcessLeaseAsync();
        Console.WriteLine($"Local Drift Watch: {_checks} synthetic assertions passed; no public HTTP, model, account, upgrade, or hosted task invoked.");
    }

    private static async Task LeaseErrorClassificationAsync()
    {
        Check(LocalDriftWatchStore.IsLeaseContention(unchecked((int)0x80070020), windows: true, macOS: false) &&
            LocalDriftWatchStore.IsLeaseContention(unchecked((int)0x80070021), windows: true, macOS: false),
            "Windows sharing/lock violations must use their exact HRESULTs");
        Check(LocalDriftWatchStore.IsLeaseContention(11, windows: false, macOS: false) &&
            LocalDriftWatchStore.IsLeaseContention(35, windows: false, macOS: true),
            "Linux and Darwin raw EWOULDBLOCK codes must both be classified for their own platform");
        Check(!LocalDriftWatchStore.IsLeaseContention(35, windows: false, macOS: false) &&
            !LocalDriftWatchStore.IsLeaseContention(11, windows: false, macOS: true) &&
            !LocalDriftWatchStore.IsLeaseContention(32, windows: true, macOS: false),
            "another platform's raw errors must not be mistaken for lease contention");
        foreach (int code in new[] { 5, 13, 28, 95, unchecked((int)0x80070005), unchecked((int)0x80131620), unchecked((int)0x8007000B) })
            Check(!LocalDriftWatchStore.IsLeaseContention(code, windows: true, macOS: false) &&
                !LocalDriftWatchStore.IsLeaseContention(code, windows: false, macOS: false) &&
                !LocalDriftWatchStore.IsLeaseContention(code, windows: false, macOS: true),
                "access, storage, unsupported-lock and unrelated I/O faults must remain fail-closed");

        using var directory = new StateDirectory();
        Directory.CreateDirectory(directory.Path);
        string path = System.IO.Path.Combine(directory.Path, "verification.lock");
        await File.WriteAllTextAsync(path, "");
        bool refused = false;
        try { LocalDriftWatchStore.VerifyExclusiveLock(path); }
        catch (InvalidOperationException error) { refused = error.Message == "DRIFT_WATCH_EXCLUSIVE_LEASE_UNVERIFIED"; }
        Check(refused, "a successful second exclusive open must not be accepted as proof that a lease is enforced");
        using (var held = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            LocalDriftWatchStore.VerifyExclusiveLock(path);
            Check(held.CanRead, "verification must preserve the actual held OS lease");
        }
        using var after = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Check(after.CanRead, "verification must not leak a probe handle after either path");
    }

    private static async Task StatusProbesAsync()
    {
        using var directory = new StateDirectory();
        var sources = LocalDriftWatchService.DescribeContract().Sources;
        var store = new LocalDriftWatchStore(directory.Path, sources);
        var otherStore = new LocalDriftWatchStore(directory.Path, sources);
        var responses = new Responses();
        await using var service = new LocalDriftWatchService(directory.Path, responses, new Clock());
        Check(!store.CheckLeaseBusy() && !Directory.Exists(directory.Path),
            "status probing absent state must not create a directory or a lock file");

        using (var owner = store.TryAcquireCheckLease())
        {
            Check(owner is not null, "status positive control must acquire a real exclusive OS lease");
            using var refused = otherStore.TryOpenStatusProbe();
            Check(refused is null && otherStore.CheckLeaseBusy(),
                "a real held exclusive checker must refuse a status probe and report busy");
        }

        // Hold real probe handles instead of hoping two short reads overlap. This proves
        // that an observer cannot masquerade as a checker to another status observer.
        using (var first = store.TryOpenStatusProbe())
        using (var second = otherStore.TryOpenStatusProbe())
        {
            Check(first is not null && second is not null,
                "independent held status probes must coexist without claiming exclusive checker ownership; " +
                $"firstOpened={first is not null}; secondOpened={second is not null}");
            Check(!store.CheckLeaseBusy() && !otherStore.CheckLeaseBusy(),
                "held status probes with no checker must not report a busy check lease");
            var reads = await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => Task.Run(() => service.ReadStatusAsync())));
            Check(reads.All(status => !status.IsChecking && !status.IsRunningInThisProcess &&
                status.RunnerPresence == "NOT_OBSERVED" && status.State == "PAUSED" && status.LatestReceipt is null),
                "concurrent local status reads must not invent a checker or runner from other status probes");

            using var blockedOwner = store.TryAcquireCheckLease();
            Check(blockedOwner is null, "a held shared status probe must not relax actual exclusive ownership");
            var skipped = await service.CheckNowAsync();
            Check(skipped.CheckDisposition == "ACTIVE_ELSEWHERE" && skipped.CommittedCheckId is null &&
                skipped.LatestReceipt is null && !skipped.IsChecking && !skipped.IsRunningInThisProcess &&
                skipped.RunnerPresence == "NOT_OBSERVED" && responses.Calls == 0,
                "manual contention with held status probes may skip but must not invent a runner, receipt, or HTTP request; " +
                $"disposition={skipped.CheckDisposition}; checking={skipped.IsChecking}; runner={skipped.RunnerPresence}");
        }

        var completed = await service.CheckNowAsync();
        Check(completed.CheckDisposition == "COMPLETED" && completed.CommittedCheckId == completed.LatestReceipt?.CheckId &&
            completed.CommittedCheckId is not null && responses.Calls == sources.Count,
            "released status probes must leave no handle leak and permit one actual bounded manual pass");
    }

    private static async Task DefaultsAndSettingsAsync()
    {
        using var directory = new StateDirectory();
        var clock = new Clock();
        var responses = new Responses();
        await using var service = new LocalDriftWatchService(directory.Path, responses, clock, TimeSpan.FromMilliseconds(20));
        var status = await service.ReadStatusAsync();
        Check(!status.Settings.Enabled && status.Settings.CadenceMinutes == 60 && status.State == "PAUSED", "fresh local state must default off");
        Check(responses.Calls == 0 && status.CheckDisposition == "NONE" && status.CommittedCheckId is null, "construction/status must not check or claim a check");
        var contract = LocalDriftWatchService.DescribeContract();
        Check(contract.Sources.Count == 6 && contract.Sources.All(source => source.PinnedVersion is not null && source.PinEvidenceDigest?.Length == 64),
            "exact supported pins must come from embedded project/catalog resources");
        Check(contract.Sources.All(source => source.SourceUri.StartsWith("https://", StringComparison.Ordinal)) &&
            !contract.ArbitraryUrlsAccepted && !contract.RedirectsAllowed && !contract.UsesCredentials && !contract.InvokesModels &&
            !contract.ExecutesPatchesOrScripts && !contract.InstallsUpdates && !contract.CreatesOperatingSystemTasks,
            "watch contract must remain public HTTPS metadata only");
        Check(LocalDriftWatchService.MaximumResponseBytes == 1048576, "normal large GitHub release metadata must fit an explicit 1 MiB bound");
        var enabled = await service.UpdateSettingsAsync(enabled: true);
        Check(enabled.Settings.Enabled && !enabled.IsRunningInThisProcess && enabled.RunnerPresence == "NOT_OBSERVED" &&
            enabled.State == "ENABLED_NO_RUNNER_OBSERVED" && responses.Calls == 0, "saved enabled intent must not impersonate a running scheduler");

        await using var second = new LocalDriftWatchService(directory.Path, new Responses(), clock);
        await Task.WhenAll(service.UpdateSettingsAsync(enabled: false), second.UpdateSettingsAsync(cadenceMinutes: 120));
        var combined = await second.ReadStatusAsync();
        Check(!combined.Settings.Enabled && combined.Settings.CadenceMinutes == 120 && combined.Settings.PauseEpoch != Guid.Empty,
            "concurrent partial updates must preserve Pause and the cadence without a stale full-state overwrite");
        Check(combined.Settings.Revision != enabled.Settings.Revision, "settings changes need durable revision identity");
        await Refused(() => service.UpdateSettingsAsync(cadenceMinutes: 14), "below-minimum cadence must be rejected");
        await Refused(() => service.UpdateSettingsAsync(cadenceMinutes: 1441), "above-maximum cadence must be rejected");
        bool relativeRejected = false;
        try { await using var invalid = new LocalDriftWatchService("relative-state"); }
        catch (ArgumentException) { relativeRejected = true; }
        Check(relativeRejected, "alternate state directories must be explicit absolute paths");

        string settingsPath = System.IO.Path.Combine(directory.Path, "settings.json");
        const string corrupt = "{\"enabled\":true,\"enabled\":false}";
        await File.WriteAllTextAsync(settingsPath, corrupt);
        Check((await service.ReadStatusAsync()).State == "STATE_INVALID", "duplicate/incomplete settings must fail closed");
        await Refused(() => service.UpdateSettingsAsync(cadenceMinutes: 60), "a partial edit must not silently repair and enable malformed settings");
        Check(await File.ReadAllTextAsync(settingsPath) == corrupt && responses.Calls == 0,
            "refused malformed settings must remain unchanged and must never produce requests");
    }

    private static async Task EvidenceAndBoundsAsync()
    {
        using var directory = new StateDirectory();
        var clock = new Clock();
        var responses = new Responses();
        await using var service = new LocalDriftWatchService(directory.Path, responses, clock);
        var first = await service.CheckNowAsync();
        Check(first.CheckDisposition == "COMPLETED" && first.CommittedCheckId == first.LatestReceipt?.CheckId &&
            first.LatestReceipt?.Outcome == "UPSTREAM_PIN_MATCH" && first.LatestReceiptFresh && !first.Settings.Enabled,
            "Check now must commit its own bounded receipt without enabling the watch");
        var original = first.LatestReceipt!;
        Check(original.Observations.All(value => value.Complete && value.ObservedAtUtc == clock.Now && value.EvidenceDigest?.Length == 64),
            "every successful sensor must retain source, actual observation time and evidence digest");
        Check(!original.RuntimeRegressionProven && !original.ModelBehaviorQualified && !original.UpgradeAuthorized &&
            !original.PatchExecutionAuthorized && !original.ModelInvoked && !original.CredentialsUsed,
            "upstream metadata must not authorize an upgrade or claim runtime/model qualification");
        clock.Now = clock.Now.AddMinutes(1);
        responses.Churn++;
        var again = await service.CheckNowAsync();
        Check(again.LatestReceipt!.Fingerprint == original.Fingerprint && !again.LatestReceipt.ChangedFromPrevious,
            "timestamps, release prose and GitHub counters must not create a new semantic adaptation fingerprint");
        Check(again.LatestReceipt.Observations.Single(value => value.SourceId == "github:openai/codex").EvidenceDigest !=
            original.Observations.Single(value => value.SourceId == "github:openai/codex").EvidenceDigest,
            "raw metadata evidence churn must remain visible in its evidence digest even when semantics match");
        responses.Mode = "large-github";
        Check((await service.CheckNowAsync()).LatestReceipt?.Complete == true,
            "a 350 KiB release with ignored asset/prose metadata must be accepted within the fixed bound");

        responses.Mode = "different";
        var different = await service.CheckNowAsync();
        Check(different.LatestReceipt?.Outcome == "UPSTREAM_VERSION_DIFFERENCE" && different.LatestReceipt.ChangedFromPrevious,
            "an upstream/pin difference is an availability candidate, regardless of runtime behavior");
        var lastObserved = different.LatestReceipt!;
        clock.Now = clock.Now.AddMinutes(2);
        foreach (string mode in new[] { "failure", "redirect", "oversize", "injection", "duplicate", "prerelease-only", "draft" })
        {
            responses.Mode = mode;
            var unknown = await service.CheckNowAsync();
            Check(unknown.CheckDisposition == "UNKNOWN" && unknown.CommittedCheckId == unknown.LatestReceipt?.CheckId &&
                unknown.LatestReceipt?.Complete == false && !unknown.LatestReceiptFresh,
                "failed/malformed/partial sensor must produce an explicit unknown receipt: " + mode);
            foreach (var value in unknown.LatestReceipt!.Observations.Where(value => !value.Complete))
            {
                var retained = lastObserved.Observations.Single(prior => prior.SourceId == value.SourceId);
                Check(value.ObservedAtUtc == retained.ObservedAtUtc && value.LastObservedVersion == retained.LastObservedVersion,
                    "failed observation must retain the previous evidence timestamp/version: " + mode);
            }
            string exported = JsonSerializer.Serialize(unknown);
            Check(!exported.Contains("PRIVATE_", StringComparison.Ordinal) && !exported.Contains("untrusted.invalid", StringComparison.Ordinal),
                "untrusted response, redirect and exception values must never enter a watch receipt");
            // Successful individual endpoints may refresh even when another endpoint failed.
            lastObserved = unknown.LatestReceipt;
        }
        Check(responses.Requests.All(uri => LocalDriftWatchService.DescribeContract().Sources.Any(source => source.SourceUri == uri)),
            "only fixed public sensor URIs may be requested");
        responses.Mode = "match";
        var fresh = await service.CheckNowAsync();
        clock.Now = clock.Now.AddMinutes(66);
        var stale = await service.ReadStatusAsync();
        Check(!stale.LatestReceiptFresh && stale.LatestReceipt!.CompletedAtUtc == fresh.LatestReceipt!.CompletedAtUtc,
            "status reads must not refresh stale evidence");
        clock.Now = fresh.LatestReceipt!.CompletedAtUtc.AddSeconds(-1);
        int calls = responses.Calls;
        var rollback = await service.CheckNowAsync();
        Check(rollback.State == "STATE_INVALID" && rollback.CheckDisposition == "STATE_INVALID" && responses.Calls == calls,
            "clock rollback/future receipt evidence must remain unknown without issuing another check");
    }

    private static async Task ReceiptIntegrityAsync()
    {
        using var directory = new StateDirectory();
        var clock = new Clock();
        var responses = new Responses { Mode = "different" };
        await using var service = new LocalDriftWatchService(directory.Path, responses, clock, TimeSpan.FromMilliseconds(20));
        await service.CheckNowAsync();
        string path = System.IO.Path.Combine(directory.Path, "latest.json");
        string canonical = await File.ReadAllTextAsync(path);
        var mismatch = JsonNode.Parse(canonical)!.AsObject();
        mismatch["outcome"] = "UPSTREAM_PIN_MATCH";
        await File.WriteAllTextAsync(path, mismatch.ToJsonString());
        Check((await service.ReadStatusAsync()).State == "STATE_INVALID", "outcome-only tamper must not contradict observation states under the same fingerprint");
        foreach (var invalid in new JsonNode?[] { JsonValue.Create(true), JsonValue.Create("false"), null })
        {
            var flags = JsonNode.Parse(canonical)!.AsObject();
            if (invalid is null) flags.Remove("upgrade_authorized"); else flags["upgrade_authorized"] = invalid.DeepClone();
            await File.WriteAllTextAsync(path, flags.ToJsonString());
            Check((await service.ReadStatusAsync()).State == "STATE_INVALID", "readonly false authority flags must be validated rather than silently discarded");
        }
        await File.WriteAllTextAsync(path, new string('x', LocalDriftWatchStore.MaximumStateBytes + 1));
        Check((await service.ReadStatusAsync()).State == "STATE_INVALID", "oversize persisted receipts must be bounded and unknown");

        var olderPins = JsonNode.Parse(canonical)!.AsObject();
        olderPins["observations"]!.AsArray()[0]!["pin_evidence_digest"] = new string('f', 64);
        await File.WriteAllTextAsync(path, olderPins.ToJsonString());
        var historical = await service.ReadStatusAsync();
        Check(historical.LatestReceipt is not null && !historical.LatestReceiptFresh,
            "historical source-pin evidence may be retained but must not count as current-build freshness");
        int before = responses.Calls;
        await service.UpdateSettingsAsync(enabled: true);
        using var running = new CancellationTokenSource();
        var loop = service.RunAsync(running.Token);
        await Until(async () => (await service.ReadStatusAsync()).IsRunningInThisProcess, "source-pin fixture loop did not start");
        // Replacing the retained receipt with another build's pin identity must not create a
        // ping-pong loop that defeats the globally saved cadence on every one-second tick.
        for (int i = 0; i < 3; i++)
        {
            olderPins["observations"]!.AsArray()[0]!["pin_evidence_digest"] = new string(i % 2 == 0 ? 'f' : 'e', 64);
            await File.WriteAllTextAsync(path, olderPins.ToJsonString());
            await Task.Delay(40);
        }
        Check(responses.Calls == before && !(await service.ReadStatusAsync()).LatestReceiptFresh,
            "alternating build-pin identities must not defeat the shared attempt cadence or claim current evidence");
        var explicitRefresh = await service.CheckNowAsync();
        Check(explicitRefresh.CheckDisposition == "COMPLETED" && explicitRefresh.LatestReceiptFresh,
            "an explicit Check now can refresh historical pins without relaxing the automatic rate fence; " +
            $"disposition={explicitRefresh.CheckDisposition}; state={explicitRefresh.State}; fresh={explicitRefresh.LatestReceiptFresh}; " +
            $"committed={explicitRefresh.CommittedCheckId is not null}; sourceCalls={responses.Calls - before}");
        running.Cancel();
        await loop;
        Check(responses.Calls == before + LocalDriftWatchService.DescribeContract().Sources.Count,
            "the explicit current-pin refresh must execute exactly one bounded source pass");
    }

    private static void CheckCommitCancellationFence()
    {
        Check(LocalDriftWatchService.CommitBlockReason(true, false, false, true, false) == "CANCELLED",
            "restored settings must not revive a monitor-cancelled cohort");
        Check(LocalDriftWatchService.CommitBlockReason(true, false, false, true, true) == "STORAGE_FAILURE",
            "monitor storage failure must not commit a new UNKNOWN receipt");
        Check(LocalDriftWatchService.CommitBlockReason(true, true, false, true, false) == "PAUSED_DURING_CHECK",
            "durable pause fence must retain its precise disposition");
        Check(LocalDriftWatchService.CommitBlockReason(false, true, false, true, false) == "STATE_INVALID",
            "invalid settings must fail closed even with a cancelled cohort");
        Check(LocalDriftWatchService.CommitBlockReason(true, false, true, true, false) == "CANCELLED",
            "caller cancellation must prevent receipt commit");
        Check(LocalDriftWatchService.CommitBlockReason(true, false, false, false, false) is null,
            "a valid noncancelled check may still commit bounded evidence");
        Check(LocalDriftWatchService.CommitBlockReason(true, false, false, false, true) is null,
            "a prior storage fault must not prevent explicit noncancelled recovery");
    }

    private static async Task RecoveredSettingsCannotReviveCancelledCohortAsync()
    {
        using var directory = new StateDirectory();
        var responses = new Responses();
        await using var service = new LocalDriftWatchService(directory.Path, responses, new Clock());
        await service.UpdateSettingsAsync(enabled: true);
        var prior = await service.CheckNowAsync();
        Check(prior.CommittedCheckId is not null && prior.LatestReceipt?.Complete == true,
            "recovery fixture needs an actual historical receipt");
        string settingsPath = System.IO.Path.Combine(directory.Path, "settings.json");
        string replacement = System.IO.Path.Combine(directory.Path, "fixture-settings.tmp");
        byte[] original = await File.ReadAllBytesAsync(settingsPath);
        async Task ReplaceSettings(byte[] bytes)
        {
            await File.WriteAllBytesAsync(replacement, bytes);
            File.Move(replacement, settingsPath, overwrite: true);
        }
        responses.Mode = "hold-body";
        int expected = LocalDriftWatchService.DescribeContract().Sources.Count;
        using var caller = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var pending = service.CheckNowAsync(caller.Token);
        try
        {
            await Until(() => Task.FromResult(Volatile.Read(ref responses.BodyReads) == expected),
                "all synthetic body reads must be held before corrupting settings");
            await ReplaceSettings(Encoding.UTF8.GetBytes("{invalid-fixture-settings}"));
            await Until(() => Task.FromResult(Volatile.Read(ref responses.BodyCancelled) == expected),
                "monitor must actually cancel all held body reads");
            Check(!caller.IsCancellationRequested && !pending.IsCompleted,
                "cohort must be monitor-cancelled but held before final settings read");
            await ReplaceSettings(original);
            Check((await service.ReadStatusAsync()).Settings.Enabled,
                "the original valid settings and unchanged pause epoch must be restored before releasing body reads");
        }
        finally
        {
            responses.BodyRelease.TrySetResult();
        }
        var refused = await pending.WaitAsync(TimeSpan.FromSeconds(10));
        Check(refused.CheckDisposition == "CANCELLED" && refused.CommittedCheckId is null &&
            refused.LatestReceipt?.CheckId == prior.CommittedCheckId,
            "monitor-cancelled cohort must not refresh evidence after same-epoch settings recovery");
        responses.Mode = "match";
        var recovery = await service.CheckNowAsync();
        Check(recovery.CheckDisposition == "COMPLETED" && recovery.CommittedCheckId is not null &&
            recovery.CommittedCheckId != prior.CommittedCheckId && recovery.LatestReceipt?.Complete == true,
            "a fresh explicit noncancelled check must remain possible");
    }

    private static async Task LoopAndPauseAsync()
    {
        using var directory = new StateDirectory();
        var clock = new Clock();
        var responses = new Responses();
        var otherResponses = new Responses();
        await using var service = new LocalDriftWatchService(directory.Path, responses, clock, TimeSpan.FromMilliseconds(20));
        await using var other = new LocalDriftWatchService(directory.Path, otherResponses, clock, TimeSpan.FromMilliseconds(20));
        using var lifetime = new CancellationTokenSource();
        var loop = service.RunAsync(lifetime.Token);
        await Until(async () => (await service.ReadStatusAsync()).IsRunningInThisProcess, "local loop did not report its own lifetime");
        await Task.Delay(50);
        Check(responses.Calls == 0 && !(await service.ReadStatusAsync()).Settings.Enabled, "Run alone must never enable or poll");
        await other.UpdateSettingsAsync(enabled: true, cadenceMinutes: 15);
        var otherLoop = other.RunAsync(lifetime.Token);
        await Until(async () => (await service.ReadStatusAsync()).LatestReceipt is { Complete: true }, "cross-process-style saved Start was not observed");
        await Task.Delay(100);
        int expected = LocalDriftWatchService.DescribeContract().Sources.Count;
        Check(responses.Calls + otherResponses.Calls == expected,
            "concurrent runners must share the due time and execute one check per cadence");
        clock.Now = clock.Now.AddMinutes(16);
        await Until(() => Task.FromResult(responses.Calls + otherResponses.Calls >= expected * 2), "cadence did not make the next bounded check due");
        await Task.Delay(100);
        Check(responses.Calls + otherResponses.Calls == expected * 2, "a due check must remain single-owner across local runners");
        await other.UpdateSettingsAsync(enabled: false);
        lifetime.Cancel();
        await Task.WhenAll(loop, otherLoop);
        Check(!(await service.ReadStatusAsync()).IsRunningInThisProcess && !(await service.ReadStatusAsync()).Settings.Enabled,
            "foreground cancellation must stop its loop without restoring saved enabled intent");

        responses.Mode = "hold";
        var cleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        responses.CancellationCleanup = cleanup.Task;
        int prior = responses.Calls;
        var manual = service.CheckNowAsync();
        await Until(() => Task.FromResult(responses.Calls >= prior + expected), "manual check did not enter synthetic requests");
        var overlap = await service.CheckNowAsync();
        var busy = await other.CheckNowAsync();
        Check(overlap.CheckDisposition == "ALREADY_CHECKING" && overlap.CommittedCheckId is null &&
            busy.CheckDisposition == "ACTIVE_ELSEWHERE" && busy.CommittedCheckId is null,
            "overlap must explicitly report that no new check committed rather than acknowledging historical evidence");
        var priorReceipt = (await service.ReadStatusAsync()).LatestReceipt!.CheckId;
        await other.UpdateSettingsAsync(enabled: false);
        // A fast subsequent explicit enable must not revive the in-flight operation from the old pause epoch.
        await other.UpdateSettingsAsync(enabled: true);
        LocalDriftWatchStatus fenced;
        try
        {
            fenced = await manual.WaitAsync(TimeSpan.FromSeconds(5));
            Check(fenced.CheckDisposition == "PAUSED_DURING_CHECK" && fenced.CommittedCheckId is null &&
                fenced.LatestReceipt?.CheckId == priorReceipt,
                "Pause/Start must immediately fence the old request cohort and preserve historical evidence without a false completion acknowledgement; " +
                $"disposition={fenced.CheckDisposition}; state={fenced.State}; committed={fenced.CommittedCheckId is not null}; " +
                $"receiptSame={fenced.LatestReceipt?.CheckId == priorReceipt}; cancelled={Volatile.Read(ref responses.Cancelled)}; expected={expected}");
            await Until(() => Task.FromResult(Volatile.Read(ref responses.CancellationStarted) == expected),
                "all six held handlers must observe actual cancellation before their deliberately gated cleanup completes");
            Check(Volatile.Read(ref responses.Cancelled) == 0,
                "the receipt fence must not pretend that deliberately delayed transport cleanup already finished");
        }
        finally
        {
            cleanup.TrySetResult();
            responses.CancellationCleanup = null;
        }
        await Until(() => Task.FromResult(Volatile.Read(ref responses.Cancelled) == expected),
            "all six handlers must acknowledge cancellation within the bounded cleanup deadline");
        Check(Volatile.Read(ref responses.Cancelled) == expected,
            "bounded cancellation verification still requires every actual handler acknowledgement");
        await other.UpdateSettingsAsync(enabled: false);

        prior = responses.Calls;
        var active = service.CheckNowAsync();
        await Until(() => Task.FromResult(responses.Calls >= prior + expected), "disposal fixture did not enter a held manual check");
        await Task.WhenAll(service.DisposeAsync().AsTask(), service.DisposeAsync().AsTask()).WaitAsync(TimeSpan.FromSeconds(5));
        Check(active.IsCompleted && (await active).CheckDisposition == "CANCELLED" && !(await other.ReadStatusAsync()).Settings.Enabled,
            "idempotent disposal must settle manual checks as well as the loop and preserve saved pause");
        await Until(() => Task.FromResult(Volatile.Read(ref responses.Cancelled) == expected * 2),
            "disposal must also cause actual cancellation acknowledgements for its held handlers");
    }

    public static async Task<bool> TryRunFixtureAsync(string[] args)
    {
        if (args is not ["--synthetic-local-watch-lease-fixture", var directory]) return false;
        var store = new LocalDriftWatchStore(directory, LocalDriftWatchService.DescribeContract().Sources);
        await using var lease = store.TryAcquireCheckLease();
        Console.WriteLine(lease is null ? "BUSY" : "LEASED");
        await Console.Out.FlushAsync();
        if (lease is not null) await Console.In.ReadLineAsync();
        return true;
    }

    private static Process StartLeaseFixture(string directory)
    {
        var root = System.IO.Path.GetFullPath(System.IO.Path.Combine(System.IO.Path.GetDirectoryName(typeof(object).Assembly.Location)!, "../../.."));
        var start = new ProcessStartInfo(System.IO.Path.Combine(root, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet"))
        { UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        start.ArgumentList.Add(Assembly.GetExecutingAssembly().Location);
        start.ArgumentList.Add("--synthetic-local-watch-lease-fixture");
        start.ArgumentList.Add(directory);
        return Process.Start(start)!;
    }

    private static async Task CrossProcessLeaseAsync()
    {
        using var directory = new StateDirectory();
        var store = new LocalDriftWatchStore(directory.Path, LocalDriftWatchService.DescribeContract().Sources);
        using (var local = store.TryAcquireCheckLease())
        {
            Check(local is not null, "parent fixture could not acquire OS check lease");
            using var child = StartLeaseFixture(directory.Path);
            string? line = await child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Check(line == "BUSY", "another real process must be refused while the parent holds the OS lease");
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Check(child.ExitCode == 0, "lease-refusal child must finish cleanly");
        }
        using (var child = StartLeaseFixture(directory.Path))
        {
            Check(await child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10)) == "LEASED", "child could not acquire released OS lease");
            var responses = new Responses();
            await using var service = new LocalDriftWatchService(directory.Path, responses, new Clock());
            var result = await service.CheckNowAsync();
            Check(result.CheckDisposition == "ACTIVE_ELSEWHERE" && result.CommittedCheckId is null && responses.Calls == 0,
                "a child-process lease must prevent every HTTP request in another process");
            child.Kill();
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        }
        FileStream? reclaimed = null;
        // Process exit acknowledgement and file-system handle cleanup need not be observed in the
        // same scheduling instant. Retry the real exclusive acquisition within a bounded deadline;
        // never infer release from elapsed time, delete the file, or bypass a still-held lock.
        await Until(() => Task.FromResult((reclaimed = store.TryAcquireCheckLease()) is not null),
            "OS lease did not become exclusively acquirable within the post-exit cleanup deadline");
        using (reclaimed)
            Check(reclaimed is not null, "OS must actually release the lease after abrupt process death without a guessed expiry or lock deletion");
    }
}
