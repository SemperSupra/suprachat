#!/usr/bin/env python3
"""Exercise the real CLI/stdio contract without credentials or network calls.

Build SupraChat.Automation first, then run:
  python3 tools/audience-dx/verify.py -- dotnet /absolute/path/SupraChat.Automation.dll

Preference writes run only on Linux, where XDG_DATA_HOME isolates application
state. Other platforms still run help, discovery and JSON-RPC envelope checks.
"""

import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile


def require(condition, message):
    if not condition:
        raise AssertionError(message)


command = sys.argv[1:]
if command and command[0] == "--":
    command = command[1:]
if not command:
    raise SystemExit("Usage: verify.py -- <automation executable> [executable arguments]")

checks = 0
skipped = []

with tempfile.TemporaryDirectory(prefix="suprachat-audience-dx-") as temporary:
    environment = os.environ.copy()
    state_directory = Path(temporary) / "state"
    state_directory.mkdir()
    environment["XDG_DATA_HOME"] = str(state_directory)

    def run(arguments, input_text=None):
        return subprocess.run(
            command + arguments,
            input=input_text,
            capture_output=True,
            text=True,
            encoding="utf-8",
            env=environment,
            cwd=temporary,
            timeout=30,
            check=False,
        )

    def cli(arguments, exit_code=0):
        global checks
        result = run(arguments)
        require(result.returncode == exit_code,
                f"{arguments[0]} returned {result.returncode}; expected {exit_code}: {result.stderr}")
        payload = json.loads(result.stdout)
        checks += 1
        return payload

    def rpc(lines):
        result = run(["stdio"], "\n".join(
            line if isinstance(line, str) else json.dumps(line, ensure_ascii=False)
            for line in lines
        ) + "\n")
        require(result.returncode == 0, f"stdio failed: {result.stderr}")
        return [json.loads(line) for line in result.stdout.splitlines() if line.strip()]

    general_help = cli(["--help"])
    require(any(item["name"] == "accessibility-set" for item in general_help["commands"]),
            "General help lost preference discovery")
    for arguments in (["help", "accessibility-set"], ["accessibility-set", "--help"],
                      ["auth-login", "--help"], ["remote-enable", "--help"]):
        help_result = cli(arguments)
        require(help_result["invoked"] is False, "Help must not invoke a command")
        require("command" in help_result, "Focused help must describe the command")
    require(cli(["unknown-command", "--help"], 2)["error"]["code"] == "USAGE",
            "Unknown help target must return a usage error")

    capability = cli(["capabilities"])["value"]
    require(capability["protocol"]["notification_responses"] is False,
            "Protocol discovery must describe notification silence")
    require("accessibility/preferences/write" in capability["machine_methods"],
            "Preference writes must remain discoverable")
    accessibility = cli(["accessibility"])["value"]
    qualification = accessibility["qualification"]
    require(qualification["status"] == "DECLARED_NOT_NATIVE_VERIFIED",
            "Source declarations must not claim native AT verification")
    require(qualification["native_assistive_technology_verified"] is False,
            "Native AT acceptance needs separate runtime evidence")
    require(not any(shortcut.endswith("+L") for shortcut in accessibility["human"]["shortcuts"]),
            "Removed browser-conflicting shortcut must not remain in discovery")

    # Own the settings fixture; discovery must not execute its command, disclose
    # its launch values, or silently describe a live shell/browser attachment.
    fixture_settings = Path(temporary) / "terminal-settings.json"
    fixture_secret = "SYNTHETIC_LAUNCH_VALUE_MUST_NOT_BE_EXPORTED"
    fixture_settings.write_text(json.dumps({"profiles": {"list": [{
        "name": "Synthetic launch profile",
        "commandline": "cmd.exe /k echo " + fixture_secret,
        "environment": {"SUPRACHAT_SYNTHETIC_PROFILE_VALUE": fixture_secret},
    }]}}), encoding="utf-8")
    profile_result = cli(["terminal-profiles", "--settings", str(fixture_settings)])["value"]
    require(profile_result["schema"] == "suprachat-terminal-profiles/v1"
            and profile_result["launches_processes"] is False
            and profile_result["windows_terminal_settings_modified"] is False,
            "Profile discovery overclaimed execution or modified the source")
    require(fixture_secret not in json.dumps(profile_result), "Profile discovery disclosed launch arguments/environment")
    for arguments in (["--settings"], ["--settings", "relative.json"], ["--unknown", "x"],
                      ["--settings", str(fixture_settings), "--settings", str(fixture_settings)]):
        require(cli(["terminal-profiles", *arguments], 2)["error"]["code"] == "INVALID_PARAMS",
                "Profile discovery must reject malformed parameters")
    configured = cli(["browser-configuration"])["value"]
    require(configured["running_gui_inspected"] is False
            and configured["embedded_chatgpt"]["production_dom_tracker_connected"] is False
            and configured["separate_automation_browser"]["embedded_chatgpt_attachment"] is False,
            "Browser configuration confused distinct browser surfaces or claimed live observation")
    require(cli(["browser-configuration", "--unexpected"], 2)["error"]["code"] == "INVALID_PARAMS",
            "Browser configuration must reject arguments")
    require(all(not item["active"] for item in cli(["browser-sensors"])["value"]),
            "Disconnected browser sensors claimed activity")
    require(all(not item["enabled"] for item in cli(["browser-actuators"])["value"]),
            "Disconnected browser actuators claimed availability")
    observation = cli(["browser-sensor-observe", "--id", "page-metadata"])["value"]
    require(observation["completeness"] == "NOT_CONNECTED" and observation["data"]["live_observation"] is False,
            "Default sensor fabricated a live page observation")
    actuation = cli(["browser-actuator-execute", "--id", "page-navigation", "--lease", "synthetic-untrusted",
                     "--url", "https://chatgpt.com/"])["value"]
    require(actuation["success"] is False and actuation["effect_verified"] is False
            and actuation["outcome"] == "REFUSED_ADAPTER_NOT_CONNECTED",
            "An arbitrary lease string fabricated browser action success")
    new_reads = rpc([
        {"jsonrpc": "2.0", "id": "profiles", "method": "terminal/profiles/list", "params": {"settings_path": str(fixture_settings)}},
        {"jsonrpc": "2.0", "id": "browser", "method": "browser/configuration/read"},
        {"jsonrpc": "2.0", "id": "bad-profile", "method": "terminal/profiles/list", "params": {"settings_path": 4}},
        {"jsonrpc": "2.0", "id": "bad-browser", "method": "browser/configuration/read", "params": {"enable": True}},
        '{"jsonrpc":"2.0","id":"duplicate","method":"terminal/profiles/list","params":{"settings_path":"a","settings_path":"b"}}',
    ])
    def stable_profile(value):
        value = json.loads(json.dumps(value))
        if isinstance(value.get("runtime"), dict):
            value["runtime"].pop("observed_at", None)
        return value
    require(stable_profile(new_reads[0]["result"]) == stable_profile(profile_result) and new_reads[1]["result"] == configured,
            "CLI/agent configuration parity diverged")
    for invalid in new_reads[2:]:
        require(invalid["error"]["code"] == -32602, "New read method accepted invalid parameters")
    checks += len(new_reads)

    runtime = cli(["terminal-runtime"])["value"]
    require(runtime["schema"] == "suprachat-terminal-runtime/v1" and "available" in runtime,
            "Runtime discovery did not report actual host availability")
    require(cli(["terminal-runtime", "--unknown"], 2)["error"]["code"] == "INVALID_PARAMS",
            "Runtime read accepted an unexpected switch")
    marker = Path(temporary) / "planning-must-not-execute"
    launch = {"executable": sys.executable, "arguments": ["-c", f"open({str(marker)!r}, 'w').close()", fixture_secret],
              "directory": temporary, "environment": {"SUPRACHAT_SYNTHETIC_PLAN": fixture_secret}}
    plan = cli(["terminal-plan", "--params", json.dumps(launch)])["value"]
    require(plan["schema"] == "suprachat-terminal-launch-plan/v1" and plan["launches_processes"] is False
            and plan["execution_verified"] is False and not marker.exists(), "A read-only launch plan executed its program")
    require(fixture_secret not in json.dumps(plan) and str(marker) not in json.dumps(plan),
            "Launch planning exported arguments or environment values")
    invalid_plans = ["{}", '{"executable":"a","executable":"b"}',
                     json.dumps({"executable": sys.executable, "arguments": "not-an-array"}),
                     json.dumps({"executable": sys.executable, "environment": {"A": 4}}),
                     json.dumps({"executable": sys.executable, "unexpected": True}),
                     json.dumps({"executable": sys.executable, "profile_id": "ambiguous"})]
    for invalid in invalid_plans:
        require(cli(["terminal-plan", "--params", invalid], 2)["error"]["code"] == "INVALID_PARAMS",
                "Launch plan admitted an ambiguous recipe")
    require(cli(["terminal-open-elevated", "--params", json.dumps({"executable": sys.executable, "elevated": True})], 2)
            ["error"]["code"] == "CONFIRMATION_REQUIRED", "External elevation lacked explicit confirmation")
    require(cli(["browser-dom-snapshot", "--params", '{"url":"https://example.com"}'], 2)
            ["error"]["code"] == "INVALID_PARAMS", "A DOM fixture scope silently admitted an unrelated origin")
    integration_rpc = rpc([
        {"jsonrpc": "2.0", "id": "runtime-ภาษาไทย-😀", "method": "terminal/runtime/read"},
        {"jsonrpc": "2.0", "id": "plan", "method": "terminal/launch/plan", "params": launch},
        {"jsonrpc": "2.0", "id": "bad-runtime", "method": "terminal/runtime/read", "params": {"unexpected": True}},
        {"jsonrpc": "2.0", "id": "bad-plan", "method": "terminal/launch/plan", "params": {"executable": sys.executable, "arguments": [4]}},
        {"jsonrpc": "2.0", "id": "no-elevation-consent", "method": "terminal/elevation/open", "params": {"executable": sys.executable, "elevated": True}},
        {"jsonrpc": "2.0", "id": "no-dom-consent", "method": "browser/dom/stage", "params": {"text": "inert fixture"}},
        {"jsonrpc": "2.0", "id": "no-browser", "method": "browser/dom/read"},
    ])
    require(integration_rpc[0]["id"] == "runtime-ภาษาไทย-😀", "JSON-RPC stdin did not decode literal UTF-8 independently of the OS console code page")
    require(integration_rpc[0]["result"]["backend"] == runtime["backend"]
            and integration_rpc[1]["result"]["launches_processes"] is False and not marker.exists(),
            "Agent launch planning diverged or executed a process")
    require(fixture_secret not in json.dumps(integration_rpc), "Agent planning disclosed launch values")
    for rejected in integration_rpc[2:]:
        require("error" in rejected and "result" not in rejected, "Disconnected or unconfirmed operation claimed success")
    checks += len(integration_rpc)

    messages = [
        "{broken",
        [],
        None,
        {"id": 1, "method": "capabilities/read"},
        {"jsonrpc": "1.0", "id": 2, "method": "capabilities/read"},
        {"jsonrpc": "2.0", "id": 3, "method": 1},
        {"jsonrpc": "2.0", "id": True, "method": "capabilities/read"},
        '{"jsonrpc":"2.0","id":1,"id":2,"method":"capabilities/read"}',
        {"jsonrpc": "2.0", "id": "array-params", "method": "capabilities/read", "params": []},
        {"jsonrpc": "2.0", "id": "null-params", "method": "capabilities/read", "params": None},
        {"jsonrpc": "2.0", "id": "unknown", "method": "does/not/exist"},
        {"jsonrpc": "2.0", "method": "accessibility/read"},
        {"jsonrpc": "2.0", "method": "does/not/exist"},
        {"jsonrpc": "2.0", "method": "capabilities/read", "params": False},
        {"jsonrpc": "2.0", "id": None, "method": "accessibility/read"},
        {"jsonrpc": "2.0", "id": "ภาษาไทย-Ä", "method": "capabilities/read", "params": {}},
    ]
    responses = rpc(messages)
    expected_errors = [
        (None, -32700, "PARSE_ERROR"),
        *[(None, -32600, "INVALID_REQUEST")] * 7,
        ("array-params", -32602, "INVALID_PARAMS"),
        ("null-params", -32602, "INVALID_PARAMS"),
        ("unknown", -32601, "METHOD_NOT_FOUND"),
    ]
    require(len(responses) == len(expected_errors) + 2,
            "Notifications emitted responses or requests lost their responses")
    for response, (identifier, code, error_type) in zip(responses, expected_errors):
        require(response["jsonrpc"] == "2.0" and response["id"] == identifier,
                "Malformed request response has an incorrect ID/version")
        require(response["error"]["code"] == code and response["error"]["data"]["type"] == error_type,
                f"Incorrect protocol error: {response}")
        require("result" not in response, "Error response also contained a result")
        checks += 1
    require(responses[-2]["id"] is None and "result" in responses[-2],
            "An explicit null ID must receive a response")
    require(responses[-1]["id"] == "ภาษาไทย-Ä" and "result" in responses[-1],
            "String request IDs must round-trip as Unicode")
    checks += 2

    if sys.platform.startswith("linux"):
        defaults = cli(["accessibility-preferences"])["value"]
        require(defaults["companion_shortcut"] is False and defaults["companion_shortcut_supported"] is False,
                "Companion hotkey must default off and describe its Windows-only effect")
        for arguments in (
            ["--scale", "NaN"], ["--scale", "Infinity"], ["--scale", "1e999"],
            ["--scale", "0.7"], ["--scale", "2.1"], ["--scale", ""],
            ["--reduced-motion", "sometimes"], ["--appearance", "Neon"],
            ["--appearance", "--help"],
            ["--companion-shortcut", "sometimes"],
        ):
            result = cli(["accessibility-set", *arguments], 2)
            require(result["error"]["code"] == "INVALID_PARAMS", "Invalid preference must be a typed parameter error")
        for arguments in (["--scale"], ["--unknown", "value"], ["--scale", "1", "--scale", "2"]):
            require(cli(["accessibility-set", *arguments], 2)["error"]["code"] == "USAGE",
                    "Malformed preference options must be a usage error")

        saved = cli(["accessibility-set", "--scale", "1.6", "--appearance", "dArK",
                     "--companion-shortcut", "true"])["value"]
        require(saved["appearance"] == "Dark" and saved["interface_scale"] == 1.6,
                "Preference values must round-trip through the CLI")
        require(saved["companion_shortcut"] is True and saved["companion_shortcut_supported"] is False,
                "Saved companion preference must not imply registration on a non-Windows host")
        require(saved["application"] == "saved_for_next_window_start" and saved["gui_state_inspected"] is False,
                "Saving preferences must not claim to control a running GUI")
        cli(["accessibility-set", "--reduced-motion", "true"])
        preferences = cli(["accessibility-preferences"])["value"]
        require(preferences["appearance"] == "Dark" and preferences["interface_scale"] == 1.6
                and preferences["companion_shortcut"] is True,
                "Partial preference writes must preserve omitted values")

        invalid_parameters = [
            {"interface_scale": 0.1}, {"interface_scale": "1.5"},
            {"appearance": "Neon"}, {"appearance": 3},
            {"reduced_motion": "false"}, {"unknown_preference": True},
            {"companion_shortcut": "false"},
        ]
        preference_responses = rpc([
            {"jsonrpc": "2.0", "id": index, "method": "accessibility/preferences/write", "params": parameters}
            for index, parameters in enumerate(invalid_parameters)
        ] + [
            '{"jsonrpc":"2.0","id":"infinity","method":"accessibility/preferences/write","params":{"interface_scale":1e999}}',
            {"jsonrpc": "2.0", "id": "save", "method": "accessibility/preferences/write", "params": {"appearance": "light"}},
            {"jsonrpc": "2.0", "id": "read", "method": "accessibility/preferences/read"},
            {"jsonrpc": "2.0", "id": "disable-companion", "method": "accessibility/preferences/write", "params": {"companion_shortcut": False}},
            {"jsonrpc": "2.0", "id": "final-read", "method": "accessibility/preferences/read"},
        ])
        for response in preference_responses[:-4]:
            require(response["error"]["code"] == -32602 and response["error"]["data"]["type"] == "INVALID_PARAMS",
                    "RPC preference validation must preserve the standard and application error classes")
            checks += 1
        require(preference_responses[-4]["result"]["application"] == "saved_for_next_window_start",
                "RPC preference receipt overclaimed live application")
        final_preferences = preference_responses[-3]["result"]
        require(final_preferences["appearance"] == "Light" and final_preferences["interface_scale"] == 1.6
                and final_preferences["reduced_motion"] is True and final_preferences["companion_shortcut"] is True,
                "RPC partial write did not preserve saved preferences")
        require(preference_responses[-2]["result"]["companion_shortcut"] is False
                and preference_responses[-2]["result"]["application"] == "saved_for_next_window_start",
                "RPC companion write must accurately report saved state")
        require(preference_responses[-1]["result"]["companion_shortcut"] is False
                and preference_responses[-1]["result"]["interface_scale"] == 1.6,
                "RPC companion change must persist without resetting other preferences")
        require((Path(temporary) / "state" / "SemperSupra" / "SupraChat" / "accessibility-preferences.json").is_file(),
                "Preference writes were not isolated in the test state directory")
        checks += 5
    else:
        skipped.append("Preference mutations require Linux XDG_DATA_HOME isolation or a disposable OS user profile.")

print(json.dumps({"status": "passed", "checks": checks, "skipped": skipped,
                  "scope": "CLI and JSON-RPC behavior; no native assistive-technology acceptance"}, indent=2))
