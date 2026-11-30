"""Read-only exact-source comparison, not a native accessibility oracle."""
import hashlib
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile


def require(condition, category):
    if not condition:
        raise RuntimeError(category)


def observe(dll, expected):
    with tempfile.TemporaryDirectory(prefix="suprachat-accessibility-") as d:
        home = Path(d)
        env = {k: os.environ[k] for k in ("PATH", "DOTNET_ROOT", "DOTNET_ROOT_X64") if k in os.environ}
        env.update(HOME=d, XDG_DATA_HOME=str(home / "data"),
                   XDG_CONFIG_HOME=str(home / "config"), XDG_CACHE_HOME=str(home / "cache"),
                   DOTNET_CLI_HOME=d, DOTNET_NOLOGO="1", DOTNET_CLI_TELEMETRY_OPTOUT="1",
                   LANG="C.UTF-8")
        def run(args, data=None):
            result = subprocess.run(["dotnet", str(dll), *args], input=data,
                                    text=True, encoding="utf-8", capture_output=True,
                                    cwd=d, env=env, timeout=30)
            require(result.returncode == 0, "ACCESSIBILITY_PROCESS_FAILED")
            return result.stdout
        envelope = json.loads(run(["accessibility"]))
        require(envelope.get("ok") is True, "CLI_ACCESSIBILITY_NOT_OK")
        cli = envelope["value"]
        requests = [
            {"jsonrpc": "2.0", "id": "en", "method": "accessibility/read"},
            {"jsonrpc": "2.0", "method": "accessibility/read"},
            {"jsonrpc": "2.0", "id": "ภาษาไทย-Ä", "method": "accessibility/read"},
        ]
        responses = [json.loads(line) for line in run(
            ["stdio"], "\n".join(json.dumps(x, ensure_ascii=False) for x in requests) + "\n"
        ).splitlines() if line.strip()]
        # Preserve the pinned legacy noncompliance as a negative control.
        # Candidate still must suppress the notification; unexpected extras fail both arms.
        expected_ids = ["en", None, "ภาษาไทย-Ä"] if expected == "legacy" else ["en", "ภาษาไทย-Ä"]
        require(len(responses) == len(expected_ids), "NOTIFICATION_OR_RESPONSE_CARDINALITY_" + expected.upper())
        require([r.get("id") for r in responses] == expected_ids, "RESPONSE_ID_BINDING_" + expected.upper())
        for response in responses:
            require(response.get("jsonrpc") == "2.0" and "error" not in response,
                    "RPC_ACCESSIBILITY_NOT_OK")
            require(response.get("result") == cli, "CLI_RPC_DESCRIPTOR_MISMATCH")
        require(cli["schema"] == "suprachat-accessibility/v1", "SCHEMA_MISMATCH")
        require(cli["platform"] == "linux", "PLATFORM_MISMATCH")
        require(cli["automation"]["screen_scraping_required"] is False
                and cli["agent"]["screen_scraping_required"] is False,
                "SCRAPING_REQUIRED")
        require(cli["agent"]["human_consent_boundaries_preserved"] is True,
                "CONSENT_DECLARATION_MISSING")
        q = cli["qualification"]
        status = q.get("status")
        verified = q.get("native_assistive_technology_verified")
        shortcuts = cli["human"]["shortcuts"]
        conflict = "Control+L" in shortcuts
        if expected == "legacy":
            require("status" not in q and "native_assistive_technology_verified" not in q
                    and conflict, "BASELINE_CHANGED_RECONCILE")
        else:
            require(status == "DECLARED_NOT_NATIVE_VERIFIED" and verified is False,
                    "UNTRUTHFUL_OR_MISSING_QUALIFICATION")
            require(not conflict and "F6" in shortcuts and "Shift+F6" in shortcuts,
                    "CANDIDATE_SHORTCUT_CONTRACT")
            require(bool(q.get("required_evidence")) and bool(q.get("limitations")),
                    "CANDIDATE_EVIDENCE_BOUNDARY")
        return {
            "scope": expected, "cli_rpc_equal": True,
            "notification_silent": len(responses) == len(requests) - 1,
            "response_count": len(responses),
            "notification_response_count": sum(r.get("id") is None for r in responses),
            "notification_disposition": "LEGACY_UNEXPECTED_REPLY" if expected == "legacy" else "SILENT",
            "unicode_id_roundtrip": True, "qualification_status": status or "ABSENT",
            "native_assistive_technology_verified": verified,
            "browser_shortcut_conflict_declared": conflict,
            "descriptor_sha256": hashlib.sha256(json.dumps(
                cli, sort_keys=True, separators=(",", ":"), ensure_ascii=False
            ).encode()).hexdigest(),
        }


if __name__ == "__main__":
    require(len(sys.argv) == 3, "EXPECTED_TWO_BUILT_DLLS")
    baseline = observe(Path(sys.argv[1]).resolve(strict=True), "legacy")
    candidate = observe(Path(sys.argv[2]).resolve(strict=True), "candidate")
    print(json.dumps({"schema": "suprachat-r75-accessibility-comparison/v1",
                      "baseline": baseline, "candidate": candidate,
                      "native_at": "NOT_RUN", "result": "PASS_COMPARISON_ONLY"},
                     ensure_ascii=True, sort_keys=True))
