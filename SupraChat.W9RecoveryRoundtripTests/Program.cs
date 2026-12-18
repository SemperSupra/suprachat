using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using SupraChat.Automation;
using SupraChat.Core;
using SupraChat.ProviderContracts;
using static SyntheticWorkspaceRouting;

static void Require(bool b,string label) { if(!b) throw new Exception(label); }
static void Refuse(Action a,string reason)
{
    try { a(); } catch(Exception e) when(e.Message==reason) { return; }
    throw new Exception("EXPECTED_REFUSAL_"+reason);
}
static string Hash(string s)=>Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s)));
static (long Revision,string Digest,string Json) Read(string path)
{
    using var db=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=path,Mode=SqliteOpenMode.ReadOnly,Pooling=false}.ToString());
    db.Open(); using var cmd=db.CreateCommand();
    cmd.CommandText="SELECT schema_id,revision,sha256,json FROM checkpoint WHERE slot=1";
    using var row=cmd.ExecuteReader(); Require(row.Read(),"row");
    return(row.GetInt64(1),row.GetString(2),row.GetString(3));
}
static string RewriteOwnedFixture(string path,JsonObject obj,bool refreshDigest)
{
    var json=obj.ToJsonString();
    var digest=refreshDigest?Hash(json):Read(path).Digest;
    using var db=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=path,Pooling=false}.ToString());
    db.Open(); using var cmd=db.CreateCommand();
    cmd.CommandText="UPDATE checkpoint SET json=$json,sha256=$sha WHERE slot=1";
    cmd.Parameters.AddWithValue("$json",json);cmd.Parameters.AddWithValue("$sha",digest);
    Require(cmd.ExecuteNonQuery()==1,"owned corruption");return digest;
}
static void SeedLegacyCancellationCheckpoint(W9DurableSessionStore legacy, bool providerFixture)
{
    var ledger=new SharedSessionLedger(legacy.Load(),legacy.Save);
    var id=ledger.Open("r72-legacy-open","automation","fixture").Session!.Id;
    var denied=ledger.Change("r72-legacy-reject","automation",id,9,"set-title","not-applied");
    Require(!denied.Applied && denied.Status=="VERSION_CONFLICT","legacy rejection");
    ledger.RevokeOwnGrant(Guid.NewGuid().ToString("N"),id,"automation");
    using var owner=new LocalOwnedStreamControls(Guid.ParseExact(id,"N"));
    var stream=owner.Register(TraceSurface.Synthetic);
    var target=ledger.RegisterCancellationTarget(id,owner,stream);
    var grant=Guid.NewGuid().ToString("N");
    CancellationAdmission Admit()=>new(new(true,"r72-fixture","automation",id,grant),true);
    Require(ledger.PreviewCancellation(id,target,0,0,"r72-legacy-cancel",Admit).Entry is not null,"legacy plan");
    stream.DisposeAsync().AsTask().GetAwaiter().GetResult();
    if (providerFixture)
    {
        Require(ledger.Open("provider-gemini", "automation", "Gemini fixture").Applied, "second fixture session");
        Require(ledger.Open("provider-legacy", "automation", "Legacy fixture",
            "https://chatgpt.com/c/00000000-0000-4000-8000-000000000001").Applied, "legacy URL retained separately");
    }
}
static (long Revision,string Digest,string Json) MakeMigrated(string path, bool providerFixture = false)
{
    using(var legacy=new W9DurableSessionStore(path))
    {
        SeedLegacyCancellationCheckpoint(legacy, providerFixture);
        var original=Read(path);
        SyntheticOwnerControlChecks.VerifyOrdinaryCheckpointJson(legacy.Load()!, original.Json,
            SharedSessionLedger.ControlCheckpointSchema);
        legacy.MigrateRecoveryEnvelope(original.Revision,original.Digest);
    }
    return Read(path);
}

