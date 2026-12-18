using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using SupraChat.Core;

namespace SupraChat.Automation;

/// <summary>
/// Experimental W9 single-writer SQLite snapshot for THE W6 in-memory ledger.
/// Stores complete session+event+first-outcome checkpoint atomically before
/// HTTP admission acknowledges any mutable metadata operation.
/// Deliberately not a production user-data store or a remote DLE.
/// </summary>
public sealed class W9DurableSessionStore : IDisposable
{
    private const string StoreSchema = "suprachat-w9-w6-checkpoint/v1";
    private static readonly JsonSerializerOptions CheckpointJsonOptions = new()
    {
        UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false
    };
    private readonly FileStream _ownerLock;
    private readonly SqliteConnection _db;
    private readonly string? _testFault;
    private bool _migrationSealed;
    private readonly bool _recoveryFixture;
    private readonly bool _typedFixture;
    private readonly bool _providerFixture;
    private ProviderCheckpointBinding[]? _providerBindings;
    internal const string ProviderStoreSchema = "suprachat-w9-w6-provider-recovery-envelope/v4";
    internal sealed record ProviderCheckpointBinding(
        string SessionId, string ProviderId, string AccountRef, string WebProfileRef);
    private string _recoverySchema = RecoveryStoreSchema;
    private RecoveryMetadataSnapshot? _typedMetadata;
    private Func<SessionLedgerCheckpoint,RecoveryMetadataSnapshot?,RecoveryMetadataSnapshot>? _typedProposal;
    private Func<SessionLedgerCheckpoint,IReadOnlyList<RecoveryOwnerAnchor>>? _typedAnchors;
    private Func<TypedValidationCommitAuthorization?>? _typedValidationAuthorization;
    private Func<TypedProducerCommitAuthorization?>? _typedProducerAuthorization;
    internal sealed record TypedProducerCommitAuthorization(OperationBinding Binding, OperationObservation? Observation, bool Allowed);
    internal sealed record TypedValidationCommitAuthorization(OperationValidationAdmission Admission, long Sequence, string EvidenceSha256);
    internal const string TypedStoreSchema = "suprachat-w9-w6-typed-recovery-envelope/v3";
    private long _recoveryRevision;
    private string? _recoveryDigest;
    private SessionLedgerCheckpoint? _recoveredCheckpoint;
    private int _recoveryLedgerIssued;
    internal const string RecoveryStoreSchema = "suprachat-w9-w6-recovery-envelope/v2";

    public W9DurableSessionStore(string absolutePath) : this(absolutePath, null) { }

    // Explicit internal RDTE factory only; not an application/CLI entrypoint.
    // A host-issued path/revision/digest in the owned fixture is a binding,
    // not proof of operating-system identity or production migration authority.
    internal static W9DurableSessionStore OpenRecoveryFixture(string absolutePath,
        long expectedRevision, string expectedDigest)
    {
        if (Environment.GetEnvironmentVariable("SUPRACHAT_W9_DISPOSABLE_ONLY") != "yes")
            throw new InvalidOperationException("DISPOSABLE_RECOVERY_ONLY");
        if (!Path.IsPathFullyQualified(absolutePath) || !File.Exists(absolutePath) ||
            expectedRevision < 1 || !CanonicalDigest(expectedDigest))
            throw new ArgumentException("EXPLICIT_EXISTING_RECOVERY_BINDING_REQUIRED");
        return new W9DurableSessionStore(absolutePath, (expectedRevision,expectedDigest));
    }

    // Explicit internal disposable host only; no production migration caller.
    internal static W9DurableSessionStore OpenTypedRecoveryFixture(string absolutePath,long revision,string digest)
    {
        if (Environment.GetEnvironmentVariable("SUPRACHAT_W9_DISPOSABLE_ONLY") != "yes")
            throw new InvalidOperationException("DISPOSABLE_RECOVERY_ONLY");
        if (!Path.IsPathFullyQualified(absolutePath) || !File.Exists(absolutePath) ||
            revision < 1 || !CanonicalDigest(digest))
            throw new ArgumentException("EXPLICIT_EXISTING_RECOVERY_BINDING_REQUIRED");
        return new W9DurableSessionStore(absolutePath,(revision,digest),true);
    }
    internal static W9DurableSessionStore OpenProviderRecoveryFixture(
        string absolutePath, long revision, string digest)
    {
        if (Environment.GetEnvironmentVariable("SUPRACHAT_W9_DISPOSABLE_ONLY") != "yes")
            throw new InvalidOperationException("DISPOSABLE_RECOVERY_ONLY");
        if (!Path.IsPathFullyQualified(absolutePath) || !File.Exists(absolutePath) ||
            revision < 1 || !CanonicalDigest(digest))
            throw new ArgumentException("EXPLICIT_EXISTING_RECOVERY_BINDING_REQUIRED");
        return new W9DurableSessionStore(absolutePath, (revision, digest), provider: true);
    }

