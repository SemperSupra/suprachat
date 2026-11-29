#!/usr/bin/env python3
"""Credential-free protocol probe for a disposable public CI runner.

Requires the already hash-verified bundled executable. It generates the pinned
schemas and runs only initialize/initialized/EOF: no account read, model call,
thread creation, prompt, tool, credential export or owner-profile mutation.
The normal Codex home must belong to this disposable runner and be writable.
Do not point this qualification at an owner's live account/profile.
"""
import argparse
import hashlib
import json
from pathlib import Path
import queue
import re
import subprocess
import tempfile
import threading
import time


def require(value, code):
    if not value:
        raise RuntimeError(code)


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--executable", required=True)
    parser.add_argument("--expected-version", required=True)
    parser.add_argument("--output", required=True)
    args = parser.parse_args()
    executable = str(Path(args.executable).resolve())
    receipt = {"schema": "suprachat-native-codex-protocol-qualification/v1", "status": "UNQUALIFIED",
               "expected_version": args.expected_version, "account_reads": 0, "model_calls": 0,
               "thread_starts": 0, "credentials_exported": False, "model_behavior_qualified": False}
    process = None
    failure = None
    try:
        require(Path(executable).is_file(), "EXECUTABLE_UNAVAILABLE")
        with open(executable, "rb") as stream:
            receipt["executable_sha256"] = hashlib.file_digest(stream, "sha256").hexdigest()
        version = subprocess.run([executable, "--version"], capture_output=True, text=True, timeout=20)
        require(version.returncode == 0 and version.stdout.strip() == "codex-cli " + args.expected_version, "VERSION_MISMATCH")
        with tempfile.TemporaryDirectory(prefix="suprachat-native-codex-") as temporary:
            root = Path(temporary)
            schemas = root / "schemas"
            generated = subprocess.run([executable, "app-server", "generate-json-schema", "--out", str(schemas)],
                                       capture_output=True, text=True, timeout=30)
            require(generated.returncode == 0, "SCHEMA_GENERATION_FAILED")
            expected = {
                "CommandExecutionRequestApprovalParams.json": {"threadId", "turnId", "itemId", "command", "cwd"},
                "CommandExecutionRequestApprovalResponse.json": {"decision"},
                "FileChangeRequestApprovalParams.json": {"threadId", "turnId", "itemId", "grantRoot"},
                "ToolRequestUserInputResponse.json": {"answers"},
                "v2/ThreadStartParams.json": {"cwd", "approvalPolicy", "sandbox", "model"},
                "v2/TurnStartParams.json": {"threadId", "input"},
                "v2/TurnSteerParams.json": {"threadId", "expectedTurnId", "input"},
            }
            receipt["schema_sha256"] = {}
            for name, fields in expected.items():
                data = (schemas / name).read_bytes()
                schema = json.loads(data)
                require(fields <= schema.get("properties", {}).keys(), "NATIVE_SCHEMA_INCOMPATIBLE")
                receipt["schema_sha256"][name] = hashlib.sha256(data).hexdigest()
            approval = json.loads((schemas / "CommandExecutionRequestApprovalResponse.json").read_text())
            choices = approval["definitions"]["CommandExecutionApprovalDecision"]["oneOf"]
            scalar_decisions = {item for choice in choices for item in choice.get("enum", [])}
            require({"accept", "decline", "cancel"} <= scalar_decisions, "NATIVE_APPROVAL_DECISION_MISMATCH")

            # These are documented runtime-local paths, not changes to HOME,
            # CODEX_HOME, the user's config, authentication or permission policy.
            arguments = [executable, "app-server", "--listen", "stdio://",
                         "-c", "sqlite_home=" + json.dumps(str(root)),
                         "-c", "log_dir=" + json.dumps(str(root))]
            process = subprocess.Popen(arguments, cwd=root, stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                                       stderr=subprocess.DEVNULL, text=True, encoding="utf-8")
            responses = queue.Queue(maxsize=16)

            def read_lines():
                try:
                    while True:
                        line = process.stdout.readline(1048577)
                        if not line:
                            responses.put_nowait(("EOF", None))
                            break
                        if len(line) > 1048576:
                            responses.put_nowait(("OVERSIZED", None))
                            break
                        responses.put_nowait(("LINE", line))
                except (OSError, queue.Full):
                    try:
                        responses.put_nowait(("READER_FAILED", None))
                    except queue.Full:
                        pass

            reader = threading.Thread(target=read_lines, daemon=True)
            reader.start()
            process.stdin.write(json.dumps({"id": "native-initialize", "method": "initialize", "params": {
                "clientInfo": {"name": "suprachat_protocol_probe", "version": "1.0.0"},
                "capabilities": {"experimentalApi": True}}}) + "\n")
            process.stdin.flush()
            deadline = time.monotonic() + 20
            initialized = None
            while initialized is None:
                kind, line = responses.get(timeout=max(0.01, deadline - time.monotonic()))
                require(kind == "LINE", "NATIVE_INITIALIZE_" + kind)
                response = json.loads(line)
                if response.get("id") == "native-initialize":
                    require(isinstance(response.get("result"), dict), "NATIVE_INITIALIZE_REFUSED")
                    initialized = response["result"]
                else:
                    require("id" not in response and isinstance(response.get("method"), str), "UNEXPECTED_NATIVE_REQUEST")
            user_agent = initialized.get("userAgent", "")
            match = re.match(r"^[A-Za-z0-9_.-]+/([0-9]+\.[0-9]+\.[0-9]+)(?:$|[ (;])", user_agent)
            require(match is not None and match.group(1) == args.expected_version, "INITIALIZE_VERSION_MISMATCH")
            receipt["observed_runtime_version"] = match.group(1)
            receipt["initialize_reply_fields"] = sorted(initialized.keys())
            process.stdin.write('{"method":"initialized"}\n')
            process.stdin.flush()
            process.stdin.close()
            process.wait(timeout=15)
            require(process.returncode == 0, "NATIVE_EOF_SHUTDOWN_FAILED")
            reader.join(timeout=2)
            require(not reader.is_alive(), "NATIVE_READER_DID_NOT_CLOSE")
            receipt.update(status="PASS", exit_code=0, evidence="ACTUAL_PINNED_PROCESS_INITIALIZE_SCHEMA_AND_EOF")
    except Exception as error:
        failure = str(error) if isinstance(error, RuntimeError) else type(error).__name__
        receipt["failure_code"] = failure
    finally:
        if process is not None and process.poll() is None:
            process.kill()
            process.wait(timeout=5)
        target = Path(args.output)
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_text(json.dumps(receipt, indent=2) + "\n", encoding="utf-8")
        print(json.dumps(receipt))
    return 1 if failure else 0


if __name__ == "__main__":
    raise SystemExit(main())
