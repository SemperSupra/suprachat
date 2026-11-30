using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using SupraChat.Automation;
using SupraChat.Core;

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
static (long Revision,string Digest,string Json) MakeMigrated(string path)
{
    using(var legacy=new W9DurableSessionStore(path))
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
        var original=Read(path);
        legacy.MigrateRecoveryEnvelope(original.Revision,original.Digest);
    }
    return Read(path);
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
Environment.SetEnvironmentVariable("SUPRACHAT_W9_DISPOSABLE_ONLY","yes");
if(args is [var mode,var childPath,var childFault,var childRevision,var childDigest])
{
    Environment.SetEnvironmentVariable("SUPRACHAT_W9_RDTE_FAULTS","1");
    Environment.SetEnvironmentVariable("SUPRACHAT_W9_FAULT",childFault);
    if(mode=="lock")
    {
        try { using var blocked=W9DurableSessionStore.OpenRecoveryFixture(childPath,long.Parse(childRevision),childDigest); return 2; }
        catch(IOException) { return 77; }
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
    Console.WriteLine("R72_W9_RECOVERY_ROUNDTRIP_PASS");
    return 0;
}
finally { Directory.Delete(root,true); }