    private W9DurableSessionStore(string absolutePath, (long Revision,string Digest)? recovery,
        bool typed = false, bool provider = false)
    {
        _recoveryFixture = recovery.HasValue;
        _typedFixture = typed;
        _providerFixture = provider;
        if (!Path.IsPathFullyQualified(absolutePath) ||
            !Directory.Exists(Path.GetDirectoryName(absolutePath)))
            throw new ArgumentException("EXPLICIT_EXISTING_ABSOLUTE_STORE_DIRECTORY_REQUIRED");
        if (File.Exists(absolutePath) &&
            (File.GetAttributes(absolutePath) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("STORE_REPARSE_POINT_REFUSED");
        // Kept open throughout the host lifetime. A second W6 process must
        // fail closed rather than create a competing session authority.
        _ownerLock = new FileStream(absolutePath + ".w9owner", FileMode.OpenOrCreate,
            FileAccess.ReadWrite, FileShare.None);
        _db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = absolutePath,
            Mode = _recoveryFixture ? SqliteOpenMode.ReadWrite : SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Private,
            Pooling = false,
            DefaultTimeout = 5
        }.ToString());
        try
        {
            _db.Open();
            if (Scalar("PRAGMA journal_mode=WAL") != "wal")
                throw new InvalidDataException("STORE_WAL_REQUIRED");
            Exec("PRAGMA synchronous=FULL");
            Exec("PRAGMA foreign_keys=ON");
            if (Scalar("PRAGMA integrity_check") != "ok")
                throw new InvalidDataException("STORE_INTEGRITY_FAILED");

            if (!_recoveryFixture)
            using (var tx = _db.BeginTransaction(deferred: false))
            {
                Exec(@"CREATE TABLE IF NOT EXISTS checkpoint (
                    slot INTEGER PRIMARY KEY CHECK(slot=1),
                    schema_id TEXT NOT NULL, revision INTEGER NOT NULL,
                    sha256 TEXT NOT NULL, json TEXT NOT NULL)", tx);
                tx.Commit();
            }
            using var cmd = Command("SELECT schema_id FROM checkpoint WHERE slot=1");
            var schema = cmd.ExecuteScalar();
            if (_recoveryFixture)
            {
                if (schema is not string id ||
                    (id != RecoveryStoreSchema && !(_typedFixture && id == TypedStoreSchema) &&
                     !(_providerFixture && id == ProviderStoreSchema)))
                    throw new InvalidDataException("RECOVERY_SCHEMA_REQUIRED");
                _recoverySchema=id;
                var expected = recovery!.Value;
                _recoveredCheckpoint = ReadRecoveryCheckpoint(expected.Revision, expected.Digest);
                _recoveryRevision = expected.Revision;
                _recoveryDigest = expected.Digest;
            }
            else if (schema is not null && schema is not DBNull &&
                (string)schema != StoreSchema)
                throw new InvalidDataException("UNSUPPORTED_DURABLE_SCHEMA");

            // Only disposable public RDTE hosts may inject intentional
            // crash points, and never when a real provider is admitted.
            if (Environment.GetEnvironmentVariable("SUPRACHAT_W9_RDTE_FAULTS") == "1")
                _testFault = Environment.GetEnvironmentVariable("SUPRACHAT_W9_FAULT");
        }
        catch
        {
            _db.Dispose();
            _ownerLock.Dispose();
            throw;
        }
    }

