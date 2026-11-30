using SupraChat.Core;

static void Require(bool condition,string label)
{
    if (!condition) throw new Exception(label);
}
static void Invalid(Action action)
{
    try { action(); }
    catch (InvalidDataException) { return; }
    throw new Exception("INVALID_ACCEPTED");
}
var id = Guid.NewGuid();
var binding = Guid.NewGuid();
var attempt = Guid.NewGuid();
var digest = new string('a',64);
var entry = new WorkspaceRecoveryEntry(id,2,0,WorkspaceRetention.Recoverable,
    WorkspaceExecutionLifetime.Detached,binding,attempt,digest);
var snapshot = new WorkspaceRecoverySnapshot(WorkspaceRecoveryPolicy.Schema,3,new[]{entry});
WorkspaceRecoveryPolicy.ValidateSnapshot(snapshot);
Invalid(()=>WorkspaceRecoveryPolicy.ValidateSnapshot(snapshot with {Schema="v99"}));
Invalid(()=>WorkspaceRecoveryPolicy.ValidateSnapshot(snapshot with {Workspaces=new[]{entry,entry}}));
Invalid(()=>WorkspaceRecoveryPolicy.ValidateSnapshot(snapshot with {Workspaces=new[]{entry,entry with {WorkspaceId=Guid.NewGuid()}}}));
Invalid(()=>WorkspaceRecoveryPolicy.ValidateSnapshot(snapshot with {Workspaces=new[]{entry with {Retention=WorkspaceRetention.Ephemeral}}}));
Invalid(()=>WorkspaceRecoveryPolicy.ValidateSnapshot(snapshot with {Workspaces=new[]{entry with {AttemptId=null}}}));
Invalid(()=>WorkspaceRecoveryPolicy.ValidateSnapshot(snapshot with {Workspaces=new[]{entry with {DraftDigest="secret-like-raw-value"}}}));
Invalid(()=>WorkspaceRecoveryPolicy.ValidateSnapshot(snapshot with {Workspaces=new[]{entry with {Lifetime=(WorkspaceExecutionLifetime)99}}}));
Require(WorkspaceRecoveryPolicy.CanPersistTransition(null,entry),"first save");
Require(!WorkspaceRecoveryPolicy.CanPersistTransition(entry,entry),"stale");
Require(!WorkspaceRecoveryPolicy.CanPersistTransition(entry,entry with {SessionRevision=3,Retention=WorkspaceRetention.Ephemeral}),"retention downgrade");
Require(!WorkspaceRecoveryPolicy.CanPersistTransition(null,entry with {Retention=WorkspaceRetention.Ephemeral}),"ephemeral not saved");
var ev = new WorkspaceRuntimeEvidence(id,2,binding,attempt,RuntimeRecoveryObservation.LiveMatching,false);
void Expect(WorkspaceRecoveryEntry x, WorkspaceRuntimeEvidence? y, WorkspaceRecoveryAction action,bool restore=true)
{
    var d=WorkspaceRecoveryPolicy.Decide(x,y);
    Require(d.Action==action && d.RestorePresentation==restore && !d.AutoReplayEffects && !d.ExecutionAdmitted, d.Reason);
}
Expect(entry,null,WorkspaceRecoveryAction.ReconcileRequired);
Expect(entry,ev with {AttemptId=Guid.NewGuid()},WorkspaceRecoveryAction.ReconcileRequired);
Expect(entry,ev with {SessionRevision=1},WorkspaceRecoveryAction.ReconcileRequired);
Expect(entry,ev with {Observation=RuntimeRecoveryObservation.Conflict},WorkspaceRecoveryAction.ReconcileRequired);
Expect(entry,ev,WorkspaceRecoveryAction.ReattachReadOnly);
Expect(entry,ev with {Observation=RuntimeRecoveryObservation.ExitedMatching},WorkspaceRecoveryAction.RestorePresentationOnly);
var checkpoint = entry with {Lifetime=WorkspaceExecutionLifetime.Checkpoint,CheckpointDigest=digest};
Expect(checkpoint,ev with {Observation=RuntimeRecoveryObservation.MissingVerified,NativeCheckpointResumeSupported=true},
    WorkspaceRecoveryAction.CheckpointResumeRequiresAdmission);
Expect(checkpoint,ev with {Observation=RuntimeRecoveryObservation.Unknown,NativeCheckpointResumeSupported=true},WorkspaceRecoveryAction.ReconcileRequired);
Expect(entry with {Retention=WorkspaceRetention.Ephemeral},ev,WorkspaceRecoveryAction.RestorePresentationOnly,false);
Expect(entry with {RuntimeBindingId=null,AttemptId=null},null,WorkspaceRecoveryAction.RestorePresentationOnly);
Console.WriteLine("R70_WORKSPACE_RECOVERY_POLICY_PASS");
