using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using SupraChat.Automation;
using SupraChat.Core;

// Real disposable multi-process task. No network/account/real user data.
// The runner supplies fixed synthetic identities, never production grants.
static void Require(bool v,string label){if(!v)throw new InvalidOperationException(label);}
static string Hash(byte[] b)=>Convert.ToHexString(SHA256.HashData(b)).ToLowerInvariant();
static string Digest(string p)=>Hash(File.ReadAllBytes(p));
static (long Revision,string Digest) Row(string p)
{
    using var db=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=p,Mode=SqliteOpenMode.ReadOnly,Pooling=false}.ToString());
    db.Open();using var cmd=db.CreateCommand();cmd.CommandText="SELECT revision,sha256 FROM checkpoint WHERE slot=1";
    using var row=cmd.ExecuteReader();Require(row.Read(),"row");return(row.GetInt64(0),row.GetString(1));
}
static int Spawn(params string[] args)
{
    var psi=new ProcessStartInfo(Environment.ProcessPath!){UseShellExecute=false};
    if(Path.GetFileNameWithoutExtension(Environment.ProcessPath!)=="dotnet")psi.ArgumentList.Add(typeof(Program).Assembly.Location);
    foreach(var a in args)psi.ArgumentList.Add(a);
    using var child=Process.Start(psi)!;
    if(!child.WaitForExit(30000)){child.Kill(true);child.WaitForExit();throw new Exception("OWNED_CHILD_TIMEOUT");}
    return child.ExitCode;
}
static void Change(SharedSessionLedger ledger,string session,string key,string title)
{
    var current=ledger.Inspect(session)!;
    Require(ledger.Change(key,"automation",session,current.Version,"set-title",title).Applied,"metadata commit");
}
static OperationLifecycleState Advance(OperationLifecycleState state,OperationEventKind kind,string? evidence=null)
{
    var result=OperationLifecycle.Apply(state,new(state.Binding,state.Sequence+1,kind,DateTimeOffset.UtcNow,evidence),state.Binding);
    Require(result.Applied,result.Status);return result.State;
}
static string Session(SharedSessionLedger ledger)=>ledger.InspectAll().Sessions.Single().Id;
static IReadOnlyList<RecoveryOwnerAnchor> Anchors(SessionLedgerCheckpoint cp)=>
    cp.Sessions.Select(s=>new RecoveryOwnerAnchor(Guid.ParseExact(s.Id,"N"),s.Version,"fixture-owner",0)).ToArray();
static RecoveryMetadataSnapshot Snapshot(SessionLedgerCheckpoint cp,RecoveryMetadataSnapshot? prior,OperationLifecycleState op,Guid workspace,Guid runtime)
{
    var anchor=Anchors(cp).Single();
    return new(RecoveryMetadataBinding.Schema,cp.Sequence,
        new[]{new RecoveryWorkspaceBinding(anchor.SessionId,anchor.OwnerActorId,anchor.OwnerEpoch,
            new(workspace,anchor.SessionRevision,0,WorkspaceRetention.Recoverable,WorkspaceExecutionLifetime.Detached,
                runtime,op.Binding.AttemptId))},
        new[]{new RecoveryAttemptBinding(workspace,runtime,op)});
}