    // A verified digest authenticates the bytes relative to the row, not their schema.
    // Refuse unknown or duplicate members before an older writer can drop them.
    private static SessionLedgerCheckpoint? DecodeCheckpoint(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<SessionLedgerCheckpoint>(json, CheckpointJsonOptions);
        }
        catch (JsonException)
        {
            throw new InvalidDataException("CHECKPOINT_JSON_INVALID");
        }
    }

    public SessionLedgerCheckpoint? Load()
    {
        if (_migrationSealed) throw new InvalidOperationException("MIGRATED_STORE_REQUIRES_NEW_HOST");
        if (_recoveryFixture) throw new InvalidOperationException("RECOVERY_FIXTURE_LEDGER_ONLY");
        using var cmd = Command(
            "SELECT schema_id, revision, sha256, json FROM checkpoint WHERE slot=1");
        using var record = cmd.ExecuteReader();
        if (!record.Read()) return null;
        if (record.GetString(0) != StoreSchema || record.GetInt64(1) < 1)
            throw new InvalidDataException("INVALID_SNAPSHOT_METADATA");
        var sha = record.GetString(2);
        var content = record.GetString(3);
        var computed = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content)));
        if (!CryptographicOperations.FixedTimeEquals(
              Encoding.ASCII.GetBytes(sha), Encoding.ASCII.GetBytes(computed)))
            throw new InvalidDataException("SNAPSHOT_DIGEST_MISMATCH");
        var parsed = DecodeCheckpoint(content);
        if (parsed is null) throw new InvalidDataException("EMPTY_LEDGER_CHECKPOINT");
        return parsed;
    }

    /// <summary>
    /// Called ONLY while SharedSessionLedger's own _gate is held. On any
    /// storage uncertainty the entire host terminates: in-memory state may
    /// have advanced but can never become visible in a subsequent read.
    /// </summary>
    public void Save(SessionLedgerCheckpoint checkpoint)
    {
        if (_migrationSealed) throw new InvalidOperationException("MIGRATED_STORE_REQUIRES_NEW_HOST");
        if (_recoveryFixture) throw new InvalidOperationException("RECOVERY_FIXTURE_LEDGER_ONLY");
        try
        {
            var content = JsonSerializer.Serialize(checkpoint);
            if (Encoding.UTF8.GetByteCount(content) > 2_000_000)
                throw new InvalidDataException("CHECKPOINT_CAPACITY_REACHED");
            var digest = Convert.ToHexString(
                SHA256.HashData(Encoding.UTF8.GetBytes(content)));
            using (var tx = _db.BeginTransaction(deferred: false))
            {
                using var put = Command(@"INSERT INTO checkpoint(slot,schema_id,revision,sha256,json)
                  VALUES(1,$schema,1,$sha,$json)
                  ON CONFLICT(slot) DO UPDATE SET
                  revision=checkpoint.revision+1, sha256=excluded.sha256,
                  json=excluded.json", tx);
                put.Parameters.AddWithValue("$schema", StoreSchema);
                put.Parameters.AddWithValue("$sha", digest);
                put.Parameters.AddWithValue("$json", content);
                if (put.ExecuteNonQuery() != 1)
                    throw new InvalidDataException("CHECKPOINT_WRITE_FAILED");
                if (_testFault == "BEFORE_COMMIT")
                    Environment.Exit(88);
                tx.Commit();
            }
            if (_testFault == "AFTER_COMMIT_BEFORE_ACK")
                Environment.Exit(89);
        }
        catch
        {
            // Never let HTTP translate failed durable admission to APPLIED or
            // continue serving reads from uncommitted advanced state.
            Environment.Exit(78);
            throw;
        }
    }

    // R71 disposable-only migration primitive: use the SAME exclusive owner
    // lock and checkpoint row, never a competing recovery database.
    // No product caller yet. Legacy host intentionally cannot open v2.
    internal void MigrateRecoveryEnvelope(long expectedRevision, string expectedDigest)
    {
        if (Environment.GetEnvironmentVariable("SUPRACHAT_W9_DISPOSABLE_ONLY") != "yes")
            throw new InvalidOperationException("DISPOSABLE_MIGRATION_ONLY");
        if (_migrationSealed) throw new InvalidOperationException("MIGRATED_STORE_REQUIRES_NEW_HOST");
        if (_recoveryFixture) throw new InvalidOperationException("RECOVERY_FIXTURE_LEDGER_ONLY");
        if (expectedRevision < 1 || expectedRevision == long.MaxValue ||
            expectedDigest is not { Length: 64 } || !expectedDigest.All(char.IsAsciiHexDigit))
            throw new ArgumentException("INVALID_MIGRATION_EXPECTATION");
        using var tx = _db.BeginTransaction(deferred: false);
        string original;
        using (var read = Command("SELECT schema_id,revision,sha256,json FROM checkpoint WHERE slot=1",tx))
        using (var row = read.ExecuteReader())
        {
            if (!row.Read() || row.GetString(0)!=StoreSchema || row.GetInt64(1)!=expectedRevision ||
                row.GetString(2)!=expectedDigest)
                throw new InvalidDataException("MIGRATION_EXPECTATION_MISMATCH");
            original = row.GetString(3);
        }
        if (Encoding.UTF8.GetByteCount(original)>2_000_000 ||
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(original)))!=expectedDigest)
            throw new InvalidDataException("MIGRATION_DIGEST_MISMATCH");
        var legacy=DecodeCheckpoint(original)
            ?? throw new InvalidDataException("MIGRATION_EMPTY_LEGACY");
        // Reuse the authoritative ledger's existing validation, including v2
        // cancellation stages. Do not reinterpret or recreate first outcomes.
        _ = new SharedSessionLedger(legacy);
        var envelope=JsonSerializer.Serialize(new {
            schema=RecoveryStoreSchema, legacy_schema=StoreSchema,
            legacy_sha256=expectedDigest, legacy_json=original,
            workspaces=Array.Empty<object>(), operations=Array.Empty<object>(),
            runtime_admitted=false
        });
        if (Encoding.UTF8.GetByteCount(envelope)>4_000_000)
            throw new InvalidDataException("MIGRATION_CAPACITY");
        var digest=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(envelope)));
        using(var put=Command(@"UPDATE checkpoint SET schema_id=$new,revision=revision+1,sha256=$sha,json=$json
            WHERE slot=1 AND schema_id=$old AND revision=$revision AND sha256=$expected",tx))
        {
            put.Parameters.AddWithValue("$new",RecoveryStoreSchema);
            put.Parameters.AddWithValue("$old",StoreSchema);
            put.Parameters.AddWithValue("$sha",digest);
            put.Parameters.AddWithValue("$json",envelope);
            put.Parameters.AddWithValue("$revision",expectedRevision);
            put.Parameters.AddWithValue("$expected",expectedDigest);
            if (put.ExecuteNonQuery()!=1) throw new InvalidDataException("MIGRATION_CAS_FAILED");
        }
        if (_testFault=="MIGRATION_BEFORE_COMMIT") Environment.Exit(88);
        // Once a commit is attempted this instance may never write v1 again.
        // On uncertainty fail-stop; never ack an ambiguous migration.
        _migrationSealed=true;
        try { tx.Commit(); }
        catch { Environment.Exit(78); throw; }
        if (_testFault=="MIGRATION_AFTER_COMMIT") Environment.Exit(89);
    }

    // Construct exactly one ledger against this already locked checkpoint.
    // No listener, provider, terminal, workspace effect or operation dispatch.
    // The current envelope only admits empty recovery arrays: typed metadata
    // and authenticated owner-epoch composition remain a separate gate.
    internal SharedSessionLedger CreateRecoveryFixtureLedger()
    {
        if (!_recoveryFixture || _typedFixture || _providerFixture || _recoveredCheckpoint is null ||
            Interlocked.Exchange(ref _recoveryLedgerIssued,1) != 0)
            throw new InvalidOperationException("RECOVERY_FIXTURE_SINGLE_LEDGER_REQUIRED");
        var checkpoint=_recoveredCheckpoint;
        _recoveredCheckpoint=null;
        return new SharedSessionLedger(checkpoint, SaveRecoveryCheckpoint);
    }

    // The caller is the disposable host, not a deserialized client. The
    // independently supplied fixture anchors are not OS authentication.
    // Propose a new snapshot only inside the existing ledger commit hook.
    internal SharedSessionLedger CreateTypedRecoveryFixtureLedger(
        Func<SessionLedgerCheckpoint,RecoveryMetadataSnapshot?,RecoveryMetadataSnapshot> proposal,
        Func<SessionLedgerCheckpoint,IReadOnlyList<RecoveryOwnerAnchor>> anchors,
        Func<TypedValidationCommitAuthorization?>? validationAuthorization = null,
        Func<TypedProducerCommitAuthorization?>? producerAuthorization = null)
    {
        ArgumentNullException.ThrowIfNull(proposal);
        ArgumentNullException.ThrowIfNull(anchors);
        if (!_typedFixture || _recoveredCheckpoint is null ||
            Interlocked.Exchange(ref _recoveryLedgerIssued,1)!=0)
            throw new InvalidOperationException("RECOVERY_FIXTURE_SINGLE_LEDGER_REQUIRED");
        var cp=_recoveredCheckpoint;
        if (_typedMetadata is not null)
            _=RecoveryMetadataBinding.ValidateAndProject(cp,_typedMetadata,anchors(cp));
        _typedProposal=proposal; _typedAnchors=anchors;
        _typedValidationAuthorization=validationAuthorization;
        _typedProducerAuthorization=producerAuthorization;
        _recoveredCheckpoint=null;
        return new SharedSessionLedger(cp,SaveRecoveryCheckpoint);
    }

    // Read-only fixture projection, no effect authority. Only call before
    // issuing the ledger, or in the same single-threaded disposable host.
    internal RecoveryMetadataSnapshot? ReadTypedFixtureSnapshot() =>
        !_typedFixture ? throw new InvalidOperationException("TYPED_FIXTURE_REQUIRED") :
        _typedMetadata is null ? null : JsonSerializer.Deserialize<RecoveryMetadataSnapshot>(JsonSerializer.Serialize(_typedMetadata));

    // A disposable host may seed bindings only when promoting an existing v2 fixture.
    // Once persisted, bindings are immutable and always recovered from the same row.
    internal SharedSessionLedger CreateProviderRecoveryFixtureLedger(
        IReadOnlyList<ProviderCheckpointBinding>? initialBindings = null)
    {
        if (!_providerFixture || _recoveredCheckpoint is not { } checkpoint || _recoveryLedgerIssued != 0)
            throw new InvalidOperationException("RECOVERY_FIXTURE_SINGLE_LEDGER_REQUIRED");
        if (_providerBindings is not null && initialBindings is not null)
            throw new InvalidOperationException("PROVIDER_BINDINGS_ALREADY_PERSISTED");

        var bindings = _providerBindings ?? ValidateProviderBindings(checkpoint, initialBindings);
        if (Interlocked.Exchange(ref _recoveryLedgerIssued, 1) != 0)
            throw new InvalidOperationException("RECOVERY_FIXTURE_SINGLE_LEDGER_REQUIRED");
        _providerBindings = bindings;
        _recoveredCheckpoint = null;
        return new SharedSessionLedger(checkpoint, SaveRecoveryCheckpoint);
    }

    internal ProviderCheckpointBinding[] ReadProviderFixtureBindings() =>
        !_providerFixture || _recoverySchema != ProviderStoreSchema || _providerBindings is null
            ? throw new InvalidOperationException("PERSISTED_PROVIDER_BINDINGS_REQUIRED")
            : (ProviderCheckpointBinding[])_providerBindings.Clone();

    private static ProviderCheckpointBinding[] ValidateProviderBindings(
        SessionLedgerCheckpoint checkpoint, IReadOnlyList<ProviderCheckpointBinding>? bindings)
    {
        if (bindings is null || bindings.Count == 0 || bindings.Count > SharedSessionLedger.MaxSessions)
            throw new InvalidDataException("PROVIDER_BINDINGS_INVALID");

        static bool OpaqueAlias(string? alias) =>
            alias is { Length: > 0 and <= 64 } &&
            alias.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-' or '_');

        var sessions = checkpoint.Sessions.ToDictionary(s => s.Id, StringComparer.Ordinal);
        var boundSessions = new HashSet<string>(StringComparer.Ordinal);
        var profileOwners = new Dictionary<string, (string Provider, string Account)>(StringComparer.Ordinal);
        var frozen = bindings.ToArray();
        foreach (var binding in frozen)
        {
            if (binding is null || string.IsNullOrEmpty(binding.SessionId) ||
                !sessions.TryGetValue(binding.SessionId, out var session) || session.ConversationUrl is not null ||
                !boundSessions.Add(binding.SessionId) || binding.ProviderId is not ("chatgpt" or "gemini") ||
                !OpaqueAlias(binding.AccountRef) || !OpaqueAlias(binding.WebProfileRef))
                throw new InvalidDataException("PROVIDER_BINDINGS_INVALID");

            var owner = (binding.ProviderId, binding.AccountRef);
            if (profileOwners.TryGetValue(binding.WebProfileRef, out var existing) && existing != owner)
                throw new InvalidDataException("PROVIDER_PROFILE_AUTHORITY_CONFLICT");
            profileOwners[binding.WebProfileRef] = owner;
        }
        return frozen;
    }

    private SessionLedgerCheckpoint ReadRecoveryCheckpoint(long expectedRevision,string expectedDigest)
    {
        string content;
        using (var command=Command("SELECT schema_id,revision,sha256,json FROM checkpoint WHERE slot=1"))
        using (var row=command.ExecuteReader())
        {
            if (!row.Read() || row.GetString(0)!=_recoverySchema ||
                row.GetInt64(1)!=expectedRevision || row.GetString(2)!=expectedDigest)
                throw new InvalidDataException("RECOVERY_BINDING_MISMATCH");
            content=row.GetString(3);
        }
        if (Encoding.UTF8.GetByteCount(content)>4_000_000 || Hash(content)!=expectedDigest)
            throw new InvalidDataException("RECOVERY_OUTER_DIGEST_MISMATCH");
        using var doc=JsonDocument.Parse(content,new JsonDocumentOptions{MaxDepth=32});
        var obj=doc.RootElement;
        var fields=new HashSet<string>(StringComparer.Ordinal) {
            "schema","legacy_schema","legacy_sha256","legacy_json","runtime_admitted"};
        if (_recoverySchema==TypedStoreSchema) fields.Add("metadata");
        else if (_recoverySchema == ProviderStoreSchema) fields.Add("provider_bindings");
        else { fields.Add("workspaces"); fields.Add("operations"); }
        if (obj.ValueKind!=JsonValueKind.Object || obj.EnumerateObject().Any(p=>!fields.Remove(p.Name)) ||
            fields.Count!=0 || obj.GetProperty("schema").GetString()!=_recoverySchema ||
            obj.GetProperty("legacy_schema").GetString()!=StoreSchema)
            throw new InvalidDataException("RECOVERY_ENVELOPE_INVALID");
        if (_recoverySchema==TypedStoreSchema)
        {
            if (!_typedFixture || obj.GetProperty("runtime_admitted").ValueKind!=JsonValueKind.False)
                throw new InvalidDataException("RECOVERY_METADATA_NOT_ADMITTED");
            _typedMetadata=obj.GetProperty("metadata").Deserialize<RecoveryMetadataSnapshot>(
                new JsonSerializerOptions {UnmappedMemberHandling=System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow})
                ?? throw new InvalidDataException("RECOVERY_EMPTY_TYPED_METADATA");
        }
        else if (_recoverySchema == ProviderStoreSchema)
        {
            if (!_providerFixture || obj.GetProperty("runtime_admitted").ValueKind != JsonValueKind.False)
                throw new InvalidDataException("RECOVERY_METADATA_NOT_ADMITTED");
        }
        else if (obj.GetProperty("workspaces").ValueKind!=JsonValueKind.Array ||
            obj.GetProperty("operations").ValueKind!=JsonValueKind.Array ||
            obj.GetProperty("workspaces").GetArrayLength()!=0 ||
            obj.GetProperty("operations").GetArrayLength()!=0 ||
            obj.GetProperty("runtime_admitted").ValueKind!=JsonValueKind.False)
            throw new InvalidDataException("RECOVERY_METADATA_NOT_ADMITTED");
        var legacy=obj.GetProperty("legacy_json").GetString();
        var digest=obj.GetProperty("legacy_sha256").GetString();
        if (legacy is null || Encoding.UTF8.GetByteCount(legacy)>2_000_000 ||
            !CanonicalDigest(digest) || Hash(legacy)!=digest)
            throw new InvalidDataException("RECOVERY_INNER_DIGEST_MISMATCH");
        var checkpoint=DecodeCheckpoint(legacy)
            ?? throw new InvalidDataException("RECOVERY_EMPTY_CHECKPOINT");
        _ = new SharedSessionLedger(checkpoint);
        if (_recoverySchema == ProviderStoreSchema)
        {
            var bindings = obj.GetProperty("provider_bindings").Deserialize<ProviderCheckpointBinding[]>(
                new JsonSerializerOptions
                {
                    UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow,
                    AllowDuplicateProperties = false
                });
            _providerBindings = ValidateProviderBindings(checkpoint, bindings);
        }
        return checkpoint;
    }

    // Called only through the single ledger's synchronous persistence hook.
    // CAS the same slot and expected revision/digest. Fail-stop on any error:
    // the in-memory mutation has already advanced and must never be exposed.
    private void SaveRecoveryCheckpoint(SessionLedgerCheckpoint checkpoint)
    {
        try
        {
            if (!_recoveryFixture || _recoveryLedgerIssued!=1 || _recoveryDigest is null ||
                _recoveryRevision<1 || _recoveryRevision==long.MaxValue)
                throw new InvalidOperationException("RECOVERY_WRITE_NOT_ADMITTED");
            _ = new SharedSessionLedger(checkpoint);
            var legacy=JsonSerializer.Serialize(checkpoint);
            if (Encoding.UTF8.GetByteCount(legacy)>2_000_000)
                throw new InvalidDataException("RECOVERY_CHECKPOINT_CAPACITY");
            RecoveryMetadataSnapshot? next=null;
            var nextSchema = _providerFixture ? ProviderStoreSchema :
                _typedFixture ? TypedStoreSchema : RecoveryStoreSchema;
            string envelope;
            if (_typedFixture)
            {
                next=_typedProposal!(checkpoint,ReadTypedFixtureSnapshot());
                _=RecoveryMetadataBinding.ValidateAndProject(checkpoint,next,_typedAnchors!(checkpoint));
                ValidateTypedFixtureTransition(_typedMetadata,next,_typedValidationAuthorization,_typedProducerAuthorization);
                // Freeze arrays before retaining the checkpoint in this host.
                next=JsonSerializer.Deserialize<RecoveryMetadataSnapshot>(JsonSerializer.Serialize(next))!;
                envelope=JsonSerializer.Serialize(new {schema=nextSchema,legacy_schema=StoreSchema,
                    legacy_sha256=Hash(legacy),legacy_json=legacy,metadata=next,runtime_admitted=false});
            }
            else if (_providerFixture)
            {
                var bindings = ValidateProviderBindings(checkpoint, _providerBindings);
                envelope = JsonSerializer.Serialize(new
                {
                    schema = nextSchema, legacy_schema = StoreSchema,
                    legacy_sha256 = Hash(legacy), legacy_json = legacy,
                    provider_bindings = bindings, runtime_admitted = false
                });
            }
            else envelope=JsonSerializer.Serialize(new {
                schema=nextSchema,legacy_schema=StoreSchema,
                legacy_sha256=Hash(legacy),legacy_json=legacy,
                workspaces=Array.Empty<object>(),operations=Array.Empty<object>(),runtime_admitted=false
            });
            if (Encoding.UTF8.GetByteCount(envelope)>4_000_000)
                throw new InvalidDataException("RECOVERY_ENVELOPE_CAPACITY");
            var digest=Hash(envelope);
            using var tx=_db.BeginTransaction(deferred:false);
            using (var put=Command(@"UPDATE checkpoint SET schema_id=$nextSchema,revision=revision+1,sha256=$new,json=$json
                WHERE slot=1 AND schema_id=$schema AND revision=$revision AND sha256=$old",tx))
            {
                put.Parameters.AddWithValue("$schema",_recoverySchema);
                put.Parameters.AddWithValue("$nextSchema",nextSchema);
                put.Parameters.AddWithValue("$revision",_recoveryRevision);
                put.Parameters.AddWithValue("$old",_recoveryDigest);
                put.Parameters.AddWithValue("$new",digest);
                put.Parameters.AddWithValue("$json",envelope);
                if(put.ExecuteNonQuery()!=1) throw new InvalidDataException("RECOVERY_CAS_FAILED");
            }
            if(_testFault=="RECOVERY_BEFORE_COMMIT") Environment.Exit(88);
            tx.Commit();
            _recoveryRevision++;
            _recoveryDigest=digest;
            _recoverySchema=nextSchema;
            _typedMetadata=next;
            if(_testFault=="RECOVERY_AFTER_COMMIT") Environment.Exit(89);
        }
        catch { Environment.Exit(78); throw; }
    }

    // Conservative first disposable tranche: no removal, ownership/epoch
    // reassignment, or history rewrite. One reducer transition per attempt
    // per durable commit. No new attempt may be introduced as already run.
    private static void ValidateTypedFixtureTransition(RecoveryMetadataSnapshot? prior,RecoveryMetadataSnapshot next,
        Func<TypedValidationCommitAuthorization?>? validationAuthorization,
        Func<TypedProducerCommitAuthorization?>? producerAuthorization)
    {
        var old=prior?.Attempts.ToDictionary(x=>x.Operation.Binding.AttemptId) ?? new();
        var fresh=next.Attempts.ToDictionary(x=>x.Operation.Binding.AttemptId);
        foreach(var p in old.Values)
        {
            if (!fresh.TryGetValue(p.Operation.Binding.AttemptId,out var n) ||
                p.WorkspaceId!=n.WorkspaceId || p.RuntimeBindingId!=n.RuntimeBindingId ||
                p.Operation.Binding!=n.Operation.Binding)
                throw new InvalidDataException("TYPED_ATTEMPT_HISTORY_REWRITE");
            if (p.Operation==n.Operation) continue;
            OperationTransition result;
            if (n.Operation.LastValidation is { } validation)
            {
                // Restored/proposed evidence is not an authorization source.
                // Ask the owning host inside the persistence gate for its
                // separately issued, current decision. No implicit grant.
                var authorization=validationAuthorization?.Invoke();
                if (authorization is null || authorization.Sequence!=validation.Sequence ||
                    authorization.EvidenceSha256!=validation.EvidenceSha256)
                    throw new InvalidDataException("TYPED_VALIDATION_COMMIT_AUTHORIZATION_REQUIRED");
                result=OperationLifecycle.ValidateResult(p.Operation,validation,authorization.Admission);
            }
            else if (n.Operation.LastObservation is { } observation)
            {
                var authorization=producerAuthorization?.Invoke();
                if (authorization is null || !authorization.Allowed ||
                    authorization.Binding!=p.Operation.Binding || authorization.Observation!=observation)
                    throw new InvalidDataException("TYPED_PRODUCER_COMMIT_AUTHORIZATION_REQUIRED");
                result=OperationLifecycle.Apply(p.Operation,observation,authorization.Binding);
            }
            else throw new InvalidDataException("TYPED_ATTEMPT_TRANSITION_REFUSED");
            if(!result.Applied || result.State!=n.Operation)
                throw new InvalidDataException("TYPED_ATTEMPT_TRANSITION_REFUSED");
        }
        foreach(var n in fresh.Values)
        {
            if(old.ContainsKey(n.Operation.Binding.AttemptId)) continue;
            var authorization=producerAuthorization?.Invoke();
            if(n.Operation!=OperationLifecycle.Initial(n.Operation.Binding) ||
                authorization is null || !authorization.Allowed ||
                authorization.Binding!=n.Operation.Binding || authorization.Observation is not null)
                throw new InvalidDataException("TYPED_NEW_ATTEMPT_MUST_BE_EXPLICITLY_ADMITTED");
        }
        foreach(var w in prior?.Workspaces??Array.Empty<RecoveryWorkspaceBinding>())
        {
            var n=next.Workspaces.SingleOrDefault(x=>x.Workspace.WorkspaceId==w.Workspace.WorkspaceId);
            if(n is null || n.SessionId!=w.SessionId || n.OwnerActorId!=w.OwnerActorId || n.OwnerEpoch!=w.OwnerEpoch ||
                n.Workspace.SessionRevision<w.Workspace.SessionRevision)
                throw new InvalidDataException("TYPED_WORKSPACE_HISTORY_REWRITE");
        }
    }

    private static string Hash(string s)=>Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s)));
    private static bool CanonicalDigest(string? s)=>s is {Length:64} &&
        s.All(c=>c is >= '0' and <= '9' or >= 'A' and <= 'F');

    private string Scalar(string sql) =>
        Convert.ToString(Command(sql).ExecuteScalar()) ?? "";
    private void Exec(string sql, SqliteTransaction? tx=null)
    {
        using var command = Command(sql,tx);
        command.ExecuteNonQuery();
    }
    private SqliteCommand Command(string sql, SqliteTransaction? tx=null)
    {
        var cmd = _db.CreateCommand();
        cmd.CommandText = sql;
        cmd.Transaction = tx;
        return cmd;
    }
    public void Dispose()
    {
        _db.Dispose();
        _ownerLock.Dispose();
    }
}
