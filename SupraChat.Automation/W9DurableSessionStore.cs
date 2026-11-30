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
    private readonly FileStream _ownerLock;
    private readonly SqliteConnection _db;
    private readonly string? _testFault;
    private bool _migrationSealed;
    private readonly bool _recoveryFixture;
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

    private W9DurableSessionStore(string absolutePath, (long Revision,string Digest)? recovery)
    {
        _recoveryFixture = recovery.HasValue;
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
                if (schema is not string id || id != RecoveryStoreSchema)
                    throw new InvalidDataException("RECOVERY_SCHEMA_REQUIRED");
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
        var parsed = JsonSerializer.Deserialize<SessionLedgerCheckpoint>(content);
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
        var legacy=JsonSerializer.Deserialize<SessionLedgerCheckpoint>(original)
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
        if (!_recoveryFixture || _recoveredCheckpoint is null ||
            Interlocked.Exchange(ref _recoveryLedgerIssued,1) != 0)
            throw new InvalidOperationException("RECOVERY_FIXTURE_SINGLE_LEDGER_REQUIRED");
        var checkpoint=_recoveredCheckpoint;
        _recoveredCheckpoint=null;
        return new SharedSessionLedger(checkpoint, SaveRecoveryCheckpoint);
    }

    private SessionLedgerCheckpoint ReadRecoveryCheckpoint(long expectedRevision,string expectedDigest)
    {
        string content;
        using (var command=Command("SELECT schema_id,revision,sha256,json FROM checkpoint WHERE slot=1"))
        using (var row=command.ExecuteReader())
        {
            if (!row.Read() || row.GetString(0)!=RecoveryStoreSchema ||
                row.GetInt64(1)!=expectedRevision || row.GetString(2)!=expectedDigest)
                throw new InvalidDataException("RECOVERY_BINDING_MISMATCH");
            content=row.GetString(3);
        }
        if (Encoding.UTF8.GetByteCount(content)>4_000_000 || Hash(content)!=expectedDigest)
            throw new InvalidDataException("RECOVERY_OUTER_DIGEST_MISMATCH");
        using var doc=JsonDocument.Parse(content,new JsonDocumentOptions{MaxDepth=32});
        var obj=doc.RootElement;
        var fields=new HashSet<string>(StringComparer.Ordinal) {
            "schema","legacy_schema","legacy_sha256","legacy_json","workspaces","operations","runtime_admitted"};
        if (obj.ValueKind!=JsonValueKind.Object || obj.EnumerateObject().Any(p=>!fields.Remove(p.Name)) ||
            fields.Count!=0 || obj.GetProperty("schema").GetString()!=RecoveryStoreSchema ||
            obj.GetProperty("legacy_schema").GetString()!=StoreSchema)
            throw new InvalidDataException("RECOVERY_ENVELOPE_INVALID");
        if (obj.GetProperty("workspaces").ValueKind!=JsonValueKind.Array ||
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
        var checkpoint=JsonSerializer.Deserialize<SessionLedgerCheckpoint>(legacy)
            ?? throw new InvalidDataException("RECOVERY_EMPTY_CHECKPOINT");
        _ = new SharedSessionLedger(checkpoint);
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
            var envelope=JsonSerializer.Serialize(new {
                schema=RecoveryStoreSchema,legacy_schema=StoreSchema,
                legacy_sha256=Hash(legacy),legacy_json=legacy,
                workspaces=Array.Empty<object>(),operations=Array.Empty<object>(),runtime_admitted=false
            });
            if (Encoding.UTF8.GetByteCount(envelope)>4_000_000)
                throw new InvalidDataException("RECOVERY_ENVELOPE_CAPACITY");
            var digest=Hash(envelope);
            using var tx=_db.BeginTransaction(deferred:false);
            using (var put=Command(@"UPDATE checkpoint SET revision=revision+1,sha256=$new,json=$json
                WHERE slot=1 AND schema_id=$schema AND revision=$revision AND sha256=$old",tx))
            {
                put.Parameters.AddWithValue("$schema",RecoveryStoreSchema);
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
            if(_testFault=="RECOVERY_AFTER_COMMIT") Environment.Exit(89);
        }
        catch { Environment.Exit(78); throw; }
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
