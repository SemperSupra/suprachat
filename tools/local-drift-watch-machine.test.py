#!/usr/bin/env python3
"""Exercise actual local watch CLI/RPC state without public HTTP or model calls."""
import hashlib
import json
import os
from pathlib import Path
import queue
import signal
import subprocess
import sys
import tempfile
import threading
import xml.etree.ElementTree as ET


command = sys.argv[1:]
if command[:1] == ["--"]:
    command = command[1:]
if not command:
    raise SystemExit("Usage: local-drift-watch-machine.test.py -- <dotnet> <automation.dll>")
checks = 0


def require(condition, message):
    global checks
    if not condition:
        raise AssertionError(message)
    checks += 1


def run(args, data=None, expected=0):
    completed = subprocess.run(command + args, input=data, text=True, encoding="utf-8",
                               capture_output=True, timeout=20)
    require(completed.returncode == expected, f"Unexpected exit for {args[0]}: {completed.returncode}")
    return completed.stdout


def cli(operation, state, *args, expected=0):
    return json.loads(run(["drift-watch-" + operation, "--state-dir", state, *args], expected=expected))


contract = json.loads(run(["drift-watch-contract"]))["value"]
require(isinstance(contract, dict), "Missing machine contract")
repository = Path(__file__).resolve().parents[1]
project_bytes = (repository / "SupraChat/SupraChat.csproj").read_bytes()
project_pins = {item.attrib["Include"].lower(): item.attrib.get("Version")
                for item in ET.fromstring(project_bytes).iter("PackageReference")}
catalog_bytes = (repository / "oracles/codex-capability-catalog-20261001.json").read_bytes()
codex_pin = json.loads(catalog_bytes)["packaged_runtime"]["version"]
require(len(contract["sources"]) == 6, "Supported public sources were lost or broadened")
for source in contract["sources"]:
    require(source["source_uri"].startswith("https://"), "Source is not HTTPS")
    if source["source_id"].startswith("nuget:"):
        require(source["pinned_version"] == project_pins[source["source_id"][6:]],
                "Packaged watch pin differs from the owning project source")
        expected_digest = hashlib.sha256(project_bytes).hexdigest()
    else:
        require(source["source_id"] == "github:openai/codex" and source["pinned_version"] == codex_pin,
                "Native pin differs from the owning capability catalog")
        expected_digest = hashlib.sha256(catalog_bytes).hexdigest()
    require(source["pin_evidence_digest"] == expected_digest, "Pin provenance did not bind exact owning source")
help_names = {item["name"] for item in json.loads(run(["help"]))["commands"]}
for name in ("contract", "status", "configure", "check", "run"):
    require("drift-watch-" + name in help_names, "Watch command undiscoverable")
    description = json.loads(run(["drift-watch-" + name, "--help"]))
    require(description["invoked"] is False, "Help started a watch operation")
methods = json.loads(run(["capabilities"]))["value"]["machine_methods"]
for name in ("contract", "status", "configure", "check"):
    require("drift/watch/" + name in methods, "Watch method undiscoverable")