static void VerifySessionLifecycleRoundtrip(string path)
{
    string sessionId;
    using (var store = new W9DurableSessionStore(path))
    {
        var ledger = new SharedSessionLedger(store.Load(), store.Save);
        var opened = ledger.Open("lifecycle-open", "automation", "synthetic").Session!;
        sessionId = opened.Id;
        Require(opened.LifecycleVersion == 0, "new session has initial lifecycle revision");
        var renamed = ledger.Change("lifecycle-rename", "automation", sessionId, 0, "set-title", "renamed").Session!;
        Require(renamed is { Version: 1, LifecycleVersion: 0 }, "rename preserves lifecycle revision");
        var archived = ledger.Change("lifecycle-archive", "automation", sessionId, 1, "archive", null).Session!;
        Require(archived is { IsArchived: true, Version: 2, LifecycleVersion: 2 }, "archive records its revision");
    }

    using (var store = new W9DurableSessionStore(path))
    {
        var ledger = new SharedSessionLedger(store.Load(), store.Save);
        Require(ledger.Inspect(sessionId) is { IsArchived: true, LifecycleVersion: 2 }, "archive survives reopen");
        var restored = ledger.Change("lifecycle-restore", "automation", sessionId, 2, "restore", null);
        Require(restored.Applied && restored.Session is { IsArchived: false, Version: 3, LifecycleVersion: 3 }, "restore advances lifecycle");
        var noChange = ledger.Change("lifecycle-noop-restore", "automation", sessionId, 3, "restore", null).Session!;
        Require(noChange is { Version: 4, LifecycleVersion: 3 }, "idempotent state preserves lifecycle");
    }

    using (var store = new W9DurableSessionStore(path))
    {
        var checkpoint = store.Load()!;
        var ledger = new SharedSessionLedger(checkpoint, store.Save);
        var restored = ledger.Inspect(sessionId)!;
        Require(restored is { IsArchived: false, Version: 4, LifecycleVersion: 3 }, "restored lifecycle survives reopen");
        var prior = ledger.Change("lifecycle-archive", "automation", sessionId, 1, "archive", null);
        Require(prior is { IsReplay: true, Session.LifecycleVersion: 2 } &&
            ledger.Inspect(sessionId)!.LifecycleVersion == 3, "historical archive replay cannot reset lifecycle");

        var legacy = restored with { LifecycleVersion = null };
        var legacyJson = JsonSerializer.SerializeToElement(legacy);
        Require(!legacyJson.TryGetProperty(nameof(SessionLedgerState.LifecycleVersion), out _), "legacy row omits lifecycle revision");
        var legacyLedger = new SharedSessionLedger(checkpoint with { Sessions = [legacy] });
        Require(legacyLedger.Inspect(sessionId)!.LifecycleVersion is null, "legacy row retains unknown lifecycle revision");
        Require(legacyLedger.Change("legacy-archive", "automation", sessionId, legacy.Version, "archive", null)
            .Session is { IsArchived: true, LifecycleVersion: 5 }, "legacy row acquires revision on transition");

        Refuse(() => new SharedSessionLedger(checkpoint with { Sessions = [restored with { LifecycleVersion = 5 }] }),
            "INVALID_LEDGER_SESSION");
    }
    Console.WriteLine("W9_SESSION_LIFECYCLE_ROUNDTRIP_PASS");
}
static void VerifyStrictCheckpointDecoding(string root)
{
    foreach (var duplicate in new[] { false, true })
    {
        var path = Path.Combine(root, duplicate ? "legacy-duplicate.sqlite" : "legacy-unknown.sqlite");
        using var store = new W9DurableSessionStore(path);
        var ledger = new SharedSessionLedger(store.Load(), store.Save);
        Require(ledger.Open("strict-legacy-open", "automation", "synthetic").Applied, "strict seed");
        var original = Read(path);
        var payload = JsonNode.Parse(original.Json)!.AsObject();
        payload["Sessions"]![0]!["SyntheticFutureProviderBinding"] = "fixture-only";
        var json = duplicate
            ? "{\"Sequence\":0," + original.Json[1..]
            : payload.ToJsonString();
        using (var db = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = path, Pooling = false }.ToString()))
        {
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "UPDATE checkpoint SET json=$json,sha256=$digest WHERE slot=1";
            cmd.Parameters.AddWithValue("$json", json);
            cmd.Parameters.AddWithValue("$digest", Hash(json));
            Require(cmd.ExecuteNonQuery() == 1, "strict fixture mutation");
        }
        var invalid = Read(path);
        Refuse(() => store.Load(), "CHECKPOINT_JSON_INVALID");
        Refuse(() => store.MigrateRecoveryEnvelope(invalid.Revision, invalid.Digest), "CHECKPOINT_JSON_INVALID");
        Require(Read(path) == invalid, "legacy rejection leaves row untouched");
    }

    foreach (var schema in new[] { SharedSessionLedger.Schema, SharedSessionLedger.ControlCheckpointSchema })
    {
        var path = Path.Combine(root, (schema == SharedSessionLedger.Schema ? "v1" : "v2") + "-owner-null.sqlite");
        using var store = new W9DurableSessionStore(path);
        if (schema == SharedSessionLedger.ControlCheckpointSchema)
            SeedLegacyCancellationCheckpoint(store, providerFixture: false);
        else
            Require(new SharedSessionLedger(store.Load(), store.Save)
                .Open("strict-null-open", "automation", "synthetic").Applied, "strict null seed");

        var payload = JsonNode.Parse(Read(path).Json)!.AsObject();
        Require(payload["Schema"]!.GetValue<string>() == schema, "strict null case is ordinary schema");
        payload[nameof(SessionLedgerCheckpoint.SyntheticOwnerControl)] = null;
        RewriteOwnedFixture(path, payload, refreshDigest: true);
        var invalid = Read(path);
        Require(invalid.Json.Contains("\"SyntheticOwnerControl\":null", StringComparison.Ordinal), "fixture member is explicitly null");
        Refuse(() => store.Load(), "CHECKPOINT_JSON_INVALID");
        Refuse(() => store.MigrateRecoveryEnvelope(invalid.Revision, invalid.Digest), "CHECKPOINT_JSON_INVALID");
        Require(Read(path) == invalid, "ordinary rejection preserves the original row");
    }

    var recoveredPath = Path.Combine(root, "inner-unknown.sqlite");
    var recovered = MakeMigrated(recoveredPath);
    var envelope = JsonNode.Parse(recovered.Json)!.AsObject();
    var inner = JsonNode.Parse(envelope["legacy_json"]!.GetValue<string>())!.AsObject();
    inner["Sessions"]![0]!["SyntheticFutureProviderBinding"] = "fixture-only";
    var invalidInner = inner.ToJsonString();
    envelope["legacy_json"] = invalidInner;
    envelope["legacy_sha256"] = Hash(invalidInner);
    var digest = RewriteOwnedFixture(recoveredPath, envelope, refreshDigest: true);
    var invalidRecovery = Read(recoveredPath);
    Refuse(() => { using var rejected = W9DurableSessionStore.OpenRecoveryFixture(recoveredPath,
        recovered.Revision, digest); }, "CHECKPOINT_JSON_INVALID");
    Require(Read(recoveredPath) == invalidRecovery, "inner rejection leaves row untouched");
    Console.WriteLine("R115_STRICT_CHECKPOINT_DECODING_PASS");
}

