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
if((args.Length==2 && args[0]=="produce") || (args.Length==3 && args[0]=="produce-deny"))
{
    var producerDir=args[^1];
    var deny=args[0]=="produce-deny"?args[1]:null;
    Require(deny is null or "missing" or "revoked" or "actor" or "epoch" or "sequence" or "digest","EXACT_PRODUCER_DENIAL_REQUIRED");
    var db=Path.Combine(producerDir,"work.sqlite");
    var output=Path.Combine(producerDir,"result.csv");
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
    W9DurableSessionStore.TypedProducerCommitAuthorization? hostProducerDecision=null;
    var ledger=store.CreateTypedRecoveryFixtureLedger((cp,prior)=>Snapshot(cp,prior,op!,workspace,runtime),Anchors,
        producerAuthorization:()=>hostProducerDecision);
    var session=Session(ledger);
    var binding=new OperationBinding(Guid.ParseExact(session,"N"),Guid.NewGuid(),Guid.NewGuid(),Guid.NewGuid(),Guid.NewGuid(),0,Guid.NewGuid());
    op=OperationLifecycle.Initial(binding);
    // Fixture host chooses a bounded binding separately from the proposed
    // checkpoint; this is not authenticated OS identity or runtime authority.
    hostProducerDecision=new(binding,null,true);
    void RecordBeforeDeniedCommit(string phase)
    {
        var row=Row(db);
        File.WriteAllText(Path.Combine(producerDir,"deny-before.json"),JsonSerializer.Serialize(new
        {revision=row.Revision,digest=row.Digest,phase,output_exists=File.Exists(output),
            result_sha256=File.Exists(output)?Digest(output):null}));
    }
    if(deny is "missing" or "revoked" or "actor" or "epoch")
    {
        RecordBeforeDeniedCommit("initial");
        hostProducerDecision=deny switch
        {
            "missing"=>null,
            "revoked"=>hostProducerDecision with {Allowed=false},
            "actor"=>hostProducerDecision with {Binding=binding with {ExecutorActorId=Guid.NewGuid()}},
            "epoch"=>hostProducerDecision with {Binding=binding with {ControlEpoch=binding.ControlEpoch+1}},
            _=>throw new InvalidOperationException("UNKNOWN_INITIAL_NEGATIVE")
        };
    }
    Change(ledger,session,"r75-task-admitted","admitted");
    Require(deny is null or "sequence" or "digest","INITIAL_DENIAL_ESCAPED");
    hostProducerDecision=null;
    var started=new OperationObservation(binding,op.Sequence+1,OperationEventKind.Started,DateTimeOffset.UtcNow);
    var startTransition=OperationLifecycle.Apply(op,started,binding);
    Require(startTransition.Applied,"START_REFUSED");
    op=startTransition.State;
    hostProducerDecision=new(binding,started,true);
    Change(ledger,session,"r75-task-started","running");
    hostProducerDecision=null;
    Require(Spawn("worker",output)==0,"worker exit");
    var completed=new OperationObservation(binding,op.Sequence+1,OperationEventKind.Completed,DateTimeOffset.UtcNow,Digest(output));
    var completionTransition=OperationLifecycle.Apply(op,completed,binding);
    Require(completionTransition.Applied,"COMPLETION_REFUSED");
    op=completionTransition.State;
    hostProducerDecision=new(binding,completed,true);
    if(deny is "sequence" or "digest")
    {
        RecordBeforeDeniedCommit("completed");
        hostProducerDecision=hostProducerDecision with {Observation=deny=="sequence"?
            completed with {Sequence=completed.Sequence+1}:completed with {EvidenceSha256=new string('0',64)}};
    }
    Change(ledger,session,"r75-task-completed","completed");
    Require(deny is null,"COMPLETION_DENIAL_ESCAPED");
    hostProducerDecision=null;
    Require(store.ReadTypedFixtureSnapshot()!.Attempts.Single().Operation.Acceptance==OperationAcceptance.NotEvaluated,"completion not acceptance");
    return 0;
}
if((args.Length==2 && args[0]=="accept") || (args.Length==3 && args[0] is "accept-fault" or "accept-deny"))
{
    var folder=args[^1];
    if(args[0]=="accept-deny")
        Require(args[1] is "missing" or "revoked" or "stale" or "self" or "digest" or "sequence","EXACT_NEGATIVE_REQUIRED");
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
    W9DurableSessionStore.TypedValidationCommitAuthorization? hostDecision=null;
    var ledger=store.CreateTypedRecoveryFixtureLedger((cp,prior)=>Snapshot(cp,prior,op,workspace,runtime),Anchors,()=>hostDecision);
    Require(op.Phase==OperationPhase.Completed && op.Acceptance==OperationAcceptance.NotEvaluated && op.ResultSha256==Digest(output),"exact recovered result");
    Require(Spawn("validator",output,proof)==0,"validator exit");
    var validator=Guid.NewGuid();
    // Independent fixture host observes the exact producer result and validator
    // output, then issues an in-memory decision. A real authenticated host is
    // a separate prerequisite; no restored checkpoint is itself authority.
    var observedResult=Digest(output);
    var observedProof=Digest(proof);
    var observation=new OperationValidationObservation(op.Binding,op.Sequence+1,DateTimeOffset.UtcNow,validator,observedResult,observedProof,true);
    var decision=new OperationValidationAdmission(op.Binding,op.Binding.ExecutorActorId,validator,observedResult,true);
    var v=OperationLifecycle.ValidateResult(op,observation,decision);
    Require(v.Applied,"validator admission");op=v.State;
    hostDecision=new(decision,observation.Sequence,observedProof);
    if(args[0]=="accept-deny")
    {
        hostDecision=args[1] switch
        {
            "missing"=>null,
            "revoked"=>hostDecision with { Admission=decision with { Allowed=false } },
            "stale"=>hostDecision with { Admission=decision with { Binding=decision.Binding with { ControlEpoch=decision.Binding.ControlEpoch+1 } } },
            "self"=>hostDecision with { Admission=decision with { ValidatorActorId=decision.ExecutorActorId } },
            "digest"=>hostDecision with { EvidenceSha256=new string('0',64) },
            "sequence"=>hostDecision with { Sequence=observation.Sequence+1 },
            _=>throw new InvalidOperationException("UNKNOWN_NEGATIVE")
        };
    }
    Change(ledger,Session(ledger),"r75-task-accepted","accepted");
    hostDecision=null;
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
if(args is ["admission-run",var admissionTarget])
{
    var dest=Path.GetFullPath(admissionTarget);
    Require(!Directory.Exists(dest),"OWNED_OUTPUT_MUST_BE_NEW");Directory.CreateDirectory(dest);
    Require(Spawn("produce",dest)==0,"ACTUAL_PRODUCER_EXIT");
    var db=Path.Combine(dest,"work.sqlite");
    var productPath=Path.Combine(dest,"result.csv");
    var originalRow=Row(db);var original=ObserveAcceptedState(dest);
    var productHash=Digest(productPath);var productTime=File.GetLastWriteTimeUtc(productPath);
    var negatives=new List<object>();
    foreach(var testCase in new[]{"missing","revoked","stale","self","digest","sequence"})
    {
        var exit=Spawn("accept-deny",testCase,dest);
        Require(exit==78,"EXPECTED_FAIL_STOP_"+testCase);
        var recovered=ObserveAcceptedState(dest);
        Require(Row(db)==originalRow && recovered==original,"DENIED_WRITE_MUTATED_"+testCase);
        Require(Digest(productPath)==productHash && File.GetLastWriteTimeUtc(productPath)==productTime,"PRODUCER_REPLAY_"+testCase);
        negatives.Add(new {test=testCase,exit_code=exit,unchanged=true,acceptance=recovered.Acceptance.ToString()});
    }
    Require(Spawn("accept",dest)==0,"FRESH_EXPLICIT_ACCEPTANCE");
    var finalRow=Row(db);var accepted=ObserveAcceptedState(dest);
    Require(finalRow.Revision==originalRow.Revision+1 && accepted.Binding==original.Binding &&
            accepted.Acceptance==OperationAcceptance.Accepted && accepted.ValidationSha256==Digest(Path.Combine(dest,"validation.json")),"EXACT_ACCEPTANCE");
    Require(Digest(productPath)==productHash && File.GetLastWriteTimeUtc(productPath)==productTime,"PRODUCER_OUTPUT_UNCHANGED");
    Require(Spawn("inspect",dest)==0 && Row(db)==finalRow,"INERT_RESTORE");
    File.WriteAllText(Path.Combine(dest,"admission-receipt.json"),JsonSerializer.Serialize(new {
        schema="suprachat-r79-explicit-validation-admission/v1",result="PASS",negatives,
        revision_before=originalRow.Revision,revision_final=finalRow.Revision,
        result_sha256=productHash,validator_sha256=accepted.ValidationSha256,attempt_id=accepted.Binding.AttemptId,
        fixture_host_decision=true,production_authority=false,automatic_replay=false},new JsonSerializerOptions{WriteIndented=true}));
    Console.WriteLine("R79_EXPLICIT_VALIDATION_ADMISSION_PASS");
    return 0;
}
if(args is ["producer-admission-run",var producerTarget])
{
    var dest=Path.GetFullPath(producerTarget);
    Require(!Directory.Exists(dest),"OWNED_OUTPUT_MUST_BE_NEW");Directory.CreateDirectory(dest);
    var cases=new List<object>();
    foreach(var testCase in new[]{"missing","revoked","actor","epoch","sequence","digest"})
    {
        var caseDir=Path.Combine(dest,testCase);Directory.CreateDirectory(caseDir);
        Require(Spawn("produce-deny",testCase,caseDir)==78,"EXPECTED_PRODUCER_FAIL_STOP_"+testCase);
        using var witness=JsonDocument.Parse(File.ReadAllText(Path.Combine(caseDir,"deny-before.json")));
        var b=witness.RootElement;
        var db=Path.Combine(caseDir,"work.sqlite");
        var row=Row(db);
        Require(row.Revision==b.GetProperty("revision").GetInt64() && row.Digest==b.GetProperty("digest").GetString(),"DENIED_PRODUCER_WRITE_MUTATED_"+testCase);
        using var store=W9DurableSessionStore.OpenTypedRecoveryFixture(db,row.Revision,row.Digest);
        var snapshot=store.ReadTypedFixtureSnapshot();
        var ledger=store.CreateTypedRecoveryFixtureLedger((cp,prior)=>throw new Exception("UNEXPECTED_WRITE"),Anchors);
        Require(!ledger.InspectAll().TerminalExecutionAllowed && !ledger.InspectAll().ChatSubmissionAllowed,"NO_EFFECT_AUTHORITY");
        var product=Path.Combine(caseDir,"result.csv");
        var initial=b.GetProperty("phase").GetString()=="initial";
        if(initial)
            Require(snapshot is null && !File.Exists(product),"DENIED_INITIAL_STARTED_WORK");
        else
        {
            var recovered=snapshot!.Attempts.Single().Operation;
            Require(recovered.Phase==OperationPhase.Running && recovered.Acceptance==OperationAcceptance.NotEvaluated &&
                recovered.ResultSha256 is null && File.Exists(product) && Digest(product)==b.GetProperty("result_sha256").GetString(),"DENIED_COMPLETION_NOT_INERT");
        }
        Require(Row(db)==row,"READBACK_MUTATED");
        cases.Add(new{test=testCase,exit_code=78,revision=row.Revision,unchanged=true,
            producer_started=!initial,completion_committed=false,automatic_replay=false});
    }
    var positive=Path.Combine(dest,"positive");
    Require(Spawn("run",positive)==0,"EXPLICIT_PRODUCER_AND_VALIDATOR_POSITIVE");
    File.WriteAllText(Path.Combine(dest,"producer-admission-receipt.json"),JsonSerializer.Serialize(new{
        schema="suprachat-r81-producer-admission/v1",result="PASS",negatives=cases,positive_result_sha256=Digest(Path.Combine(positive,"result.csv")),
        production_authority=false,automatic_replay=false},new JsonSerializerOptions{WriteIndented=true}));
    Console.WriteLine("R81_EXPLICIT_PRODUCER_ADMISSION_PASS");
    return 0;
}
return 64;
