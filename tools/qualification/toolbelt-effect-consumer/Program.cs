using System.Text.Json;
using SupraChat.Core;

// Qualification only. Reuse the actual existing lifecycle reducer. This
// does not create an effect owner, grant validator authority, or release credit.
if (args.Length != 1) throw new ArgumentException("Expected one synthetic receipt file");
var info = new FileInfo(args[0]);
if (info.Length > 16384) throw new InvalidDataException("Receipt exceeds bound");
using var document = JsonDocument.Parse(File.ReadAllBytes(info.FullName));
var root = document.RootElement;
int checks = 0;
void Check(bool ok, string why)
{
    checks++;
    if (!ok) throw new InvalidOperationException(why);
}
Check(root.GetProperty("schema").GetString() == "suprachat-toolbelt-consumer-fixture/v1" &&
    root.GetProperty("donor_commit").GetString() == "318af12346ae891135a11339145fda7baa722ade" &&
    !root.GetProperty("production_admitted").GetBoolean() &&
    !root.GetProperty("raw_credentials_exported").GetBoolean(), "Fixture scope");
var a = root.GetProperty("terminal_a");
var b = root.GetProperty("terminal_b");
Check(root.GetProperty("owner_records_distinct").GetBoolean() &&
    JsonElement.DeepEquals(a,b), "Two actual distinct owner effects should have identical bare reply shape");
Check(a.GetProperty("status").GetString() == "reconciled_terminal" &&
    a.GetProperty("outcome").GetString() == "committed", "Unexpected donor disposition");

// Required future owner receipt fields, not fabricated by client or a new
// authoritative schema. JSON-RPC envelope correlation is insufficient to
// establish these durable bindings. Missing fields are not a negative result.
string[] bindingFields = { "op_id", "epoch", "checkpoint_id", "workset_id",
    "actor_id", "generation", "result_sha256", "owner_evidence_sha256" };
Check(bindingFields.All(field => !a.TryGetProperty(field,out _)),
    "Bare terminal shape evolved; reconcile the actual contract");
Check(root.GetProperty("future_epoch_admitted_without_advance").GetBoolean(),
    "Donor admission behavior changed; reconcile with owner");

// Simulate ONLY a previously admitted SupraChat operation, not a live
// Tool Belt-to-session mapping. The real reducer is the oracle.
var binding = new OperationBinding(Guid.NewGuid(),Guid.NewGuid(),Guid.NewGuid(),
    Guid.NewGuid(),Guid.NewGuid(),1,Guid.NewGuid());
var t = DateTimeOffset.UtcNow;
var running = OperationLifecycle.Apply(OperationLifecycle.Initial(binding),
    new(binding,1,OperationEventKind.Started,t),binding);
Check(running.Applied, "Operation did not start");
var cancel = root.GetProperty("cancel");
Check(cancel.GetProperty("status").GetString() == "uncertain_inflight", "Uncertain effect expected");
var requested = OperationLifecycle.Apply(running.State,
    new(binding,2,OperationEventKind.CancelRequested,t),binding);
Check(requested.Applied && requested.State.CancellationRequested &&
    requested.State.Phase == OperationPhase.Running &&
    requested.State.Acceptance == OperationAcceptance.NotEvaluated,
    "Cancel request promoted to terminal");
Check(!root.GetProperty("release_blocked").GetProperty("releasable").GetBoolean(),
    "Donor released uncertain effect");
Check(root.GetProperty("release_a").GetProperty("releasable").GetBoolean(),
    "Donor owner-side release predicate was expected true");
Check(requested.State.Phase == OperationPhase.Running &&
    requested.State.ResultSha256 is null && requested.State.Acceptance == OperationAcceptance.NotEvaluated,
    "Unbound external effect disposition changed operation");
var wrongBinding = binding with { AttemptId = Guid.NewGuid() };
var digest = new string('a',64);
Check(!OperationLifecycle.Apply(requested.State,
    new(wrongBinding,3,OperationEventKind.Completed,t,digest),binding).Applied,
    "Same-session wrong-attempt effect completed task");
Check(!OperationLifecycle.Apply(requested.State,
    new(binding,3,OperationEventKind.Completed,t),binding).Applied,
    "Completion without result digest");
Check(!OperationLifecycle.Apply(requested.State,
    new(binding,3,OperationEventKind.ValidationPassed,t,digest),binding).Applied,
    "Executor self-validating through observation");
Check(root.GetProperty("wrong_checkpoint").GetProperty("code").GetString() == "CHECKPOINT_BINDING_MISMATCH" &&
    root.GetProperty("wrong_owner").GetProperty("code").GetString() == "OWNER_ATTESTATION_INVALID" &&
    root.GetProperty("old_generation").GetProperty("code").GetString() == "CHECKPOINT_BINDING_MISMATCH" &&
    root.GetProperty("stale_epoch").GetProperty("code").GetString() == "EPOCH_STALE",
    "Donor refused bindings not preserved");

// Separate positive control: independently supplied exact synthetic result,
// then separate validator admission. Not derived from the bare donor receipt.
var completed = OperationLifecycle.Apply(requested.State,
    new(binding,3,OperationEventKind.Completed,t,digest),binding);
Check(completed.Applied && completed.State.Acceptance == OperationAcceptance.NotEvaluated,
    "Completed and accepted collapsed");
var verifier = Guid.NewGuid();
var evidence = new string('b',64);
var report = new OperationValidationObservation(binding,4,t,verifier,digest,evidence,true);
var admission = new OperationValidationAdmission(binding,binding.ExecutorActorId,verifier,digest,true);
Check(!OperationLifecycle.ValidateResult(completed.State,report with { ResultSha256 = new string('c',64) },admission).Applied,
    "Wrong result accepted");
Check(!OperationLifecycle.ValidateResult(completed.State,report,
    admission with { ValidatorActorId = binding.ExecutorActorId }).Applied,
    "Executor identity used as independent validator");
var accepted = OperationLifecycle.ValidateResult(completed.State,report,admission);
Check(accepted.Applied && accepted.State.Acceptance == OperationAcceptance.Accepted,
    "Independent exact synthetic result not accepted");
Console.WriteLine($"R10_CONSUMER_BOUNDARY {checks} checks PASS; donor terminal != operation acceptance; no release authority");