static void VerifyHistory(SharedSessionLedger ledger)
{
    var replay=ledger.Open("r72-legacy-open","automation","fixture");
    Require(replay.IsReplay && replay.Applied,"legacy first success");
    var denied=ledger.Change("r72-legacy-reject","automation",replay.Session!.Id,9,"set-title","not-applied");
    Require(denied.IsReplay && !denied.Applied && denied.Status=="VERSION_CONFLICT","legacy first rejection");
    Require(!ledger.InspectAll().ChatSubmissionAllowed && !ledger.InspectAll().TerminalExecutionAllowed,"no effect admission");
}
static void VerifyJournal(string json)
{
    using var outer=JsonDocument.Parse(json);
    var cp=JsonSerializer.Deserialize<SessionLedgerCheckpoint>(outer.RootElement.GetProperty("legacy_json").GetString()!)!;
    Require(cp.CancellationJournal!.Length==1 && cp.RevokedGrantIds!.Length==1,"journal and revocations retained");
    Require(cp.CancellationJournal[0].Confirmed is null && cp.CancellationJournal[0].Stages.Length==0,"no cancellation replay");
    Require(!outer.RootElement.GetProperty("runtime_admitted").GetBoolean(),"runtime not admitted");
}
static int Spawn(string mode,string path,string fault,long revision,string digest)
{
    var psi=new ProcessStartInfo(Environment.ProcessPath!){UseShellExecute=false};
    if(Path.GetFileNameWithoutExtension(Environment.ProcessPath!)=="dotnet") psi.ArgumentList.Add(typeof(Program).Assembly.Location);
    foreach(var arg in new[]{mode,path,fault,revision.ToString(),digest}) psi.ArgumentList.Add(arg);
    using var child=Process.Start(psi)!;
    if(!child.WaitForExit(30000)){child.Kill(true);child.WaitForExit();throw new Exception("CHILD_TIMEOUT");}
    return child.ExitCode;
}
static W9DurableSessionStore.ProviderCheckpointBinding[] ProviderSeeds(string envelope)
{
    using var outer = JsonDocument.Parse(envelope);
    var checkpoint = JsonSerializer.Deserialize<SessionLedgerCheckpoint>(
        outer.RootElement.GetProperty("legacy_json").GetString()!)!;
    return
    [
        new(checkpoint.Sessions.Single(session => session.Title == "fixture").Id,
            "chatgpt", "account-a", "profile-a"),
        new(checkpoint.Sessions.Single(session => session.Title == "Gemini fixture").Id,
            "gemini", "account-b", "profile-b")
    ];
}