Environment.SetEnvironmentVariable("SUPRACHAT_W9_DISPOSABLE_ONLY","yes");
Environment.SetEnvironmentVariable("SUPRACHAT_W9_RDTE_FAULTS",null);
if(args is ["worker",var workerOutput])
{
    // Actual deterministic task: generate a tabulated sequence, independent
    // validator later recomputes it without trusting the producer.
    using var f=new StreamWriter(new FileStream(workerOutput,FileMode.CreateNew),new UTF8Encoding(false));
    f.NewLine="\n";f.WriteLine("n,cube");
    for(int n=1;n<=128;n++)f.WriteLine($"{n},{n*n*n}");
    return 0;
}
if(args is ["validator",var input,var receipt])
{
    var lines=File.ReadAllLines(input);
    Require(lines.Length==129 && lines[0]=="n,cube","result shape");
    for(int i=1;i<=128;i++)
    {
        var cols=lines[i].Split(',');
        Require(cols.Length==2 && int.Parse(cols[0])==i && int.Parse(cols[1])==checked(i*i*i),"independent oracle");
    }
    File.WriteAllText(receipt,JsonSerializer.Serialize(new{schema="suprachat-r75-task-validator/v1",result_sha256=Digest(input),rows=128,accepted=true}));
    return 0;
}
if(args is ["produce",var dir])
{
    var db=Path.Combine(dir,"work.sqlite");
    var output=Path.Combine(dir,"result.csv");
    Require(!File.Exists(db)&&!File.Exists(output),"REFUSE_REPLAY_EXISTING_TASK");
    using(var legacy=new W9DurableSessionStore(db))
    {
        var initial=new SharedSessionLedger(legacy.Load(),legacy.Save);
        Require(initial.Open("r75-real-task-open","automation","task").Applied,"open");
        var row=Row(db);legacy.MigrateRecoveryEnvelope(row.Revision,row.Digest);
    }
    var bind=Row(db);
    using var store=W9DurableSessionStore.OpenTypedRecoveryFixture(db,bind.Revision,bind.Digest);
    OperationLifecycleState? op=null;var workspace=Guid.NewGuid();var runtime=Guid.NewGuid();
    var ledger=store.CreateTypedRecoveryFixtureLedger((cp,prior)=>Snapshot(cp,prior,op!,workspace,runtime),Anchors);
    var session=Session(ledger);
    op=OperationLifecycle.Initial(new(Guid.ParseExact(session,"N"),Guid.NewGuid(),Guid.NewGuid(),Guid.NewGuid(),Guid.NewGuid(),0,Guid.NewGuid()));
    Change(ledger,session,"r75-task-admitted","admitted");
    op=Advance(op,OperationEventKind.Started);Change(ledger,session,"r75-task-started","running");
    Require(Spawn("worker",output)==0,"worker exit");
    op=Advance(op,OperationEventKind.Completed,Digest(output));Change(ledger,session,"r75-task-completed","completed");
    Require(store.ReadTypedFixtureSnapshot()!.Attempts.Single().Operation.Acceptance==OperationAcceptance.NotEvaluated,"completion not acceptance");
    return 0;
}
if(args is ["accept",var folder])
{
    var db=Path.Combine(folder,"work.sqlite");var output=Path.Combine(folder,"result.csv");var proof=Path.Combine(folder,"validation.json");
    var binding=Row(db);
    using var store=W9DurableSessionStore.OpenTypedRecoveryFixture(db,binding.Revision,binding.Digest);
    var snap=store.ReadTypedFixtureSnapshot()!;
    var workspace=snap.Workspaces.Single().Workspace.WorkspaceId;
    var entry=snap.Attempts.Single();var runtime=entry.RuntimeBindingId!.Value;var op=entry.Operation;
    var ledger=store.CreateTypedRecoveryFixtureLedger((cp,prior)=>Snapshot(cp,prior,op,workspace,runtime),Anchors);
    Require(op.Phase==OperationPhase.Completed && op.Acceptance==OperationAcceptance.NotEvaluated && op.ResultSha256==Digest(output),"exact recovered result");
    Require(Spawn("validator",output,proof)==0,"validator exit");
    var validator=Guid.NewGuid();
    var v=OperationLifecycle.ValidateResult(op,new(op.Binding,op.Sequence+1,DateTimeOffset.UtcNow,validator,op.ResultSha256!,Digest(proof),true),
        new(op.Binding,op.Binding.ExecutorActorId,validator,op.ResultSha256!,true));
    Require(v.Applied,"validator admission");op=v.State;
    Change(ledger,Session(ledger),"r75-task-accepted","accepted");
    return 0;
}
if(args is ["inspect",var root])
{
    var db=Path.Combine(root,"work.sqlite");var row=Row(db);
    using var store=W9DurableSessionStore.OpenTypedRecoveryFixture(db,row.Revision,row.Digest);
    var snap=store.ReadTypedFixtureSnapshot()!;
    var ledger=store.CreateTypedRecoveryFixtureLedger((cp,prior)=>throw new Exception("UNEXPECTED_WRITE"),Anchors);
    var op=snap.Attempts.Single().Operation;
    Require(op.Acceptance==OperationAcceptance.Accepted && op.ResultSha256==Digest(Path.Combine(root,"result.csv")) &&
        op.ValidationSha256==Digest(Path.Combine(root,"validation.json")),"durable accepted result");
    Require(!ledger.InspectAll().TerminalExecutionAllowed&&!ledger.InspectAll().ChatSubmissionAllowed,"no production effect");
    File.WriteAllText(Path.Combine(root,"receipt.json"),JsonSerializer.Serialize(new {schema="suprachat-r75-actual-task/v1",
        outcome="ACCEPTED",rows=128,store_revision=row.Revision,task_id=op.Binding.TaskId,operation_id=op.Binding.OperationId,
        attempt_id=op.Binding.AttemptId,result_sha256=op.ResultSha256,validator_sha256=op.ValidationSha256,
        host_restarted=true,production_authority=false,automatic_replay=false},new JsonSerializerOptions{WriteIndented=true}));
    Console.WriteLine("R75_TYPED_W9_ACTUAL_TASK_PASS");
    return 0;
}
if(args is ["run",var target])
{
    var dest=Path.GetFullPath(target);
    Require(!Directory.Exists(dest),"OWNED_OUTPUT_MUST_BE_NEW");Directory.CreateDirectory(dest);
    Require(Spawn("produce",dest)==0,"producer host exit");
    var db=Path.Combine(dest,"work.sqlite");var before=Row(db);
    // Prior v2 reader must not accept the typed checkpoint.
    try { using var old=W9DurableSessionStore.OpenRecoveryFixture(db,before.Revision,before.Digest);throw new Exception("OLD_READER_ACCEPTED"); }
    catch(InvalidDataException e) when(e.Message=="RECOVERY_SCHEMA_REQUIRED"){}
    Require(Spawn("accept",dest)==0,"new validator host exit");
    var after=Row(db);Require(after.Revision==before.Revision+1,"one acceptance commit");
    Require(Spawn("inspect",dest)==0 && Row(db)==after,"restart inspection no duplicate write");
    return 0;
}
return 64;
