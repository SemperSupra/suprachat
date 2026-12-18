#!/usr/bin/env python3
"""Compare equal current denial receipts across distinct owned synthetic effect histories."""
import concurrent.futures
import hashlib
import json
import pathlib
import select
import signal
import socket
import subprocess
import sys
import tempfile
import time
import urllib.request

fixture, donor, output = map(pathlib.Path, sys.argv[1:])
fixture, donor, output = fixture.resolve(), donor.resolve(), output.resolve()
args = {"op":"op1","value":"one","generation":1,"incarnation":"resource1",
        "principal":"alpha","context":"context-a2"}
initial = {"allowed":True,"generation":1,"incarnation":"resource1"}

def canonical(value):
    return json.dumps(value, sort_keys=True, separators=(",",":")).encode()

def need(value, category):
    if not value:
        raise AssertionError(category)

def http(port, path, body):
    # Owned loopback only; disable inherited proxy settings.
    opener = urllib.request.build_opener(urllib.request.ProxyHandler({}))
    request = urllib.request.Request(f"http://127.0.0.1:{port}/{path}",
        data=canonical(body), headers={"Content-Type":"application/json"})
    with opener.open(request, timeout=8) as response:
        return response.status, json.load(response)

def call(port, arguments):
    return http(port,"mcp",{"jsonrpc":"2.0","id":1,"method":"tools/call",
        "params":{"name":"echo","arguments":arguments}})

def parsed(reply):
    status, body = reply
    need(status == 200 and body.get("id") == 1, "invalid_mcp_envelope")
    result = body["result"]
    payload = json.loads(result["content"][0]["text"])
    need(type(payload["ok"]) is bool and result["isError"] is (not payload["ok"])
         and payload["context"] == "writectx", "invalid_result")
    return payload

def child(directory, phase):
    with socket.socket() as sock:
        sock.bind(("127.0.0.1",0))
        port = sock.getsockname()[1]
    process = subprocess.Popen([sys.executable,str(fixture),"--donor",str(donor),
        "--directory",str(directory),"--mode","restored","--port",str(port),
        "--crash",phase],stdout=subprocess.PIPE,stderr=subprocess.DEVNULL,text=True)
    try:
        need(bool(select.select([process.stdout],[],[],8)[0]),"readiness_timeout")
        ready = json.loads(process.stdout.readline())
        need(ready.get("ready") is True and ready.get("pid") == process.pid,"readiness_identity")
        return process,port
    except Exception:
        stop(process)
        raise

def stop(process):
    if process.poll() is None:
        process.kill()
    code = process.wait(timeout=8)
    process.stdout.close()
    return code

def lost_reply(port):
    try:
        call(port,args)
        return "unexpected_reply"
    except (OSError,ValueError) as error:
        return type(error).__name__

def inventory(directory):
    target = directory/"effects"/"op1.json"
    if not target.exists():
        return {"published":False,"sha256":None,"exact_binding":False}
    raw = target.read_bytes()
    need(raw == canonical(args),"unexpected_effect_binding")
    return {"published":True,"sha256":hashlib.sha256(raw).hexdigest(),"exact_binding":True}

def run(root,phase):
    directory = root/phase
    directory.mkdir()
    (directory/"effects").mkdir()
    (directory/"state.json").write_bytes(canonical(initial))
    proc, port = child(directory,phase)
    try:
        with concurrent.futures.ThreadPoolExecutor(max_workers=1) as pool:
            future = pool.submit(lost_reply,port)
            deadline = time.monotonic()+7
            marker = directory/"crash-barrier.json"
            while time.monotonic()<deadline:
                if marker.exists():
                    status = pathlib.Path(f"/proc/{proc.pid}/status").read_text()
                    if any(line.startswith("State:") and "\tT" in line for line in status.splitlines()):
                        break
                need(proc.poll() is None,"early_exit")
                time.sleep(.02)
            else:
                raise AssertionError("crash_barrier_timeout")
            bound = json.loads(marker.read_text())
            need(bound == {"phase":phase,"op":"op1","pid":proc.pid},"barrier_identity")
            effect_at_cut = inventory(directory)
            need(effect_at_cut["published"] is (phase=="after-link"),"cut_effect")
            code = stop(proc)
            need(code == -signal.SIGKILL,"process_exit")
            reply = future.result(timeout=9)
            need(reply not in ("unexpected_reply","HTTPError"),"lost_response")
    finally:
        if proc.poll() is None:
            stop(proc)
    proc,port = child(directory,"none")
    try:
        status,revoked = http(port,"control",{"action":"revoke"})
        need(status==200 and revoked.get("state")=={"allowed":False,"generation":2,"incarnation":"resource1"},"owner_revocation")
    finally:
        stop(proc)
    proc,port = child(directory,"none")
    try:
        need(json.loads((directory/"state.json").read_text())=={"allowed":False,"generation":2,"incarnation":"resource1"},"restored_authority")
        denial = parsed(call(port,args))
        need(denial=={"ok":False,"outcome":"REVOKED","context":"writectx"},"expected_revoked")
        after_denial = inventory(directory)
        need(after_denial == effect_at_cut,"denial_changed_effect")
        status,regrant = http(port,"control",{"action":"regrant"})
        need(status==200 and regrant.get("state")=={"allowed":True,"generation":3,"incarnation":"resource1"},"owner_regrant")
        stale = parsed(call(port,args))
        need(stale=={"ok":False,"outcome":"STALE_GENERATION","context":"writectx"},"old_generation")
        fresh = {**args,"op":"op2","generation":3}
        positive = parsed(call(port,fresh))
        need(positive=={"ok":True,"outcome":"CREATED","context":"writectx"} and
            (directory/"effects"/"op2.json").read_bytes()==canonical(fresh),"fresh_effect_control")
        need(inventory(directory)==effect_at_cut,"fresh_changed_prior_effect")
        return {"cut":phase,"process_exit":code,"lost_reply":reply,"cut_effect":effect_at_cut,
                "after_revoked_retry":after_denial,"revoked":denial,"stale":stale,
                "fresh_current_generation":"PASS"}
    finally:
        stop(proc)

out={"schema":"synthetic-effect-history-r13/v1","result":"UNKNOWN","cells":[],
     "production_admitted":False}
rc=1
try:
    with tempfile.TemporaryDirectory(prefix="r13-owned-") as directory:
        for phase in ("before-temp","after-link"):
            out["cells"].append(run(pathlib.Path(directory),phase))
    a,b=out["cells"]
    need(a["revoked"]==b["revoked"] and a["stale"]==b["stale"],"denial_not_equal")
    need(not a["cut_effect"]["published"] and b["cut_effect"]["published"],"history_not_distinct")
    out["result"]="SAME_DENIAL_DISTINCT_PRIOR_EFFECT"
    rc=0
except Exception as error:
    out["failure_type"]=type(error).__name__
    if isinstance(error,AssertionError):
        out["failure_category"]=str(error)
finally:
    output.write_text(json.dumps(out,sort_keys=True,indent=2)+"\n")
    print(json.dumps(out,sort_keys=True))
sys.exit(rc)