static SessionLedgerResult CommitProviderMetadata(SharedSessionLedger ledger, string sessionId) =>
    ledger.Change("provider-commit", "automation", sessionId, 0, "set-title", "Renamed fixture");

static void VerifyRestoredRoutes(
    IReadOnlyList<W9DurableSessionStore.ProviderCheckpointBinding> restored,
    string chatGptSessionId, string geminiSessionId)
{
    RestoredWorkspaceIdentity Identity(string sessionId)
    {
        var row = restored.Single(binding => binding.SessionId == sessionId);
        return new(row.SessionId, row.ProviderId, row.AccountRef, row.WebProfileRef);
    }

    // The host-side fixture supplies these independently of the reopened row.
    // In particular, no auth, ledger or selection generation comes from storage.
    static WorkspaceSelection Authority(string session, string provider, string account, string profile, long selection) =>
        new(session, selection,
            new ProviderBinding(ProviderAdmission.BindingSchemaV2, "authority-" + provider, session,
                provider, ProviderSurface.Web, account, "web-default", provider + "-web", "caps-v1",
                AuthGeneration: 5, SessionEpoch: 9, BindingRevision: 7, AdapterVersion: "fixture-v1")
            { WebProfileRef = profile });

    var chatGpt = Identity(chatGptSessionId);
    var gemini = Identity(geminiSessionId);
    var chatGptAuthority = Authority(chatGptSessionId, "chatgpt", "account-a", "profile-a", 3);
    var geminiAuthority = Authority(geminiSessionId, "gemini", "account-b", "profile-b", 4);
    var operation = Op(chatGptAuthority.Binding!) with
    {
        Schema = ProviderAdmission.OperationSchemaV2,
        IntendedSurface = ProviderSurface.Web,
        WebProfileRef = "profile-a"
    };
    var observation = new WorkspaceObservation(3, operation, "https://chatgpt.com/c/fixture");

    Require(ResolveRestored(chatGpt, null) == new WorkspaceRoute("LIVE_AUTHORITY_REQUIRED"),
        "restored identity alone provides no Home route");
    Require(ResolveRestored(chatGpt, new WorkspaceSelection(chatGptSessionId, 3, null, true), observation)
        == new WorkspaceRoute("LIVE_AUTHORITY_REQUIRED"), "legacy fallback cannot authorize restored observation");
    Require(ResolveRestored(chatGpt, null, observation) == new WorkspaceRoute("LIVE_AUTHORITY_REQUIRED"),
        "observation cannot supply its own authority");
    Require(ResolveRestored(chatGpt, chatGptAuthority) == new WorkspaceRoute("HOME_ROUTE", "https://chatgpt.com/", "profile-a"),
        "restored ChatGPT route uses matching host authority");
    Require(ResolveRestored(gemini, geminiAuthority) == new WorkspaceRoute("HOME_ROUTE", "https://gemini.google.com/", "profile-b"),
        "restored Gemini route uses its own profile");
    Require(ResolveRestored(chatGpt, geminiAuthority) == new WorkspaceRoute("RESTORED_BINDING_MISMATCH"),
        "other session cannot use restored binding");
    Require(ResolveRestored(chatGpt, chatGptAuthority with { Binding = chatGptAuthority.Binding! with { AccountRef = "other" } })
        == new WorkspaceRoute("RESTORED_BINDING_MISMATCH"), "wrong live account refused");
    Require(ResolveRestored(chatGpt, chatGptAuthority with { Binding = chatGptAuthority.Binding! with { WebProfileRef = "profile-b" } })
        == new WorkspaceRoute("RESTORED_BINDING_MISMATCH"), "wrong live profile refused");
    Require(ResolveRestored(chatGpt, chatGptAuthority, observation)
        == new WorkspaceRoute("OBSERVATION_ROUTE", observation.Target, "profile-a"), "current observation matches restored identity");
    Require(ResolveRestored(chatGpt, chatGptAuthority, observation with { SelectionGeneration = 1 })
        == new WorkspaceRoute("STALE_SELECTION"), "pre-reopen selection cannot observe");
    Require(ResolveRestored(chatGpt, chatGptAuthority, observation with { Operation = operation with { SessionEpoch = 8 } })
        == new WorkspaceRoute("STALE_GENERATION"), "stale session epoch cannot observe");
    Require(ResolveRestored(chatGpt, chatGptAuthority, observation with { Operation = operation with { AuthGeneration = 4 } })
        == new WorkspaceRoute("STALE_GENERATION"), "stale auth generation cannot observe");
    Require(ResolveRestored(chatGpt, chatGptAuthority, observation with { Operation = operation with { BindingRevision = 6 } })
        == new WorkspaceRoute("STALE_GENERATION"), "stale live binding revision cannot observe");
    Require(ResolveRestored(chatGpt, chatGptAuthority, observation with { Target = "https://gemini.google.com/" })
        == new WorkspaceRoute("ORIGIN_REFUSED"), "restored route refuses foreign origin");
}

