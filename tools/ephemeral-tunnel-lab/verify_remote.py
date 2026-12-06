#!/usr/bin/env python3
"""HTTPS remote MCP JSON fixture client. Never prints the URL, token, or payload."""
import argparse
import hashlib
import json
import os
import platform
import re
import secrets
import socket
import ssl
import sys
import time
import urllib.error
import urllib.parse
import urllib.request

class NoRedirect(urllib.request.HTTPRedirectHandler):
    # A disposable bearer is still a credential. Never send it to a new URL
    # because a server supplied a Location header.
    def redirect_request(self, req, fp, code, msg, headers, newurl):
        return None

def exact_quick_tunnel(url):
    try:
        p = urllib.parse.urlsplit(url)
        return (p.scheme == "https" and
                bool(re.fullmatch(r"[a-z0-9-]+[.]trycloudflare[.]com", p.netloc)) and
                p.path == "" and not p.query and not p.fragment)
    except ValueError:
        return False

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
        with urllib.request.build_opener(NoRedirect()).open(req, timeout=7) as res:
            payload = json.loads(res.read(8192))
            if not isinstance(payload, dict):
                raise ValueError("non-object response")
            return res.status, payload
    except urllib.error.HTTPError as err:
        try:
            payload = json.loads(err.read(8192))
        except ValueError:
            payload = {}
        return err.code, payload if isinstance(payload, dict) else {}

# Fixed categories only: never retain hostnames, raw reason strings, response
# bodies, exception messages or the bearer in a qualification receipt.
def classify_initialize(status, obj):
    if status == 200:
        result = obj.get("result") if isinstance(obj, dict) else None
        return ("initialized" if isinstance(result, dict) and
                result.get("protocolVersion") == "2025-06-18" and
                obj.get("jsonrpc") == "2.0" and obj.get("id") == 2
                else "rpc_shape_or_version")
    if 300 <= status <= 399:
        return "redirect_refused"
    if status in (401, 403):
        return "auth_refused"
    if status == 429:
        return "rate_limited"
    if status == 404:
        return "not_found"
    if status in (502, 503, 504, 530):
        return "edge_or_origin_unavailable"
    if 500 <= status <= 599:
        return "other_server_error"
    return "unexpected_http_status"

def classify_exception(exc):
    reason = exc.reason if isinstance(exc, urllib.error.URLError) else exc
    if isinstance(reason, ssl.SSLCertVerificationError):
        return "certificate_refused"
    if isinstance(reason, ssl.SSLError):
        return "tls_error"
    if isinstance(reason, socket.gaierror):
        return "dns_error"
    if isinstance(reason, TimeoutError):
        return "timeout"
    if isinstance(reason, ConnectionError):
        return "connection_error"
    if isinstance(reason, ValueError):
        return "invalid_json"
    return "other_io_error"

TRANSIENT = frozenset({"rate_limited", "not_found", "edge_or_origin_unavailable",
    "other_server_error", "dns_error", "timeout", "connection_error", "other_io_error"})

def probe_initialize(url, token, attempts=12, pause=time.sleep, sender=send):
    if not 1 <= attempts <= 12:
        raise ValueError("invalid bounded initialization attempts")
    counts = {}
    for i in range(attempts):
        try:
            status, obj = sender(url, token, "initialize", 2)
            category = classify_initialize(status, obj)
        except (OSError, ValueError) as exc:
            category = classify_exception(exc)
        counts[category] = counts.get(category, 0) + 1
        if category == "initialized" or category not in TRANSIENT:
            break
        if i + 1 < attempts:
            pause(2)
    return {"attempts": sum(counts.values()), "categories": counts,
            "terminal_category": category, "initialized": category == "initialized"}

class InitializationFailure(RuntimeError):
    def __init__(self, observation):
        super().__init__("Quick Tunnel public HTTPS request never initialized")
        self.observation = observation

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

