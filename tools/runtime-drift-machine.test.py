#!/usr/bin/env python3
"""Exercise the real CLI and stdio reducer with public synthetic metadata only."""
import copy
import datetime as dt
import json
from pathlib import Path
import subprocess
import sys


command = sys.argv[1:]
if command[:1] == ["--"]:
    command = command[1:]
if not command:
    raise SystemExit("Usage: runtime-drift-machine.test.py -- <dotnet> <automation.dll>")
fixture = json.loads((Path(__file__).resolve().parents[1] / "oracles/runtime-drift/synthetic-browser-version-drift.json").read_text())
now = dt.datetime.now(dt.timezone.utc)
fixture["baseline"]["observation"]["provenance"]["observed_at_utc"] = (now - dt.timedelta(seconds=2)).isoformat()
fixture["observation"]["provenance"]["observed_at_utc"] = (now - dt.timedelta(seconds=1)).isoformat()
checks = 0


def require(condition, message):
    global checks
    if not condition:
        raise AssertionError(message)
    checks += 1


def run(args, data=None, expected=0):
    result = subprocess.run(command + args, input=data, text=True, encoding="utf-8", capture_output=True, timeout=30)
    require(result.returncode == expected, f"Unexpected exit for {args[0]}: {result.returncode}")
    return result.stdout


def assess(value, expected=0):
    return json.loads(run(["runtime-drift-assess", "--stdin"], json.dumps(value), expected))


def no_authority(assessment):
    for key in ("actuation_permitted", "tool_authority_granted", "activation_permitted", "release_permitted",
                "requirements_modification_permitted", "oracle_modification_permitted"):
        require(assessment[key] is False, f"Drift comparison granted {key}")
    require(assessment["qualification_state"] == "NOT_QUALIFIED", "Metadata fabricated qualification")


contract = json.loads(run(["runtime-drift-contract"]))["value"]
require(contract["executes_programs"] is False and contract["activates_adaptations"] is False, "Contract overclaims action")
help_result = json.loads(run(["runtime-drift-assess", "--help"]))
require(help_result["invoked"] is False, "Help invoked a reducer")
drift = assess(fixture)["value"]
require(drift["assessment"]["status"] == "Drift", "Version change was not observed")
require("RUNTIME_VERSION_CHANGED" in drift["assessment"]["changes"], "Version reason missing")
require(drift["assessment"]["evidence_grade"] == "SYNTHETIC_ONLY", "Fixture became runtime evidence")
require(drift["running_gui_inspected"] is False and drift["harness_or_model_invoked"] is False, "Reducer fabricated live observation")
no_authority(drift["assessment"])
request = drift["adaptation_request"]
require(request["payload_scope"] == "METADATA_ONLY" and request["may_apply_generated_patch"] is False, "Patch self-activation")

match_input = copy.deepcopy(fixture)
match_input["observation"]["runtime_version"] = match_input["baseline"]["observation"]["runtime_version"]
match = assess(match_input)["value"]
require(match["assessment"]["status"] == "Match" and match["adaptation_request"] is None, "Stable metadata needs no repair")
no_authority(match["assessment"])

for mode in ("absent", "stale", "future", "wrong-binding", "missing-runtime", "incomplete", "wrong-requirements"):
    candidate = copy.deepcopy(fixture)
    if mode == "absent":
        candidate["baseline"] = None
    elif mode == "stale":
        candidate["observation"]["provenance"]["observed_at_utc"] = (now - dt.timedelta(days=1)).isoformat()
    elif mode == "future":
        candidate["observation"]["provenance"]["observed_at_utc"] = (now + dt.timedelta(hours=1)).isoformat()
    elif mode == "wrong-binding":
        candidate["observation"]["subject"]["binding_id"] = "a-different-document"
    elif mode == "missing-runtime":
        candidate["observation"]["runtime_version"] = "unknown"
    elif mode == "incomplete":
        candidate["observation"]["provenance"]["gap_count"] = 1
    else:
        candidate["requirements"]["revision"] = "changed-by-candidate"
    result = assess(candidate)["value"]
    require(result["assessment"]["status"] == "Unknown", f"{mode} must not qualify")
    no_authority(result["assessment"])

for candidate in ({**fixture, "now": now.isoformat()}, {**fixture, "execute": "PRIVATE_UNTRUSTED_COMMAND"},
                  {**fixture, "requirements": None}):
    refusal = assess(candidate, 2)
    require(refusal["error"]["code"] == "INVALID_PARAMS", "Malformed input was not refused")
    require("PRIVATE_UNTRUSTED_COMMAND" not in json.dumps(refusal), "Refusal echoed input content")
duplicate = json.dumps(fixture).replace('"binding_verified": true', '"binding_verified": false, "binding_verified": true', 1)
require(json.loads(run(["runtime-drift-assess", "--stdin"], duplicate, 2))["error"]["code"] == "INVALID_PARAMS", "Nested duplicate field accepted")
oversized = '{"requirements":"' + ("x" * 262145) + '"}'
require(json.loads(run(["runtime-drift-assess", "--stdin"], oversized, 2))["error"]["code"] == "INVALID_PARAMS", "Unbounded input accepted")

lines = [
    {"jsonrpc": "2.0", "id": "contract", "method": "runtime/drift/contract"},
    {"jsonrpc": "2.0", "id": "assessment", "method": "runtime/drift/assess", "params": fixture},
    {"jsonrpc": "2.0", "id": "bad", "method": "runtime/drift/assess", "params": {**fixture, "activate": True}},
    {"jsonrpc": "2.0", "method": "runtime/drift/assess", "params": fixture},
]
rpc = [json.loads(line) for line in run(["stdio"], "\n".join(json.dumps(line) for line in lines) + "\n").splitlines() if line.strip()]
require(len(rpc) == 3, "JSON-RPC notification must remain silent")
require(rpc[0]["result"] == contract, "CLI/RPC contract differs")
require(rpc[1]["result"] == drift, "CLI/RPC assessment differs for identical metadata")
require(rpc[2]["error"]["data"]["type"] == "INVALID_PARAMS", "RPC mutation-shaped input was not refused")
print(json.dumps({"schema": "suprachat-runtime-drift-machine-qualification/v1", "status": "PASS",
                  "checks": checks, "evidence": "ACTUAL_CLI_AND_STDIO_SYNTHETIC_METADATA",
                  "native_runtime_qualified": False, "model_behavior_qualified": False}))
