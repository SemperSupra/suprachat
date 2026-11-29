#!/usr/bin/env python3
"""R48 independent critic tests, stdlib only; no network, repo mutation or secrets."""
from __future__ import annotations
import copy
import json
from pathlib import Path
from tools.qualification.validate_parallel_workset import validate, bounded_actor_cards

FIXTURE=Path(__file__).parent/"fixtures"/"parallel_workset_synthetic.json"

def reject(plan, code, admission=False):
    try:
        bounded_actor_cards(plan) if admission else validate(plan)
    except ValueError as e:
        assert code in str(e), (code, str(e))
        return
    raise AssertionError("UNSAFE_PLAN_ADMITTED:"+code)

def main():
    base=json.loads(FIXTURE.read_text(encoding="utf-8"))
    outcome=validate(base)
    assert outcome["concurrent"]==0
    assert outcome["candidate_count"]==2
    assert len(outcome["ready_candidates"])==2
    assert outcome["selection_required"] is True
    assert len(outcome["runnable"])==2
    assert outcome["blocked"]==["protected-hil-fence"]
    assert outcome["private_source_in_public_ci"] is False
    assert outcome["tool_authority_granted"] is False
    cards=bounded_actor_cards(base)
    assert cards["parallel_count"]==2
    assert len(cards["cards"])==2
    assert cards["grants_execution_authority"] is False
    assert cards["no_private_github_actions"] is True
    for card in cards["cards"]:
        assert len(card["base_sha"])==40
        assert card["branch"].startswith("agent/")
        assert card["oracle_command"]
        assert card["negative_case"]
        assert "token" not in card and "credentials" not in card


    def change(fn):
        v=copy.deepcopy(base)
        fn(v)
        return v
    # A blocked dependency or exhausted venue can leave one, or zero, safe
    # READY tasks. That is not a plan-schema failure or an authorization grant.
    one=change(lambda x:x["tasks"][0].update(state="DONE"))
    one_result=validate(one)
    assert one_result["concurrent"]==0
    assert one_result["candidate_count"]==1
    assert one_result["parallelism_disposition"]=="WIDTH_ONE_REQUIRES_DLE_REASON"
    assert one_result["width_one_requires_dle_reason"] is True
    assert bounded_actor_cards(one)["parallel_count"]==1

    none=change(lambda x:[task.update(state="HELD",blocker="Qualified execution venue unavailable")
                          for task in x["tasks"] if task["state"]=="READY"])
    none_result=validate(none)
    assert none_result["concurrent"]==0
    assert none_result["candidate_count"]==0
    assert none_result["parallelism_disposition"]=="NO_READY"
    assert none_result["width_one_requires_dle_reason"] is False
    assert bounded_actor_cards(none)["parallel_count"]==0

    # Candidate validation must not confuse READY with admitted execution.
    crowded=change(lambda x:x["tasks"].extend([
        dict(x["tasks"][0],id="extra-ready-alpha",source_branch="agent/r48-extra-alpha",
             write_paths=["tools/qualification"]),
        dict(x["tasks"][1],id="extra-ready-beta",source_branch="agent/r48-extra-beta",
             write_paths=["tools/more"])]))
    crowd=validate(crowded)
    assert crowd["candidate_count"]==4 and crowd["concurrent"]==0
    assert crowd["selection_required"] is True
    reject(crowded,"CONCURRENT_CAPACITY_EXCEEDED",admission=True)
    overlap=change(lambda x:x["tasks"][1].update(write_paths=["tools/qualification"]))
    assert validate(overlap)["candidate_count"]==2
    reject(overlap,"WRITE_PATH_COLLISION",admission=True)
    running_overlap=change(lambda x:(
        x["tasks"][0].update(state="RUNNING"),
        x["tasks"][1].update(state="RUNNING",write_paths=["tools/qualification"])))
    reject(running_overlap,"WRITE_PATH_COLLISION")
    assert bounded_actor_cards(base)["admission_required"] is True
    assert bounded_actor_cards(base)["selected_by_r49_selector"] is False

    cases=[
       (lambda x:x["tasks"][1].update(source_branch=x["tasks"][0]["source_branch"]), "SHARED_BRANCH_COLLISION", True),
       (lambda x:x["tasks"][1].update(write_paths=["tools/qualification"]), "WRITE_PATH_COLLISION", True),
       (lambda x:x["tasks"][1].update(write_paths=["tools"]), "WRITE_PATH_COLLISION", True),
       (lambda x:x["tasks"][1].update(depends_on=["actor-contract-critic"]), "DEPENDENT_TASK_SCHEDULED_TOO_EARLY"),
       (lambda x:x["tasks"][2].update(state="READY",blocker=None,source_branch="agent/r48-held-tool",oracle_command="python -m tools.qualification.test_parallel_workset"), "DEPENDENT_TASK_SCHEDULED_TOO_EARLY"),
       (lambda x:x["tasks"][0].update(source_branch="evil:escape"), "SOURCE_BRANCH_REQUIRED"),
       (lambda x:x["tasks"][0].update(base_sha="unpinned"), "TASK_PIN"),
       (lambda x:x["tasks"][0].update(oracle_command="rm -rf /; echo pass"), "UNSAFE_ORACLE_COMMAND"),
       (lambda x:x["tasks"][0].update(negative_case="none"), "NEGATIVE_CASE_MISSING"),
       (lambda x:x["tasks"][0].update(acceptance_oracle="okay"), "MISSING_ORACLE"),
       (lambda x:x["tasks"][0].update(audiences=["agent"]), "AUDIENCE_PARITY"),
       (lambda x:x["tasks"][0].update(human_override_response="IGNORE"), "HUMAN_PREEMPTION_LOST"),
       (lambda x:x["tasks"][0].update(repo="SemperSupra/suprachat-private"), "PRIVATE_SOURCE_PUBLIC_GHA"),
       (lambda x:x["budget"].update(private_gha_minutes=1), "COST_OR_DELEGATION_BOUNDARY"),
       (lambda x:x["budget"].update(paid_usd=10), "COST_OR_DELEGATION_BOUNDARY"),
       (lambda x:x["budget"].update(recursive_delegation=True), "COST_OR_DELEGATION_BOUNDARY"),
       (lambda x:x["authority"].update(owner_controls_merge=False), "AUTHORITY_BOUNDARY"),
       (lambda x:x["tasks"][0].update(write_paths=["../secrets"]), "PATHS"),
       (lambda x:x["tasks"][2].update(depends_on=["unknown-task"]), "UNKNOWN_DEPENDENCY"),
       (lambda x:x["tasks"][0].update(depends_on=["protected-hil-fence"]), "DEPENDENT_TASK_SCHEDULED_TOO_EARLY"),
       (lambda x:x["tasks"][2].update(depends_on=["protected-hil-fence"]), "UNKNOWN_DEPENDENCY"),
       (lambda x:x["tasks"][0].update(id="actor-bootstrap-baton"), "TASK_ID"),
       (lambda x:x.update(integration_gates=["owner-approved-merge","exact-head-public-ci"]), "INTEGRATION_ORDER"),
    ]
    for mutation, code, *flags in cases:
        reject(change(mutation),code,admission=bool(flags))
    print(json.dumps({"schema":"suprachat-r48-batch-critic-test/v1",
                      "result":"PASS","negative_cases":len(cases),
                      "runnable":outcome["runnable"],"actual_workers_dispatched":False,
                      "private_source_uploaded":False,
                      "protected_host_mutated":False},sort_keys=True))
if __name__=="__main__":
    main()