static void VerifyProviderRoundtrip(string root)
{
    foreach (var fault in new[] { "NORMAL", "RECOVERY_BEFORE_COMMIT", "RECOVERY_AFTER_COMMIT" })
    {
        var path = Path.Combine(root, "provider-" + fault + ".sqlite");
        var before = MakeMigrated(path, providerFixture: true);
        var seeds = ProviderSeeds(before.Json);
        if (fault == "NORMAL")
        {
            using var store = W9DurableSessionStore.OpenProviderRecoveryFixture(path, before.Revision, before.Digest);
            Refuse(() => store.CreateRecoveryFixtureLedger(), "RECOVERY_FIXTURE_SINGLE_LEDGER_REQUIRED");
            Refuse(() => store.CreateProviderRecoveryFixtureLedger(
                [seeds[0] with { WebProfileRef = "https://example.test/" }]), "PROVIDER_BINDINGS_INVALID");
            Refuse(() => store.CreateProviderRecoveryFixtureLedger(
                [seeds[0], seeds[1] with { ProviderId = seeds[0].ProviderId, WebProfileRef = seeds[0].WebProfileRef }]),
                "PROVIDER_PROFILE_AUTHORITY_CONFLICT");
            Refuse(() => store.CreateProviderRecoveryFixtureLedger(
                [seeds[0], seeds[1] with { WebProfileRef = seeds[0].WebProfileRef }]),
                "PROVIDER_PROFILE_AUTHORITY_CONFLICT");
            Refuse(() => store.CreateProviderRecoveryFixtureLedger([seeds[0], seeds[0]]), "PROVIDER_BINDINGS_INVALID");
            Refuse(() => store.CreateProviderRecoveryFixtureLedger(
                [seeds[0] with { SessionId = Guid.NewGuid().ToString("N") }]), "PROVIDER_BINDINGS_INVALID");
            Require(Read(path) == before, "invalid seeds cannot write");
            var ownedSeeds = seeds.ToArray();
            var ledger = store.CreateProviderRecoveryFixtureLedger(ownedSeeds);
            Refuse(() => store.CreateProviderRecoveryFixtureLedger(seeds), "RECOVERY_FIXTURE_SINGLE_LEDGER_REQUIRED");
            ownedSeeds[0] = ownedSeeds[0] with { WebProfileRef = "changed-after-admission" };
            VerifyHistory(ledger);
            Require(Read(path) == before, "opening and replay cannot promote the checkpoint");
            Require(CommitProviderMetadata(ledger, seeds[0].SessionId).Applied, "provider checkpoint committed");
            Require(store.ReadProviderFixtureBindings().SequenceEqual(seeds), "input bindings frozen");
        }
        else
        {
            Require(Spawn("provider-write", path, fault, before.Revision, before.Digest) ==
                (fault == "RECOVERY_BEFORE_COMMIT" ? 88 : 89), "provider crash boundary");
            if (fault == "RECOVERY_BEFORE_COMMIT")
            {
                Require(Read(path) == before, "provider rollback preserves exact old row");
                Require(Spawn("provider-write", path, "NONE", before.Revision, before.Digest) == 0,
                    "provider fresh attempt after rollback");
            }
        }

        var after = Read(path);
        Require(after.Revision == before.Revision + 1 && after.Digest == Hash(after.Json), "one provider commit");
        VerifyJournal(after.Json);
        Refuse(() => { using var old = new W9DurableSessionStore(path); }, "UNSUPPORTED_DURABLE_SCHEMA");
        Refuse(() => { using var old = W9DurableSessionStore.OpenRecoveryFixture(path, after.Revision, after.Digest); },
            "RECOVERY_SCHEMA_REQUIRED");
        Refuse(() => { using var old = W9DurableSessionStore.OpenTypedRecoveryFixture(path, after.Revision, after.Digest); },
            "RECOVERY_SCHEMA_REQUIRED");
        Refuse(() => { using var stale = W9DurableSessionStore.OpenProviderRecoveryFixture(path, before.Revision, before.Digest); },
            "RECOVERY_BINDING_MISMATCH");
        using (var recovered = W9DurableSessionStore.OpenProviderRecoveryFixture(path, after.Revision, after.Digest))
        {
            Refuse(() => recovered.CreateProviderRecoveryFixtureLedger(seeds), "PROVIDER_BINDINGS_ALREADY_PERSISTED");
            var copy = recovered.ReadProviderFixtureBindings();
            Require(copy.SequenceEqual(seeds), "two provider bindings round trip");
            VerifyRestoredRoutes(copy, seeds[0].SessionId, seeds[1].SessionId);
            Require(Read(path) == after, "read-only routing leaves reopened row unchanged");
            copy[0] = copy[0] with { WebProfileRef = "changed-after-read" };

            var ledger = recovered.CreateProviderRecoveryFixtureLedger();
            VerifyHistory(ledger);
            var replay = CommitProviderMetadata(ledger, seeds[0].SessionId);
            Require(replay.Applied && replay.IsReplay, "provider commit first outcome survives restart");
            var legacy = ledger.InspectAll().Sessions.Single(session => session.Title == "Legacy fixture");
            Require(legacy.ConversationUrl is not null && seeds.All(binding => binding.SessionId != legacy.Id),
                "legacy URL remains unbound");
            Require(recovered.ReadProviderFixtureBindings().SequenceEqual(seeds), "read returns a defensive copy");
        }
        Require(Read(path) == after, "reopen, stale and replay paths never write");
        if (fault == "NORMAL")
        {
            using (var continued = W9DurableSessionStore.OpenProviderRecoveryFixture(path, after.Revision, after.Digest))
            {
                var ledger = continued.CreateProviderRecoveryFixtureLedger();
                Require(ledger.Change("provider-second-commit", "automation", seeds[1].SessionId,
                    0, "set-title", "Renamed Gemini fixture").Applied, "v4 updates existing checkpoint row");
            }
            var written = Read(path);
            Require(written.Revision == after.Revision + 1, "v4 continued revision");
            using (var continued = W9DurableSessionStore.OpenProviderRecoveryFixture(path, written.Revision, written.Digest))
            {
                Require(continued.ReadProviderFixtureBindings().SequenceEqual(seeds), "continued write preserves bindings");
            }

            var tampered = JsonNode.Parse(written.Json)!.AsObject();
            tampered["provider_bindings"]![0]!["UnknownField"] = "fixture-only";
            var digest = RewriteOwnedFixture(path, tampered, refreshDigest: true);
            var rejectedRow = Read(path);
            try
            {
                using var rejected = W9DurableSessionStore.OpenProviderRecoveryFixture(path, written.Revision, digest);
                throw new Exception("unknown provider field accepted");
            }
            catch (JsonException) { }
            Require(Read(path) == rejectedRow, "unknown field rejection leaves row untouched");
        }
        Console.WriteLine("R110_PROVIDER_CHECKPOINT_CASE_PASS " + fault);
    }
    Console.WriteLine("R110_PROVIDER_CHECKPOINT_ROUNDTRIP_PASS");
    Console.WriteLine("R114_REOPENED_PROVIDER_ROUTE_BRIDGE_PASS checks_per_reopen=14 checkpoint_write=false browser_opened=false");
}

