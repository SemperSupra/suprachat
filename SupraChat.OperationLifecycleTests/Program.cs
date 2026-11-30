using SupraChat.Core;

static void Require(bool value, string label)
{
    if (!value) throw new Exception(label);
}
var b = new OperationBinding(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), 5);
var start = DateTimeOffset.UnixEpoch;
var state = OperationLifecycle.Initial(b);
OperationObservation E(long seq, OperationEventKind kind, string? digest=null) =>
    new(b, seq, kind, start.AddSeconds(seq), digest);
void Apply(OperationObservation evt)
{
    var result = OperationLifecycle.Apply(state, evt, b);
    Require(result.Applied, result.Status);
    state = result.State;
}
void Refuse(OperationObservation evt, string expected, OperationBinding? admission=null)
{
    var result = OperationLifecycle.Apply(state, evt, admission ?? b);
    Require(!result.Applied && !result.Replay && result.Status == expected && result.State == state, expected);
}
var digest = new string('a', 64);
Require(OperationLifecycle.Liveness(state,b.ObserverIncarnation,start,TimeSpan.FromSeconds(5)) == OperationLiveness.Unknown,"initial");
Refuse(E(2,OperationEventKind.Started),"SEQUENCE_GAP_OR_STALE");
Refuse(E(1,OperationEventKind.Started) with { Binding=b with { AttemptId=Guid.NewGuid() }},"ATTEMPT_OR_EPOCH_REFUSED");
Refuse(E(1,OperationEventKind.Started),"ATTEMPT_OR_EPOCH_REFUSED",b with { ControlEpoch=6 });
Refuse(E(1,OperationEventKind.Completed,digest),"INVALID_PHASE_TRANSITION");
Apply(E(1,OperationEventKind.Started));
Require(OperationLifecycle.Apply(state,E(1,OperationEventKind.Started),b).Replay,"replay");
Refuse(E(1,OperationEventKind.Heartbeat),"SEQUENCE_CONFLICT");
Refuse(E(2,OperationEventKind.Checkpoint,"bad"),"INVALID_EVIDENCE_REFERENCE");
Apply(E(2,OperationEventKind.Checkpoint,digest));
Apply(E(3,OperationEventKind.Waiting));
Apply(E(4,OperationEventKind.CancelRequested));
Require(state.CancellationRequested && state.Phase==OperationPhase.Waiting,"cancel request is not stop");
Require(OperationLifecycle.Liveness(state,b.ObserverIncarnation,start.AddSeconds(9),TimeSpan.FromSeconds(5))==OperationLiveness.Stale,"stale");
Require(OperationLifecycle.Liveness(state,Guid.NewGuid(),start.AddSeconds(4),TimeSpan.FromSeconds(5))==OperationLiveness.Unknown,"restart unknown");
Refuse(E(5,OperationEventKind.Heartbeat) with { ObservedAtUtc=start },"OBSERVER_TIME_REGRESSION");
Apply(E(5,OperationEventKind.Heartbeat));
Require(OperationLifecycle.Liveness(state,b.ObserverIncarnation,start.AddSeconds(5),TimeSpan.FromSeconds(5))==OperationLiveness.Fresh,"fresh");
Refuse(E(6,OperationEventKind.ValidationPassed,digest),"SEPARATE_VALIDATOR_ADMISSION_REQUIRED");
Apply(E(6,OperationEventKind.Completed,digest));
Require(state.Acceptance==OperationAcceptance.NotEvaluated && state.ResultSha256==digest,"completion not acceptance");
var validator = Guid.NewGuid();
var actor = Guid.NewGuid();
var admission = new OperationValidationAdmission(b,actor,validator,digest,true);
var evidence = new OperationValidationObservation(b,7,start.AddSeconds(7),validator,digest,new string('b',64),true);
void BadValidation(OperationValidationObservation evt, OperationValidationAdmission grant,string expected)
{
    var v=OperationLifecycle.ValidateResult(state,evt,grant);
    Require(!v.Applied && !v.Replay && v.State==state && v.Status==expected,expected);
}
BadValidation(evidence,admission with {Allowed=false},"INDEPENDENT_VALIDATOR_ADMISSION_REQUIRED");
BadValidation(evidence,admission with {ExecutorActorId=validator},"INDEPENDENT_VALIDATOR_ADMISSION_REQUIRED");
BadValidation(evidence with {ValidatorActorId=actor},admission,"INDEPENDENT_VALIDATOR_ADMISSION_REQUIRED");
BadValidation(evidence with {Binding=b with {AttemptId=Guid.NewGuid()}},admission,"INDEPENDENT_VALIDATOR_ADMISSION_REQUIRED");
BadValidation(evidence,admission with {Binding=b with {ControlEpoch=6}},"INDEPENDENT_VALIDATOR_ADMISSION_REQUIRED");
BadValidation(evidence with {ResultSha256=new string('c',64)},admission,"VALIDATOR_TARGET_MISMATCH");
BadValidation(evidence,admission with {ResultSha256=new string('c',64)},"VALIDATOR_TARGET_MISMATCH");
BadValidation(evidence with {Sequence=8},admission,"SEQUENCE_GAP_OR_STALE");
Refuse(E(7,OperationEventKind.ValidationPassed,digest),"SEPARATE_VALIDATOR_ADMISSION_REQUIRED");
var v=OperationLifecycle.ValidateResult(state,evidence,admission);
Require(v.Applied,"validator applied"); state=v.State;
Require(state.Acceptance==OperationAcceptance.Accepted && state.ValidationSha256!=state.ResultSha256,"validator receipt");
Require(OperationLifecycle.ValidateResult(state,evidence,admission).Replay,"validation replay");
BadValidation(evidence with {Passed=false},admission,"VALIDATOR_DISPOSITION_IMMUTABLE");
Refuse(E(8,OperationEventKind.Failed),"TERMINAL_OUTCOME_IMMUTABLE");
Refuse(E(8,OperationEventKind.ValidationFailed,digest),"SEPARATE_VALIDATOR_ADMISSION_REQUIRED");
Require(OperationLifecycle.Liveness(state,b.ObserverIncarnation,start.AddDays(1),TimeSpan.FromSeconds(5))==OperationLiveness.Terminal,"terminal");
state=OperationLifecycle.Initial(b);
Apply(E(1,OperationEventKind.CancelRequested));
Require(state.Phase==OperationPhase.Admitted,"request not cancelled");
Apply(E(2,OperationEventKind.Cancelled));
Require(state.Phase==OperationPhase.Cancelled && state.Acceptance==OperationAcceptance.NotEvaluated,"observed stop");
Console.WriteLine("R70_OPERATION_LIFECYCLE_PASS");
