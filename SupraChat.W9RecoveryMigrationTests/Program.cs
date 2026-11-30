using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using SupraChat.Automation;
using SupraChat.Core;

static void Require(bool value,string label)
{
    if(!value) throw new Exception(label);
}
static void Refuse(Action action,string reason)
{
    try { action(); }
    catch(Exception ex) when (ex.Message==reason) { return; }
    throw new Exception("EXPECTED_REFUSAL_"+reason);
}
static (string Schema,long Revision,string Digest,string Json) ReadRow(string path)
{
    using var db=new SqliteConnection(new SqliteConnectionStringBuilder {DataSource=path,Pooling=false,Mode=SqliteOpenMode.ReadOnly}.ToString());
    db.Open();
    using var cmd=db.CreateCommand();
    cmd.CommandText="SELECT schema_id,revision,sha256,json FROM checkpoint WHERE slot=1";
    using var row=cmd.ExecuteReader();
    Require(row.Read(),"row");
    return(row.GetString(0),row.GetInt64(1),row.GetString(2),row.GetString(3));
}
static void VerifyMigrated(string path,(string Schema,long Revision,string Digest,string Json) prior)
{
    var row=ReadRow(path);
    Require(row.Schema==W9DurableSessionStore.RecoveryStoreSchema && row.Revision==prior.Revision+1,"new schema/revision");
    Require(row.Digest==Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(row.Json))),"new digest");
    using var json=JsonDocument.Parse(row.Json);
    var obj=json.RootElement;
    Require(obj.GetProperty("legacy_json").GetString()==prior.Json && obj.GetProperty("legacy_sha256").GetString()==prior.Digest,"exact legacy bytes");
    Require(obj.GetProperty("workspaces").GetArrayLength()==0 && obj.GetProperty("operations").GetArrayLength()==0 && !obj.GetProperty("runtime_admitted").GetBoolean(),"no replay");
    Refuse(()=>{using var ignored=new W9DurableSessionStore(path);},"UNSUPPORTED_DURABLE_SCHEMA");
    var cp=JsonSerializer.Deserialize<SessionLedgerCheckpoint>(obj.GetProperty("legacy_json").GetString()!)!;
    var ledger=new SharedSessionLedger(cp);
    Require(ledger.Open("synthetic-migration-open","automation","fixture").IsReplay,"first outcome");
    Require(cp.RevokedGrantIds!.Length==1,"revocation retained");
    if (cp.Schema==SharedSessionLedger.ControlCheckpointSchema)
        Require(cp.CancellationJournal!.Length==1,"cancellation retained");
}
Environment.SetEnvironmentVariable("SUPRACHAT_W9_DISPOSABLE_ONLY","yes");
if(args is ["child",var childPath,var childFault,var childRevision,var childDigest])
{
    Environment.SetEnvironmentVariable("SUPRACHAT_W9_RDTE_FAULTS","1");
    Environment.SetEnvironmentVariable("SUPRACHAT_W9_FAULT",childFault);
    using var store=new W9DurableSessionStore(childPath);
    store.MigrateRecoveryEnvelope(long.Parse(childRevision),childDigest);
    return 0;
}
Environment.SetEnvironmentVariable("SUPRACHAT_W9_RDTE_FAULTS",null);
var root=Path.Combine(Path.GetTempPath(),"suprachat-r71-w9-"+Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
try
{
    foreach(var control in new[]{false,true})
    foreach(var fault in new[]{"NORMAL","MIGRATION_BEFORE_COMMIT","MIGRATION_AFTER_COMMIT"})
    {
        var path=Path.Combine(root,$"{control}-{fault}.sqlite");
        using(var store=new W9DurableSessionStore(path))
        {
            var ledger=new SharedSessionLedger(store.Load(),store.Save);
            var id=ledger.Open("synthetic-migration-open","automation","fixture").Session!.Id;
            ledger.RevokeOwnGrant(Guid.NewGuid().ToString("N"),id,"automation");
            if(control)
            {
                using var owner=new LocalOwnedStreamControls(Guid.ParseExact(id,"N"));
                var stream=owner.Register(TraceSurface.Synthetic);
                var target=ledger.RegisterCancellationTarget(id,owner,stream);
                var grant=Guid.NewGuid().ToString("N");
                CancellationAdmission Admit()=>new(new(true,"synthetic-migration","automation",id,grant),true);
                var plan=ledger.PreviewCancellation(id,target,0,0,"synthetic-migration-cancel",Admit);
                Require(plan.Entry is not null,"preview cancellation");
                stream.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
            var cp=store.Load()!;
            Require(cp.Schema==(control?SharedSessionLedger.ControlCheckpointSchema:SharedSessionLedger.Schema),"legacy variant");
        }
        var prior=ReadRow(path);
        using(var store=new W9DurableSessionStore(path))
        {
            Refuse(()=>store.MigrateRecoveryEnvelope(prior.Revision+1,prior.Digest),"MIGRATION_EXPECTATION_MISMATCH");
            Refuse(()=>store.MigrateRecoveryEnvelope(prior.Revision,new string('A',64)),"MIGRATION_EXPECTATION_MISMATCH");
            Require(ReadRow(path)==prior,"refusal unchanged");
            if(fault=="NORMAL")
            {
                var checkpoint=store.Load()!;
                store.MigrateRecoveryEnvelope(prior.Revision,prior.Digest);
                Refuse(()=>store.Save(checkpoint),"MIGRATED_STORE_REQUIRES_NEW_HOST");
                Refuse(()=>store.Load(),"MIGRATED_STORE_REQUIRES_NEW_HOST");
            }
        }
        if(fault!="NORMAL")
        {
            var psi=new ProcessStartInfo(Environment.ProcessPath!){UseShellExecute=false};
            if(Path.GetFileNameWithoutExtension(Environment.ProcessPath!)=="dotnet")
                psi.ArgumentList.Add(typeof(Program).Assembly.Location);
            foreach(var arg in new[]{"child",path,fault,prior.Revision.ToString(),prior.Digest}) psi.ArgumentList.Add(arg);
            using var child=Process.Start(psi)!;
            if(!child.WaitForExit(30000)){child.Kill(true);child.WaitForExit();throw new Exception("CHILD_TIMEOUT");}
            Require(child.ExitCode==(fault=="MIGRATION_BEFORE_COMMIT"?88:89),"crash exit");
        }
        if(fault=="MIGRATION_BEFORE_COMMIT")
        {
            Require(ReadRow(path)==prior,"atomic rollback");
            using(var retry=new W9DurableSessionStore(path)) retry.MigrateRecoveryEnvelope(prior.Revision,prior.Digest);
        }
        VerifyMigrated(path,prior);
        Console.WriteLine($"R71_W9_MIGRATION_CASE_PASS control={control} fault={fault}");
    }
    Console.WriteLine("R71_W9_MIGRATION_PASS");
    return 0;
}
finally { Directory.Delete(root,true); }