Environment.SetEnvironmentVariable("SUPRACHAT_W9_DISPOSABLE_ONLY","yes");
if(args is [var mode,var childPath,var childFault,var childRevision,var childDigest])
{
    Environment.SetEnvironmentVariable("SUPRACHAT_W9_RDTE_FAULTS","1");
    Environment.SetEnvironmentVariable("SUPRACHAT_W9_FAULT",childFault);
    if (mode == "synthetic-owner-pause")
    {
        SyntheticOwnerControlChecks.CommitCrashPause(childPath);
        return 0;
    }
    if(mode=="lock")
    {
        try { using var blocked=W9DurableSessionStore.OpenRecoveryFixture(childPath,long.Parse(childRevision),childDigest); return 2; }
        catch(IOException) { return 77; }
    }
    if (mode == "provider-write")
    {
        var seeds = ProviderSeeds(Read(childPath).Json);
        using var provider = W9DurableSessionStore.OpenProviderRecoveryFixture(
            childPath, long.Parse(childRevision), childDigest);
        var providerLedger = provider.CreateProviderRecoveryFixtureLedger(seeds);
        VerifyHistory(providerLedger);
        Require(CommitProviderMetadata(providerLedger, seeds[0].SessionId).Applied, "provider child commit");
        return 0;
    }
    Require(mode=="write","fixture mode");
    using var store=W9DurableSessionStore.OpenRecoveryFixture(childPath,long.Parse(childRevision),childDigest);
    var ledger=store.CreateRecoveryFixtureLedger();
    VerifyHistory(ledger);
    Require(ledger.Open("r72-new-open","automation","restored").Applied,"new metadata commit");
    return 0;
}
Environment.SetEnvironmentVariable("SUPRACHAT_W9_RDTE_FAULTS",null);
var root=Path.Combine(Path.GetTempPath(),"suprachat-r72-recovery-"+Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
try
{
    foreach(var fault in new[]{"NORMAL","RECOVERY_BEFORE_COMMIT","RECOVERY_AFTER_COMMIT"})
    {
        var path=Path.Combine(root,fault+".sqlite");
        var before=MakeMigrated(path);
        using(var store=W9DurableSessionStore.OpenRecoveryFixture(path,before.Revision,before.Digest))
        {
            var ledger=store.CreateRecoveryFixtureLedger();
            VerifyHistory(ledger);
            Refuse(()=>store.CreateRecoveryFixtureLedger(),"RECOVERY_FIXTURE_SINGLE_LEDGER_REQUIRED");
            Refuse(()=>store.Load(),"RECOVERY_FIXTURE_LEDGER_ONLY");
            Require(Spawn("lock",path,"NONE",before.Revision,before.Digest)==77,"competing host refused");
            if(fault=="NORMAL") Require(ledger.Open("r72-new-open","automation","restored").Applied,"new commit");
        }
        if(fault!="NORMAL")
        {
            Require(Spawn("write",path,fault,before.Revision,before.Digest)==(fault=="RECOVERY_BEFORE_COMMIT"?88:89),"crash boundary");
            if(fault=="RECOVERY_BEFORE_COMMIT")
            {
                Require(Read(path)==before,"uncommitted row unchanged");
                Require(Spawn("write",path,"NONE",before.Revision,before.Digest)==0,"fresh attempt after rollback");
            }
        }
        var after=Read(path);
        Require(after.Revision==before.Revision+1 && after.Digest==Hash(after.Json),"one commit");
        VerifyJournal(after.Json);
        Refuse(()=>{using var old=new W9DurableSessionStore(path);},"UNSUPPORTED_DURABLE_SCHEMA");
        Refuse(()=>{using var stale=W9DurableSessionStore.OpenRecoveryFixture(path,before.Revision,before.Digest);},"RECOVERY_BINDING_MISMATCH");
        using(var recovered=W9DurableSessionStore.OpenRecoveryFixture(path,after.Revision,after.Digest))
        {
            var ledger=recovered.CreateRecoveryFixtureLedger();VerifyHistory(ledger);
            var replay=ledger.Open("r72-new-open","automation","restored");
            Require(replay.IsReplay && replay.Applied && ledger.InspectAll().Sessions.Count==2,"committed outcome retained");
        }
        Require(Read(path)==after,"no duplicate write");
        Console.WriteLine("R72_W9_ROUNDTRIP_CASE_PASS "+fault);
    }
    var goodPath=Path.Combine(root,"good.sqlite");var good=MakeMigrated(goodPath);
    var otherPath=Path.Combine(root,"other.sqlite");var other=MakeMigrated(otherPath);
    Refuse(()=>{using var wrong=W9DurableSessionStore.OpenRecoveryFixture(otherPath,good.Revision,good.Digest);},"RECOVERY_BINDING_MISMATCH");
    Require(Read(otherPath)==other,"other unchanged");
    foreach(var scenario in new[]{"outer","inner","metadata","unknown"})
    {
        var path=Path.Combine(root,scenario+".sqlite");var row=MakeMigrated(path);
        var obj=JsonNode.Parse(row.Json)!.AsObject();
        if(scenario=="outer") obj["legacy_json"]="tampered";
        else if(scenario=="inner") obj["legacy_sha256"]=new string('0',64);
        else if(scenario=="metadata") obj["workspaces"]=new JsonArray(JsonValue.Create("not-yet-admitted"));
        else obj["unknown_field"]=true;
        var digest=RewriteOwnedFixture(path,obj,scenario!="outer");
        var reason=scenario switch {"outer"=>"RECOVERY_OUTER_DIGEST_MISMATCH","inner"=>"RECOVERY_INNER_DIGEST_MISMATCH",
            "metadata"=>"RECOVERY_METADATA_NOT_ADMITTED",_=>"RECOVERY_ENVELOPE_INVALID"};
        Refuse(()=>{using var rejected=W9DurableSessionStore.OpenRecoveryFixture(path,row.Revision,digest);},reason);
    }
    VerifyStrictCheckpointDecoding(root);
    VerifySessionLifecycleRoundtrip(Path.Combine(root, "session-lifecycle.sqlite"));
    VerifyProviderRoundtrip(root);
    SyntheticOwnerControlChecks.Verify(root, (mode, path, fault) => Spawn(mode, path, fault, 0, "synthetic"), Read);
    Console.WriteLine("R72_W9_RECOVERY_ROUNDTRIP_PASS");
    return 0;
}
finally { Directory.Delete(root,true); }
