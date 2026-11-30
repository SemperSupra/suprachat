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
import threading

ADAPTER = "2.12.1"
CODEX = "0.172.0"
ROOT = Path.cwd()

def require(condition, code):
    if not condition:
        raise RuntimeError(code)

def validate(message):
    require(message.get("jsonrpc") == "2.0" and type(message.get("id")) is int
            and message["id"] == 1 and "error" not in message, "RPC_ENVELOPE")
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
        proc = subprocess.Popen(["node",str(adapter/"dist/index.js")],cwd=home,env=env,
                                stdin=subprocess.PIPE,stdout=subprocess.PIPE,stderr=subprocess.DEVNULL,
                                start_new_session=True)
        q = queue.Queue(maxsize=8)
        def reader():
            try:
                q.put(proc.stdout.readline(65537),timeout=1)
            except Exception:
                pass
        threading.Thread(target=reader,daemon=True).start()
        try:
            message = {"jsonrpc":"2.0","id":1,"method":"initialize","params":{
                "protocolVersion":1,"clientCapabilities":{},
                "clientInfo":{"name":"suprachat-r68-scout","version":"0.1.0"}}}
            proc.stdin.write((json.dumps(message)+"\n").encode()); proc.stdin.flush()
            response = q.get(timeout=30)
            require(0 < len(response) <= 65536 and response.endswith(b"\n"),"FRAME_LIMIT_OR_EOF")
            observed = validate(json.loads(response))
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
