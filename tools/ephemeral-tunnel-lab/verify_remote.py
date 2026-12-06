#!/usr/bin/env python3
"""HTTPS remote MCP JSON fixture client. Never prints the URL, token, or payload."""
import argparse
import hashlib
import json
import os
import platform
import secrets
import sys
import time
import urllib.error
import urllib.request

def send(base, token, method, ident, params=None, origin=None):
    message = {"jsonrpc": "2.0", "id": ident, "method": method}
    if params is not None:
        message["params"] = params
    data = json.dumps(message, separators=(",", ":")).encode()
    headers = {
        "Authorization": "Bearer " + token,
        "Content-Type": "application/json",
        "Accept": "application/json",
        "MCP-Protocol-Version": "2025-06-18",
        "User-Agent": "OEC-Disposable-Tunnel-Qualification/0.1",
    }
    if origin:
        headers["Origin"] = origin
    req = urllib.request.Request(base + "/mcp", data=data, headers=headers, method="POST")
    try:
        with urllib.request.urlopen(req, timeout=7) as res:
            return res.status, json.loads(res.read(8192))
    except urllib.error.HTTPError as err:
        try:
            payload = json.loads(err.read(8192))
        except ValueError:
            payload = {}
        return err.code, payload

def require(ok, message):
    if not ok:
        raise RuntimeError(message)

def negatives(base, token):
    status, _ = send(base, "incorrect-token", "tools/list", 71)
    require(status == 401, "remote invalid bearer did not fail closed")
    status, _ = send(base, token, "tools/list", 72, origin="https://untrusted.example.invalid")
    require(status == 403, "remote browser-origin did not fail closed")
    status, obj = send(base, token, "tools/call", 73, {"name": "shell.exec", "arguments": {}})
    require(status == 200 and obj.get("error", {}).get("code") == -32601,
            "unregistered remote tool was not refused")

