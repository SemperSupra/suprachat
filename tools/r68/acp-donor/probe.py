"""Public-safe ACP v1 donor scout. No authentication, prompt or account access."""
import hashlib
import json
import os
from pathlib import Path
import queue
import signal
import subprocess
import sys
import tempfile
import time
import threading

ADAPTER = "2.12.1"
CODEX = "0.172.0"
ROOT = Path.cwd()

def require(condition, code):
    if not condition:
        raise RuntimeError(code)

def validate(message):
    require(isinstance(message,dict) and message.get("jsonrpc") == "2.0", "RPC_VERSION")
    require(type(message.get("id")) is int and message["id"] == 1, "RPC_RESPONSE_ID")
    if "error" in message:
        error = message["error"]
        code = error.get("code") if isinstance(error,dict) else None
        known = {-32700:"PARSE",-32600:"INVALID_REQUEST",-32601:"METHOD_NOT_FOUND",
                 -32602:"INVALID_PARAMS",-32603:"INTERNAL",-32000:"SERVER"}
        raise RuntimeError("RPC_ERROR_"+known.get(code,"OTHER") if type(code) is int else "RPC_ERROR_MALFORMED")
    require("method" not in message, "RPC_UNEXPECTED_METHOD")
    result = message.get("result")
    require(isinstance(result, dict) and type(result.get("protocolVersion")) is int
            and result["protocolVersion"] == 1, "PROTOCOL_MISMATCH")
    caps = result.get("agentCapabilities")
    require(isinstance(caps, dict), "CAPABILITIES_MISSING")
    for k in ("loadSession",):
        require(k not in caps or type(caps[k]) is bool, "CAPABILITY_TYPE")
    mcp = caps.get("mcpCapabilities", {})
    require(isinstance(mcp, dict), "MCP_CAPABILITY_TYPE")
    for k in ("http", "sse"):
        require(k not in mcp or type(mcp[k]) is bool, "MCP_CAPABILITY_TYPE")
    return {"load_session_advertised": caps.get("loadSession", False),
            "mcp_http_advertised": mcp.get("http", False),
            "mcp_sse_advertised": mcp.get("sse", False)}

def self_test():
    valid = {"jsonrpc":"2.0","id":1,"result":{"protocolVersion":1,"agentCapabilities":{}}}
    require(validate(valid)["load_session_advertised"] is False, "ABSENT_CAPABILITY")
    for bad in [
        {"jsonrpc":"2.0","id":2,"result":valid["result"]},
        {"jsonrpc":"2.0","id":1,"result":{"protocolVersion":2,"agentCapabilities":{}}},
        {"jsonrpc":"2.0","id":1,"result":{"protocolVersion":True,"agentCapabilities":{}}},
        {"jsonrpc":"2.0","id":1,"result":{"protocolVersion":1,"agentCapabilities":{"loadSession":"yes"}}},
    ]:
        try:
            validate(bad)
        except RuntimeError:
            continue
        raise RuntimeError("NEGATIVE_ACCEPTED")

def main():
    self_test()
    adapter = ROOT / "node_modules/@agentclientprotocol/codex-acp"
    codex = ROOT / "node_modules/@openai/codex"
    require(json.loads((adapter/"package.json").read_text())["version"] == ADAPTER, "ADAPTER_PIN")
    require(json.loads((codex/"package.json").read_text())["version"] == CODEX, "CODEX_PIN")
    lock_digest = hashlib.sha256((ROOT/"package-lock.json").read_bytes()).hexdigest()
    with tempfile.TemporaryDirectory(prefix="suprachat-acp-") as home:
        env = {"PATH":os.environ["PATH"], "HOME":home, "CODEX_HOME":str(Path(home)/"codex"),
               "XDG_CONFIG_HOME":str(Path(home)/"config"),"XDG_CACHE_HOME":str(Path(home)/"cache"),
               "NO_BROWSER":"1", "LANG":"C.UTF-8"}
        # Codex v0.172.0 utils/home-dir/src/lib.rs explicitly rejects a
        # configured CODEX_HOME if the directory does not already exist.
        # The first two public trials used a missing path. Create only owned
        # disposable directories; do not import any existing profile.
        for variable in ("CODEX_HOME","XDG_CONFIG_HOME","XDG_CACHE_HOME"):
            Path(env[variable]).mkdir(mode=0o700)
        require(Path(env["CODEX_HOME"]).is_dir(), "OWNED_HOME_MISSING")
        # Separate native binary provenance from the ACP negotiation outcome.
        version = subprocess.run(["node",str(codex/"bin/codex.js"),"--version"],cwd=home,env=env,
                                 capture_output=True,timeout=15)
        require(version.returncode == 0, "NATIVE_CODEX_VERSION_EXIT")
        require(version.stdout.strip() == b"codex-cli 0.172.0", "NATIVE_CODEX_VERSION_MISMATCH")
        print("NATIVE_CODEX_VERSION_VERIFIED",flush=True)
        proc = subprocess.Popen(["node",str(adapter/"dist/index.js")],cwd=home,env=env,
                                stdin=subprocess.PIPE,stdout=subprocess.PIPE,stderr=subprocess.DEVNULL,
                                start_new_session=True)
        q = queue.Queue(maxsize=8)
        def reader():
            try:
                for _ in range(16):
                    line = proc.stdout.readline(65537)
                    q.put(line,timeout=1)
                    if not line or len(line)>65536:
                        break
            except Exception:
                pass
        threading.Thread(target=reader,daemon=True).start()
        try:
            message = {"jsonrpc":"2.0","id":1,"method":"initialize","params":{
                "protocolVersion":1,"clientCapabilities":{},
                "clientInfo":{"name":"suprachat-r68-scout","version":"0.1.0"}}}
            proc.stdin.write((json.dumps(message)+"\n").encode()); proc.stdin.flush()
            deadline = time.monotonic()+30
            observed = None
            notification_count = 0
            for _ in range(16):
                response = q.get(timeout=max(.001,deadline-time.monotonic()))
                require(0 < len(response) <= 65536 and response.endswith(b"\n"),"FRAME_LIMIT_OR_EOF")
                frame = json.loads(response)
                require(isinstance(frame,dict),"RPC_OBJECT")
                if "method" in frame and "id" not in frame:
                    require(frame.get("jsonrpc")=="2.0" and isinstance(frame["method"],str)
                            and "result" not in frame and "error" not in frame,"MALFORMED_NOTIFICATION")
                    notification_count += 1
                    continue
                require("method" not in frame,"UNEXPECTED_AGENT_REQUEST")
                observed = validate(frame)
                break
            require(observed is not None,"NO_MATCHING_RESPONSE")
            observed["notifications_before_response"] = notification_count
            proc.stdin.close()
            require(proc.wait(timeout=10) == 0,"EOF_EXIT_NONZERO")
            print(json.dumps({"schema":"suprachat-acp-donor-scout/v1","adapter":ADAPTER,
                  "codex_dependency":CODEX,"lock_sha256":lock_digest,"protocol":1,
                  "initialize":"PASS","clean_eof":True,"capabilities":observed,
                  "native_session_resume":"NOT_TESTED","provider_inference":"NOT_TESTED"}))
        finally:
            if proc.poll() is None:
                os.killpg(proc.pid,signal.SIGKILL)
                proc.wait(timeout=5)

if __name__ == "__main__":
    try:
        main()
    except Exception as e:
        print("ACP_SCOUT_FAIL:"+type(e).__name__+":"+(str(e) if isinstance(e,RuntimeError) else "FIXED_FAILURE"),file=sys.stderr)
        sys.exit(1)