def run(url, local, token, local_only=False):
    if local_only:
        require(local=="http://127.0.0.1:18761" and url==local,
                "refuse foreign local endpoint")
    else:
        require(exact_quick_tunnel(url), "refuse non-Quick-Tunnel URL")
    ready, local_init = send(local, token, "initialize", 1)
    require(ready == 200 and local_init.get("result", {}).get("protocolVersion") == "2025-06-18"
            and local_init.get("jsonrpc") == "2.0" and local_init.get("id") == 1,
            "local fixture failed initialization")
    initialization = probe_initialize(url, token, attempts=1 if local_only else 12)
    if not initialization["initialized"]:
        raise InitializationFailure(initialization)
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
      "evidence_class": ("DIRECT_EPHEMERAL_LOOPBACK_SYNTHETIC_FIXTURE"
                         if local_only else "DIRECT_PUBLIC_HTTPS_SYNTHETIC_FIXTURE"),
      "runner_os": platform.system().lower(),
      "transport": ("ephemeral_loopback_http_json_no_sse"
                    if local_only else "quick_tunnel_https_json_no_sse"),
      "mcp_initialization": "PASS",
      "initialization_observations": initialization,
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
    p.add_argument("--url")
    p.add_argument("--local-only", action="store_true")
    p.add_argument("--local", default="http://127.0.0.1:18761")
    p.add_argument("--receipt", required=True)
    args = p.parse_args()
    token = os.environ.get("OEC_LAB_TOKEN", "")
    require(len(token) >= 48, "missing runner-local token")
    require(bool(args.local_only) != bool(args.url),
            "choose exactly one local-only or remote URL")
    try:
        result = run(args.local if args.local_only else args.url,
                     args.local, token, args.local_only)
    except InitializationFailure as exc:
        # Keep the negative durable even when the real tunnel never initializes.
        with open(args.receipt, "w", encoding="utf-8") as out:
            json.dump({"schema": "oec-ephemeral-tunnel-receipt/v1",
                       "evidence_class": "INITIALIZATION_NOT_QUALIFIED",
                       "mcp_initialization": "FAIL",
                       "initialization_observations": exc.observation,
                       "secrets_or_endpoints_exported": False,
                       "chatgpt_internal_visibility": False}, out, indent=2, sort_keys=True)
            out.write("\n")
        raise
    with open(args.receipt, "w", encoding="utf-8") as out:
        json.dump(result, out, indent=2, sort_keys=True)
        out.write("\n")
    print(("QUALIFIED_EPHEMERAL_LOOPBACK_MCP_ONLY" if args.local_only else
           "QUALIFIED_EPHEMERAL_QUICK_TUNNEL_HTTPS_MCP_ONLY") +
          " auth_negatives=3 secrets=false sse=false")

if __name__ == "__main__":
    try:
        main()
    except Exception as exc:
        # Fixed allowlist of our own source-defined failure descriptions;
        # never print upstream errors, arbitrary payloads, URL or bearer.
        safe = {
            "refuse non-Quick-Tunnel URL", "refuse foreign local endpoint",
            "choose exactly one local-only or remote URL",
            "local fixture failed initialization",
            "Quick Tunnel public HTTPS request never initialized",
            "unexpected remote tool catalog",
            "HTTPS remote did not reach this same live runner instance",
            "evidence scope overclaimed",
            "remote challenge digest mismatch",
            "remote invalid bearer did not fail closed",
            "remote browser-origin did not fail closed",
            "unregistered remote tool was not refused",
            "separate fixture host credential missing",
            "fresh turn did not begin unknown", "UI submit missing",
            "UI-ready missing", "UI ready fabricated host waiting",
            "client forged host-awaiting transition",
            "fixture-host transition rejected",
            "host delivered misclassified as awaiting input",
            "final synthetic turn not observable",
            "duplicate changed state", "ID collision not refused",
            "missing sequence accepted", "extra private event fields accepted",
            "second synthetic turn was contaminated",
            "host token separation failed on second turn",
            "turn read failed",
            "missing runner-local token",
        }
        reason = str(exc) if isinstance(exc, RuntimeError) and str(exc) in safe else "UNCLASSIFIED_" + type(exc).__name__
        print("EPHEMERAL_TUNNEL_QUALIFICATION_FAILED cause_class=" +
              reason.replace(" ", "_"), file=sys.stderr)
        sys.exit(1)
