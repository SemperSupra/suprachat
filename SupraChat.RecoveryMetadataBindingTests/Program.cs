using SupraChat.Core;
using System.Text.Json;

static void Require(bool condition,string message)
{
    if(!condition) throw new Exception(message);
}
static void Refuse(Action action,string expected)
{
    try { action(); }
    catch(InvalidDataException e) when(e.Message==expected) { return; }
    throw new Exception("EXPECTED_REFUSAL_"+expected);
}
SessionLedgerCheckpoint? checkpoint=null;
var ledger=new SharedSessionLedger(persist:cp=>checkpoint=cp);
var a=Guid.ParseExact(ledger.Open("r74-recovery-open-a","automation","a").Session!.Id,"N");
var b=Guid.ParseExact(ledger.Open("r74-recovery-open-b","automation","b").Session!.Id,"N");
var cp=checkpoint!;
var wa=Guid.NewGuid();var wb=Guid.NewGuid();var runtime=Guid.NewGuid();
var opId=Guid.NewGuid();var task=Guid.NewGuid();var observer=Guid.NewGuid();var actor=Guid.NewGuid();
var digest=new string('a',64);
OperationLifecycleState State(Guid session,Guid taskId,Guid operation,long epoch,bool terminal)
{
    var binding=new OperationBinding(session,taskId,operation,Guid.NewGuid(),observer,epoch,actor);
    var state=OperationLifecycle.Initial(binding);
    state=OperationLifecycle.Apply(state,new(binding,1,OperationEventKind.Started,DateTimeOffset.UnixEpoch),binding).State;
    if(terminal)
        state=OperationLifecycle.Apply(state,new(binding,2,OperationEventKind.Completed,DateTimeOffset.UnixEpoch.AddSeconds(1),digest),binding).State;
    Require(OperationLifecycle.IsValidState(state),"fixture lifecycle");
    return state;
}
var history=State(a,task,opId,3,true);
var active=State(a,task,opId,5,false);
var unresolved=State(a,Guid.NewGuid(),Guid.NewGuid(),4,false);
var w1=new RecoveryWorkspaceBinding(a,"owner-a",5,new(wa,0,0,WorkspaceRetention.Recoverable,
    WorkspaceExecutionLifetime.Detached,runtime,active.Binding.AttemptId));
var w2=new RecoveryWorkspaceBinding(b,"owner-b",1,new(wb,0,1,WorkspaceRetention.Persistent,
    WorkspaceExecutionLifetime.Attached));
var entries=new[]{new RecoveryAttemptBinding(wa,runtime,history),new(wa,runtime,active),
    new(wa,null,unresolved)};
var anchors=new[]{new RecoveryOwnerAnchor(a,0,"owner-a",5),new(b,0,"owner-b",1)};
var snapshot=new RecoveryMetadataSnapshot(RecoveryMetadataBinding.Schema,cp.Sequence,new[]{w1,w2},entries);
RecoveryMetadataProjection Validate(RecoveryMetadataSnapshot s, IReadOnlyList<RecoveryOwnerAnchor>? auth=null)=>
    RecoveryMetadataBinding.ValidateAndProject(cp,s,auth??anchors);
var projection=Validate(snapshot);
Require(projection.Attempts.Count==3 && !projection.EffectAdmitted && !projection.AutomaticReplay &&
    projection.Attempts.All(x=>!x.EffectAdmitted&&!x.AutomaticReplay),"no replay");
Require(projection.Attempts.Single(x=>x.AttemptId==history.Binding.AttemptId).Disposition==RecoveryAttemptDisposition.HistoricalTerminal,"history");
Require(projection.Attempts.Single(x=>x.AttemptId==unresolved.Binding.AttemptId).StaleEpoch,"old epoch retained");
Require(projection.Attempts.Single(x=>x.AttemptId==active.Binding.AttemptId).Disposition==RecoveryAttemptDisposition.ReconcileRequired,"current epoch still reconcile");
var roundtrip=JsonSerializer.Deserialize<RecoveryMetadataSnapshot>(JsonSerializer.Serialize(snapshot))!;
Require(Validate(roundtrip).Attempts.SequenceEqual(projection.Attempts),"typed roundtrip");

