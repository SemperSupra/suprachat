#!/usr/bin/env python3
"""Exercise the actual pinned Tool Belt receiver via its owned loopback fixture.

Test-only evidence. The wire responses are not authenticated production receipts.
No external tool calls, live gateway or credentials. All state and identities synthetic.
"""
import argparse
import hashlib
import itertools
import json
from pathlib import Path
import secrets
import socket
import subprocess
import sys
import tempfile
import time
import urllib.request

DONOR = "318af12346ae891135a11339145fda7baa722ade"
RECEIVER_BLOB = "2605f215a318789eec2ba50bce15cec8e9e43516"
FIXTURE_BLOB = "10d4d50a80c7c7600e152d8e3c1e3dafe34e2c77"
RECEIVER = "experiments/effect-owner-reconcile/reconciler.py"
FIXTURE = "experiments/gateway-reconcile-e2e/fixture.py"
CHECKS = 0

def check(ok, reason):
    global CHECKS
    CHECKS += 1
    if not ok:
        raise AssertionError(reason)

def git(root, *args):
    return subprocess.check_output(["git", "-C", str(root), *args], text=True, timeout=10).strip()

def port():
    with socket.socket() as sock:
        sock.bind(("127.0.0.1", 0))
        return sock.getsockname()[1]

class Fixture:
    def __init__(self, source, state):
        self.source = source
        self.state = state
        self.token = secrets.token_hex(32)  # disposable synthetic token, never exported
        self.owner_digest = hashlib.sha256(self.token.encode()).hexdigest()
        self.port = port()
        self.seq = itertools.count(1)
        self.process = None
        self.opener = urllib.request.build_opener(urllib.request.ProxyHandler({}))

    def start(self):
        self.process = subprocess.Popen([sys.executable, str(self.source),
            "--state-file", str(self.state), "--owner-digest", self.owner_digest,
            "--port", str(self.port)], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        for _ in range(50):
            if self.process.poll() is not None:
                raise RuntimeError("fixture exited before health")
            try:
                with self.opener.open(f"http://127.0.0.1:{self.port}/health", timeout=1) as r:
                    if r.status == 200:
                        return
            except OSError:
                time.sleep(.1)
        raise RuntimeError("fixture health timeout")

    def stop(self):
        if self.process is not None:
            if self.process.poll() is None:
                self.process.terminate()
                try:
                    self.process.wait(timeout=5)
                except subprocess.TimeoutExpired:
                    self.process.kill()
                    self.process.wait(timeout=5)
            check(self.process.poll() is not None, "native fixture process not stopped")
            self.process = None

    def rpc(self, method, params):
        ident = next(self.seq)
        req = urllib.request.Request(f"http://127.0.0.1:{self.port}/mcp",
            data=json.dumps({"jsonrpc":"2.0","id":ident,"method":method,"params":params}).encode(),
            headers={"Content-Type":"application/json"})
        with self.opener.open(req, timeout=5) as r:
            check(r.status == 200, "unexpected HTTP status")
            raw = r.read(16385)
            check(len(raw) <= 16384, "fixture response exceeds bound")
        envelope = json.loads(raw)
        check(envelope.get("id") == ident and envelope.get("jsonrpc") == "2.0",
              "wrong RPC response identity")
        return envelope["result"]

    def call(self, action, **args):
        result = self.rpc("tools/call", {"name":"reconcile_op","arguments":{"action":action, **args}})
        check(type(result["isError"]) is bool and len(result["content"]) == 1
              and result["content"][0]["type"] == "text", "unexpected tool result shape")
        payload = json.loads(result["content"][0]["text"])
        check(result["isError"] == (payload.get("ok") is False), "tool error disagreement")
        return payload

    def reconcile(self, op, generation, **overrides):
        args = {"op_id":op,"checkpoint_id":"ckpt-001","workset_id":"ws-toolbelt-r28",
                "actor_id":"actor-primary","generation":generation,"outcome":"committed",
                "owner_token":self.token}
        args.update(overrides)
        return self.call("reconcile_owner", **args)

def run(source, work):
    f = Fixture(source, work / "receiver.json")
    try:
        f.start()
        init = f.rpc("initialize", {})
        check(init["protocolVersion"] == "2025-06-18", "fixture initialization")
        admit_a = f.call("admit", epoch=1, op_id="op-a")
        check(admit_a == {"generation":1,"ok":True,"status":"inflight"}, "A not admitted")
        cancel_a = f.call("client_cancel", op_id="op-a")
        check(cancel_a == {"ok":True,"status":"uncertain_inflight"}, "cancel fabricated terminal")
        # Observe actual process stop and restart; the query boolean alone
        # is NOT evidence that an external compute process has quiesced.
        f.stop()
        f.start()
        blocked = f.call("advance_epoch", new_epoch=2, new_generation=2)
        release_blocked = f.call("can_release", process_stopped=True)
        check(blocked == {"ok":False,"code":"UNCERTAIN_EFFECT_PENDING"}, "epoch advanced with uncertain effect")
        check(release_blocked == {"ok":True,"releasable":False}, "released with uncertain effect")
        wrong = f.reconcile("op-a", 1, checkpoint_id="wrong-checkpoint")
        forged = f.reconcile("op-a", 1, owner_token="wrong-synthetic-token")
        check(wrong == {"ok":False,"code":"CHECKPOINT_BINDING_MISMATCH"}, "wrong checkpoint accepted")
        check(forged == {"ok":False,"code":"OWNER_ATTESTATION_INVALID"}, "wrong owner accepted")
        terminal_a = f.reconcile("op-a",1)
        check(terminal_a == {"ok":True,"status":"reconciled_terminal","outcome":"committed"}, "A terminal")
        replay_a = f.reconcile("op-a",1)
        check(replay_a == {"ok":False,"code":"INVALID_STATE"}, "duplicate terminal altered state")
        release_a = f.call("can_release",process_stopped=True)
        release_without_stop = f.call("can_release",process_stopped=False)
        check(release_a == {"ok":True,"releasable":True} and
              release_without_stop == {"ok":True,"releasable":False}, "release boolean boundary")
        advance = f.call("advance_epoch",new_epoch=2,new_generation=2)
        check(advance == {"ok":True,"epoch":2,"generation":2}, "epoch/generation not advanced")
        stale = f.call("admit",epoch=1,op_id="stale")
        check(stale == {"ok":False,"code":"EPOCH_STALE"}, "old epoch admitted")
        admit_b = f.call("admit",epoch=2,op_id="op-b")
        check(admit_b == {"ok":True,"generation":2,"status":"inflight"}, "B not admitted")
        f.call("client_cancel",op_id="op-b")
        old_generation = f.reconcile("op-b",1)
        check(old_generation == {"ok":False,"code":"CHECKPOINT_BINDING_MISMATCH"}, "old generation accepted")
        terminal_b = f.reconcile("op-b",2)
        check(terminal_a == terminal_b, "terminal response shape changed")
        # Owner-local synthetic fixture state is a separate witness, not a
        # consumer export contract. It proves distinct actual owner records.
        state = json.loads(f.state.read_text())
        a,b = state["operations"]["op-a"],state["operations"]["op-b"]
        check(a["op_id"] != b["op_id"] and a["epoch"] == 1 and b["epoch"] == 2 and
              a["generation"] == 1 and b["generation"] == 2 and
              a["status"] == b["status"] == "reconciled_terminal", "owner records not distinct")
        result = {"cancel":cancel_a,"release_blocked":release_blocked,"terminal_a":terminal_a,
                  "terminal_b":terminal_b,"release_a":release_a,
                  "owner_records_distinct":True,"wrong_checkpoint":wrong,"wrong_owner":forged,
                  "old_generation":old_generation,"stale_epoch":stale}
    finally:
        f.stop()

    # Separate untouched receiver. The donor admits epochs >= current.
    # Measure that exact boundary; do not imply this is an allowed production
    # capability or attempt to change the donor from the consumer.
    future = Fixture(source, work / "future.json")
    try:
        future.start()
        future_reply = future.call("admit",epoch=2,op_id="ahead")
        future_state = json.loads(future.state.read_text())
        check(future_state["epoch"] == 1, "unexpected durable epoch advance")
        result["future_epoch_admitted_without_advance"] = (
            future_reply.get("ok") is True and future_state["operations"].get("ahead",{}).get("epoch") == 2)
        check(result["future_epoch_admitted_without_advance"], "pinned donor epoch behavior changed; review")
    finally:
        future.stop()
    return result

def main():
    p = argparse.ArgumentParser()
    p.add_argument("--donor",required=True,type=Path)
    p.add_argument("--out",required=True,type=Path)
    a = p.parse_args()
    check(git(a.donor,"rev-parse","HEAD") == DONOR, "donor commit pin")
    check(git(a.donor,"hash-object",RECEIVER) == RECEIVER_BLOB, "receiver blob pin")
    check(git(a.donor,"hash-object",FIXTURE) == FIXTURE_BLOB, "fixture blob pin")
    with tempfile.TemporaryDirectory() as work:
        result = run((a.donor/FIXTURE).resolve(), Path(work))
    result.update(schema="suprachat-toolbelt-consumer-fixture/v1",
                  native_receiver_checks=CHECKS, donor_commit=DONOR,
                  raw_credentials_exported=False, production_admitted=False)
    with a.out.open("x", encoding="utf-8") as out:
        json.dump(result,out,sort_keys=True,indent=2)
        out.write("\n")
    print("R10_NATIVE_RECEIVER_CHECKS", CHECKS, "PASS; synthetic loopback only")
if __name__ == "__main__":
    main()