def run(url, local, token):
    require(url.startswith("https://") and url.endswith(".trycloudflare.com"),
            "refuse non-Quick-Tunnel URL")
    ready, _ = send(local, token, "initialize", 1)
    require(ready == 200, "local fixture failed initialization")
    for i in range(24):
        try:
            status, init = send(url, token, "initialize", 2)
            if status == 200 and init.get("result", {}).get("protocolVersion") == "2025-06-18":
                break
        except (OSError, TimeoutError, ValueError):
            pass
        time.sleep(2)
    else:
        raise RuntimeError("Quick Tunnel public HTTPS request never initialized")
    status, listing = send(url, token, "tools/list", 3)
    names = [x.get("name") for x in listing.get("result", {}).get("tools", [])]
    require(status == 200 and set(names) == {"lab.observe", "lab.digest", "lab.turn.record", "lab.turn.read"},
            "unexpected remote tool catalog")
    status, local_obs = send(local, token, "tools/call", 4, {"name": "lab.observe", "arguments": {}})
    status2, remote_obs = send(url, token, "tools/call", 5, {"name": "lab.observe", "arguments": {}})
    loc = local_obs.get("result", {}).get("structuredContent", {})
    rem = remote_obs.get("result", {}).get("structuredContent", {})
    require(status == 200 and status2 == 200 and loc and loc == rem,
            "HTTPS remote did not reach this same live runner instance")
    require(rem.get("evidence_class") == "DIRECT_RUNNER"
            and rem.get("transport") == "HTTP_JSON_NONSTREAMING",
            "evidence scope overclaimed")
    challenge = secrets.token_hex(16)
    status3, response = send(url, token, "tools/call", 6,
        {"name": "lab.digest", "arguments": {"challenge": challenge}})
    result = response.get("result", {}).get("structuredContent", {})
    expected = hashlib.sha256(challenge.encode()).hexdigest()
    require(status3 == 200 and result.get("sha256") == expected
            and result.get("nonce") == rem.get("nonce")
            and result.get("evidence_class") == "SYNTHETIC_REMOTE_ROUNDTRIP",
            "remote challenge digest mismatch")
    negatives(url, token)
    host_token = os.environ.get("OEC_LAB_HOST_TOKEN", "")
    require(len(host_token) >= 48 and host_token != token, "separate fixture host credential missing")
    def record(turn, event_id, sequence, event, credential=token):
        return send(url, credential, "tools/call", 100 + sequence,
                    {"name":"lab.turn.record","arguments":{
                        "turn":turn,"event_id":event_id,"sequence":sequence,"event":event}})
    def read(turn="A"):
        status, response = send(url, token, "tools/call", 200,
                    {"name":"lab.turn.read","arguments":{"turn":turn}})
        require(status == 200 and "result" in response, "turn read failed")
        return response["result"]["structuredContent"]
    start = read()
    require(start["host_phase"] == "unknown" and not start["awaiting_user"] and start["event_count"] == 0,
            "fresh turn did not begin unknown")
    status, obj = record("A","ui1",1,"ui.input_submitted")
    require(status == 200 and "result" in obj, "UI submit missing")
    status, obj = record("A","ui2",2,"ui.composer_ready")
    require(status == 200 and "result" in obj, "UI-ready missing")
    require(read()["ui_phase"]=="composer_ready" and not read()["awaiting_user"],
            "UI ready fabricated host waiting")
    status, obj = record("A","fakehost",3,"host.awaiting_user")
    require(status == 200 and obj.get("error",{}).get("code") == -32602,
            "client forged host-awaiting transition")
    host_events=["host.input_accepted","host.processing_started",
                 "host.generation_completed","host.reply_delivered","host.awaiting_user"]
    for ix, event in enumerate(host_events,1):
        status, obj = record("A",f"host{ix}",ix,event,host_token)
        require(status == 200 and obj.get("result"), "fixture-host transition rejected")
        if ix == 4:
            require(not obj["result"]["structuredContent"]["awaiting_user"],
                    "host delivered misclassified as awaiting input")
    final=read()
    require(final["awaiting_user"] and final["host_phase"]=="awaiting_user"
            and final["event_count"]==7 and final["host_attestation"]=="NOT_A_REAL_CHATGPT_HOST",
            "final synthetic turn not observable")
    status, duplicate=record("A","ui2",2,"ui.composer_ready")
    require(status == 200 and duplicate.get("result",{}).get("structuredContent",{}).get("disposition")=="DUPLICATE"
            and read()["event_count"]==7, "duplicate changed state")
    status, forged=record("A","host5",3,"ui.composer_ready")
    require(status == 200 and forged.get("error",{}).get("code")==-32602,
            "ID collision not refused")
    status, gap=record("A","ui-gap",5,"ui.composer_ready")
    require(status == 200 and gap.get("error",{}).get("code")==-32602,
            "missing sequence accepted")
    status, leak=send(url, token, "tools/call", 340, {"name":"lab.turn.record","arguments":{
                    "turn":"A","event_id":"private-text","sequence":3,
                    "event":"ui.assistant_first_visible","prompt":"not allowed"}})
    require(status==200 and leak.get("error",{}).get("code")==-32602,
            "extra private event fields accepted")
    require(read("B")["host_phase"]=="unknown" and read("B")["event_count"]==0,
            "second synthetic turn was contaminated")
    status, spoof = record("B","nohost",1,"host.input_accepted",token)
    require(status==200 and spoof.get("error",{}).get("code")==-32602,
            "host token separation failed on second turn")
    return {

      "schema": "oec-ephemeral-tunnel-receipt/v1",
      "evidence_class": "DIRECT_PUBLIC_HTTPS_SYNTHETIC_FIXTURE",
      "runner_os": platform.system().lower(),
      "transport": "quick_tunnel_https_json_no_sse",
      "mcp_initialization": "PASS",
      "tool_discovery": "PASS",
      "live_process_nonce_match": "PASS",
      "challenge_digest_roundtrip": "PASS",
      "unauthorized_401": "PASS",
      "origin_403": "PASS",
      "unknown_tool_refusal": "PASS",
      "synthetic_conversation_lifecycle": "PASS",
      "ui_only_cannot_assert_host": "PASS",
      "independent_fixture_host_role": "PASS",
      "duplicate_and_sequence_refusal": "PASS",
      "cross_turn_isolation": "PASS",
      "secrets_or_endpoints_exported": False,
      "chatgpt_internal_visibility": False,
    }

def main():
    p = argparse.ArgumentParser()
    p.add_argument("--url", required=True)
    p.add_argument("--local", default="http://127.0.0.1:18761")
    p.add_argument("--receipt", required=True)
    args = p.parse_args()
    token = os.environ.get("OEC_LAB_TOKEN", "")
    require(len(token) >= 48, "missing runner-local token")
    result = run(args.url, args.local, token)
    with open(args.receipt, "w", encoding="utf-8") as out:
        json.dump(result, out, indent=2, sort_keys=True)
        out.write("\n")
    print("QUALIFIED_EPHEMERAL_QUICK_TUNNEL_HTTPS_MCP_ONLY auth_negatives=3 secrets=false sse=false")

if __name__ == "__main__":
    try:
        main()
    except Exception:
        print("EPHEMERAL_TUNNEL_QUALIFICATION_FAILED: sanitized; inspect bounded runner-local traces", file=sys.stderr)
        sys.exit(1)