with tempfile.TemporaryDirectory(prefix="suprachat-watch-machine-") as temporary:
    state = str(Path(temporary) / "watch")
    initial = cli("status", state)["value"]
    require(initial["settings"]["enabled"] is False, "A fresh watch silently enabled itself")
    require(initial["settings"]["cadence_minutes"] == 60, "Unexpected default cadence")
    require(initial["latest_receipt"] is None, "Status fabricated an observation")
    require(initial["is_checking"] is False and initial["is_running_in_this_process"] is False,
            "Status fabricated an active runner")

    configured = cli("configure", state, "--enabled", "true", "--cadence-minutes", "30")["value"]
    require(configured["settings"]["enabled"] and configured["settings"]["cadence_minutes"] == 30,
            "Configuration did not converge")
    require(configured["latest_receipt"] is None and not configured["is_running_in_this_process"],
            "Saving enabled settings claimed execution")
    cadence_only = cli("configure", state, "--cadence-minutes", "45")["value"]
    require(cadence_only["settings"]["enabled"] and cadence_only["settings"]["cadence_minutes"] == 45,
            "Partial settings update lost the enabled field")
    paused = cli("configure", state, "--enabled", "false")["value"]
    require(not paused["settings"]["enabled"] and paused["settings"]["cadence_minutes"] == 45,
            "Pause lost the cadence")
    require(paused["settings"]["pause_epoch"] != cadence_only["settings"]["pause_epoch"],
            "Pause did not fence in-flight checks")

    # Separate processes update disjoint fields. The result must preserve both,
    # even when their read/write windows overlap.
    concurrent = [
        subprocess.Popen(command + ["drift-watch-configure", "--state-dir", state, "--enabled", "false"],
                         stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True, encoding="utf-8"),
        subprocess.Popen(command + ["drift-watch-configure", "--state-dir", state, "--cadence-minutes", "90"],
                         stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True, encoding="utf-8"),
    ]
    for process in concurrent:
        process.communicate(timeout=20)
        require(process.returncode == 0, "Concurrent partial update failed")
    final = cli("status", state)["value"]
    require(not final["settings"]["enabled"] and final["settings"]["cadence_minutes"] == 90,
            "Cross-process settings update lost a field")

    for args in (
        [], ["--enabled", "yes"], ["--enabled", "TRUE"], ["--enabled", "true", "--enabled", "false"],
        ["--cadence-minutes", "0"], ["--cadence-minutes", "14"], ["--cadence-minutes", "1441"],
        ["--cadence-minutes", "1.5"], ["--url", "https://untrusted.invalid"], ["--execute", "PRIVATE_INPUT"],
    ):
        response = cli("configure", state, *args, expected=2)
        require(response["error"]["code"] == "INVALID_PARAMS", "Invalid configuration was accepted")
        require("PRIVATE_INPUT" not in json.dumps(response), "Refusal echoed input content")
    require(json.loads(run(["drift-watch-status", "--state-dir", "relative"], expected=2))["error"]["code"]
            == "INVALID_PARAMS", "Relative state directory was accepted")
    require(json.loads(run(["drift-watch-check", "--enabled", "true"], expected=2))["error"]["code"]
            == "INVALID_PARAMS", "Single check admitted a setting mutation")

    requests = [
        {"jsonrpc": "2.0", "id": "contract", "method": "drift/watch/contract"},
        {"jsonrpc": "2.0", "id": "read", "method": "drift/watch/status", "params": {"state_directory": state}},
        {"jsonrpc": "2.0", "id": "set", "method": "drift/watch/configure",
         "params": {"state_directory": state, "cadence_minutes": 60}},
        {"jsonrpc": "2.0", "id": "wrong-type", "method": "drift/watch/configure",
         "params": {"state_directory": state, "cadence_minutes": "60"}},
        {"jsonrpc": "2.0", "id": "url", "method": "drift/watch/check",
         "params": {"state_directory": state, "url": "PRIVATE_UNTRUSTED_URL"}},
        {"jsonrpc": "2.0", "method": "drift/watch/status", "params": {"state_directory": state}},
    ]
    # Duplicate fields must not exploit last-writer parsing to enable execution.
    raw = [json.dumps(item) for item in requests]
    raw.append('{"jsonrpc":"2.0","id":"duplicate","method":"drift/watch/configure",'
               '"params":{"state_directory":' + json.dumps(state) + ',"enabled":false,"enabled":true}}')
    replies = [json.loads(line) for line in run(["stdio"], "\n".join(raw) + "\n").splitlines() if line.strip()]
    require(len(replies) == 6, "RPC notification returned a response")
    require(replies[0]["result"] == contract, "CLI/RPC contracts differ")
    require(replies[1]["result"]["settings"] == final["settings"], "CLI/RPC settings differ")
    require(replies[2]["result"]["settings"]["enabled"] is False and
            replies[2]["result"]["settings"]["cadence_minutes"] == 60, "RPC partial update lost paused state")
    for reply in replies[3:]:
        require(reply["error"]["code"] == -32602 and reply["error"]["data"]["type"] == "INVALID_PARAMS",
                "RPC accepted mutation-shaped or malformed input")
        require("PRIVATE_UNTRUSTED_URL" not in json.dumps(reply), "RPC refusal leaked untrusted input")

    if os.name != "nt":
        # The real foreground runner remains paused and handles native termination
        # without leaving an owned task or touching an owner profile.
        process = subprocess.Popen(command + ["drift-watch-run", "--state-dir", state],
                                   stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True, encoding="utf-8")
        events = queue.Queue()
        lines = []

        def collect():
            for line in process.stdout:
                lines.append(line)
                if '"STARTING"' in line:
                    events.put("started")

        reader = threading.Thread(target=collect, daemon=True)
        reader.start()
        try:
            require(events.get(timeout=15) == "started", "Foreground runner failed to report startup")
            process.send_signal(signal.SIGTERM)
            process.wait(timeout=15)
            reader.join(timeout=3)
            require(process.returncode == 0 and not reader.is_alive(), "Foreground termination did not settle")
            require('"STOPPED"' in "".join(lines), "Foreground stop receipt missing")
        finally:
            if process.poll() is None:
                process.kill()
                process.wait(timeout=5)
        stopped = cli("status", state)["value"]
        require(stopped["latest_receipt"] is None and stopped["settings"]["enabled"] is False,
                "Paused foreground process observed upstream or reenabled itself")

    settings = Path(state) / "settings.json"
    before_corruption = settings.read_text(encoding="utf-8")
    settings.write_text('{"enabled":true,"cadence_minutes":15}', encoding="utf-8")
    corrupt = cli("status", state)["value"]
    require(corrupt["state"] == "STATE_INVALID" and not corrupt["settings"]["enabled"],
            "Malformed saved intent silently enabled the runner")
    refused = cli("configure", state, "--cadence-minutes", "60", expected=4)
    require(refused["error"]["code"] == "LOCAL_WATCH_UNAVAILABLE", "Invalid state write was falsely confirmed")
    require(settings.read_text(encoding="utf-8") == '{"enabled":true,"cadence_minutes":15}',
            "Partial configuration silently replaced corrupt authority")
    settings.write_text(before_corruption, encoding="utf-8")

print(json.dumps({"schema": "suprachat-local-drift-watch-machine-qualification/v1", "status": "PASS",
                  "checks": checks, "evidence": "ACTUAL_CLI_STDIO_AND_LOCAL_SETTINGS",
                  "public_http_calls": 0, "model_calls": 0, "owner_profile_accessed": False,
                  "native_foreground_termination_tested": os.name != "nt"}))
