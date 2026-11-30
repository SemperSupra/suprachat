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

// Read recovered evidence under the existing store lock. No restored
// metadata grants authority and no inspection callback can persist.
static OperationLifecycleState ObserveAcceptedState(string dir)
{
    var db=Path.Combine(dir,"work.sqlite");var row=Row(db);
    using var store=W9DurableSessionStore.OpenTypedRecoveryFixture(db,row.Revision,row.Digest);
    var operation=store.ReadTypedFixtureSnapshot()!.Attempts.Single().Operation;
    var ledger=store.CreateTypedRecoveryFixtureLedger((cp,prior)=>throw new Exception("UNEXPECTED_WRITE"),Anchors);
    Require(!ledger.InspectAll().TerminalExecutionAllowed&&!ledger.InspectAll().ChatSubmissionAllowed,"NO_EFFECT_AUTHORITY");
    Require(operation.Phase==OperationPhase.Completed && operation.ResultSha256==Digest(Path.Combine(dir,"result.csv")),"EXACT_COMPLETED_RESULT");
    return operation;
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
if((args.Length==2 && args[0]=="accept") || (args.Length==3 && args[0]=="accept-fault"))
{
    var folder=args[^1];
    if(args[0]=="accept-fault")
    {
        Require(args[1] is "RECOVERY_BEFORE_COMMIT" or "RECOVERY_AFTER_COMMIT","EXACT_FAULT_REQUIRED");
        Environment.SetEnvironmentVariable("SUPRACHAT_W9_RDTE_FAULTS","1");
        Environment.SetEnvironmentVariable("SUPRACHAT_W9_FAULT",args[1]);
    }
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
if(args is ["crash-run",var crashTarget])
{
    var dest=Path.GetFullPath(crashTarget);
    Require(!Directory.Exists(dest),"OWNED_OUTPUT_MUST_BE_NEW");Directory.CreateDirectory(dest);
    var outcomes=new List<object>();
    foreach(var (name,fault,expectedExit) in new[]{
        ("before","RECOVERY_BEFORE_COMMIT",88),("after","RECOVERY_AFTER_COMMIT",89)})
    {
        var armDir=Path.Combine(dest,name);Directory.CreateDirectory(armDir);
        Require(Spawn("produce",armDir)==0,"PRODUCER_HOST_EXIT");
        var db=Path.Combine(armDir,"work.sqlite");var result=Path.Combine(armDir,"result.csv");
        var before=Row(db);
        var original=ObserveAcceptedState(armDir);
        Require(original.Acceptance==OperationAcceptance.NotEvaluated && Row(db)==before,"BEFORE_FAULT_COMPLETION_ONLY");
        var originalDigest=Digest(result);var originalTime=File.GetLastWriteTimeUtc(result);
        var exit=Spawn("accept-fault",fault,armDir);
        Require(exit==expectedExit,"EXACT_FAIL_STOP_EXIT");
        var observed=Row(db);
        var restored=ObserveAcceptedState(armDir);
        Require(restored.Binding==original.Binding && restored.ResultSha256==original.ResultSha256,"SAME_ATTEMPT_AND_PRODUCT");
        Require(Row(db)==observed,"READBACK_IS_INERT");
        if(name=="before")
        {
            Require(observed==before && restored.Acceptance==OperationAcceptance.NotEvaluated,"ROLLBACK_OBSERVED");
            // Explicit read-only validation retry only after exact durable rollback
            // is observed. Never re-execute the producer or guess at ambiguous state.
            Require(Spawn("accept",armDir)==0,"EXPLICIT_POST_ROLLBACK_VALIDATION");
        }
        else
        {
            Require(observed.Revision==before.Revision+1 && observed.Digest!=before.Digest &&
                    restored.Acceptance==OperationAcceptance.Accepted,"POST_COMMIT_ACCEPTANCE_OBSERVED");
            // The durable acceptance already exists: inspect it; no validation
            // or producer replay.
        }
        var final=Row(db);
        var accepted=ObserveAcceptedState(armDir);
        Require(final.Revision==before.Revision+1 && accepted.Binding==original.Binding &&
                accepted.Acceptance==OperationAcceptance.Accepted,"EXACT_ONE_ACCEPTANCE_COMMIT");
        Require(accepted.ValidationSha256==Digest(Path.Combine(armDir,"validation.json")),"INDEPENDENT_VALIDATOR_RECEIPT");
        Require(Digest(result)==originalDigest && File.GetLastWriteTimeUtc(result)==originalTime,"PRODUCER_OUTPUT_UNCHANGED");
        Require(Spawn("inspect",armDir)==0 && Row(db)==final,"INSPECTION_NO_WRITE");
        outcomes.Add(new {arm=name,fault,exit_code=exit,revision_before=before.Revision,revision_after_fault=observed.Revision,
            revision_final=final.Revision,durable_outcome_after_fault=restored.Acceptance.ToString(),
            task_id=accepted.Binding.TaskId,operation_id=accepted.Binding.OperationId,attempt_id=accepted.Binding.AttemptId,
            result_sha256=accepted.ResultSha256,validator_sha256=accepted.ValidationSha256,
            producer_replayed=false,explicit_validation_retry=name=="before",accepted=true});
    }
    File.WriteAllText(Path.Combine(dest,"crash-receipt.json"),JsonSerializer.Serialize(new{
        schema="suprachat-r78-w9-crash-acceptance/v1",arms=outcomes,production_authority=false,automatic_replay=false,
        result="PASS",host_reboot="NOT_RUN"},new JsonSerializerOptions{WriteIndented=true}));
    Console.WriteLine("R78_W9_ACTUAL_CRASH_ACCEPTANCE_PASS");
    return 0;
}
return 64;