Refuse(()=>Validate(snapshot with {LedgerSequence=cp.Sequence-1}),"RECOVERY_SNAPSHOT_BINDING_INVALID");
Refuse(()=>Validate(snapshot with {Workspaces=new[]{w1 with {OwnerActorId="spoof"},w2}}),"RECOVERY_WORKSPACE_AUTHORITY_MISMATCH");
Refuse(()=>Validate(snapshot,new[]{anchors[0] with {OwnerEpoch=6},anchors[1]}),"RECOVERY_WORKSPACE_AUTHORITY_MISMATCH");
Refuse(()=>Validate(snapshot with {Workspaces=new[]{w1 with {Workspace=w1.Workspace with {SessionRevision=1}},w2}}),"RECOVERY_WORKSPACE_AUTHORITY_MISMATCH");
Refuse(()=>Validate(snapshot with {Workspaces=new[]{w1 with {SessionId=Guid.NewGuid()},w2}}),"RECOVERY_WORKSPACE_AUTHORITY_MISMATCH");
Refuse(()=>Validate(snapshot with {Workspaces=new[]{w1,w1}}),"RECOVERY_WORKSPACE_AUTHORITY_MISMATCH");
Refuse(()=>Validate(snapshot with {Workspaces=new[]{w1 with {Workspace=w1.Workspace with {Retention=WorkspaceRetention.Ephemeral}},w2}}),"EPHEMERAL_OR_DUPLICATE_WORKSPACE");
Refuse(()=>Validate(snapshot with {Workspaces=new[]{w1 with {Workspace=w1.Workspace with {DraftDigest=new string('A',64)}},w2}}),"RECOVERY_WORKSPACE_AUTHORITY_MISMATCH");
Refuse(()=>Validate(snapshot with {Attempts=entries.Append(entries[1]).ToArray()}),"RECOVERY_ATTEMPT_AUTHORITY_MISMATCH");
Refuse(()=>Validate(snapshot with {Attempts=entries.Append(new(wb,null,active)).ToArray()}),"RECOVERY_ATTEMPT_AUTHORITY_MISMATCH");
Refuse(()=>Validate(snapshot with {Attempts=entries.Append(new(wa,null,State(a,Guid.NewGuid(),Guid.NewGuid(),6,false))).ToArray()}),"RECOVERY_ATTEMPT_AUTHORITY_MISMATCH");
Refuse(()=>Validate(snapshot with {Attempts=entries.Append(new(wa,null,State(a,task,opId,4,false))).ToArray()}),"RECOVERY_MULTIPLE_UNRESOLVED_ATTEMPTS");
Refuse(()=>Validate(snapshot with {Attempts=entries.Append(new(wa,null,State(a,Guid.NewGuid(),opId,4,true))).ToArray()}),"RECOVERY_OPERATION_IDENTITY_CONFLICT");
Refuse(()=>Validate(snapshot with {Attempts=entries.Append(new(wb,runtime,State(b,Guid.NewGuid(),Guid.NewGuid(),1,true))).ToArray()}),"RECOVERY_RUNTIME_CROSS_WORKSPACE");
Refuse(()=>Validate(snapshot with {Attempts=new[]{entries[0],entries[2]}}),"RECOVERY_RUNTIME_ATTEMPT_MISMATCH");
Refuse(()=>Validate(snapshot with {Workspaces=new[]{w1 with {Workspace=w1.Workspace with {CheckpointDigest=digest}},w2}}),"RECOVERY_RUNTIME_ATTEMPT_MISMATCH");
Refuse(()=>Validate(snapshot with {Attempts=new[]{entries[0] with {Operation=history with {LastObservation=null}},entries[1],entries[2]}}),"RECOVERY_ATTEMPT_INVALID");
Console.WriteLine("R74_TYPED_RECOVERY_BINDING_PASS");
