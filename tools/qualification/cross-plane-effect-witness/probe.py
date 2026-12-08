#!/usr/bin/env python3
"""R18 owned fixture only: discriminate receiver terminal state from an observed effect."""
import argparse
import copy
from dataclasses import dataclass, replace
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
PINS = {
    "experiments/effect-owner-reconcile/reconciler.py": "2605f215a318789eec2ba50bce15cec8e9e43516",
    "experiments/gateway-reconcile-e2e/fixture.py": "10d4d50a80c7c7600e152d8e3c1e3dafe34e2c77",
}
PAYLOAD = b"identical-owned-synthetic-result-v1"
CHECKS = 0


def check(ok, label):
    global CHECKS
    CHECKS += 1
    if not ok:
        raise RuntimeError(label)


def digest(raw):
    return hashlib.sha256(raw).hexdigest()


def strict_json(raw):
    if len(raw) > 32768:
        raise ValueError("JSON_BOUND")
    def unique(pairs):
        obj = {}
        for k, v in pairs:
            if k in obj:
                raise ValueError("DUPLICATE_KEY")
            obj[k] = v
        return obj
    return json.loads(raw, object_pairs_hook=unique)


def bounded(path, limit):
    with path.open("rb") as f:
        raw = f.read(limit + 1)
    if len(raw) > limit:
        raise ValueError("READ_BOUND")
    return raw


@dataclass(frozen=True)
class Binding:
    session: str
    turn: str
    turn_attempt: str
    operation_attempt: str
    op_id: str
    epoch: int
    generation: int
    checkpoint_id: str = "ckpt-001"
    workset_id: str = "ws-toolbelt-r28"
    actor_id: str = "actor-primary"
    result_sha256: str = digest(PAYLOAD)


def inspect(expected, supplied, state, root):
    # The fixture controller supplies expected and reads state directly from
    # its owned receiver. This is NOT a general verifier of untrusted state.
    if expected != supplied:
        return "BINDING_REFUSED"
    if state.get("epoch") != expected.epoch or state.get("generation") != expected.generation:
        return "HISTORICAL_OR_STALE"
    fields = {k: getattr(expected, k) for k in
              ("op_id", "checkpoint_id", "workset_id", "actor_id", "generation")}
    op = state.get("operations", {}).get(expected.op_id, {})
    if any(op.get(k) != v for k, v in {**fields, "epoch": expected.epoch}.items()):
        return "OWNER_RECORD_MISMATCH"
    if op.get("status") != "reconciled_terminal" or op.get("outcome") != "committed":
        return "TERMINAL_UNESTABLISHED"
    history = [r for r in state.get("reconciliations", []) if r.get("op_id") == expected.op_id]
    if history != [{**fields, "outcome": "committed"}]:
        return "OWNER_HISTORY_MISMATCH"
    # Operation-specific path derived only from prior fixture admission, not
    # the caller's claimed path or the identical content digest of another op.
    path = root / (expected.op_id + ".bin")
    if path.is_symlink() or path.parent != root:
        return "RESULT_PATH_REFUSED"
    try:
        observed = bounded(path, 1024)
    except FileNotFoundError:
        return "RESULT_NOT_OBSERVED"
    except (OSError, ValueError):
        return "RESULT_UNREADABLE"
    return "OWNED_FIXTURE_RESULT_OBSERVED" if digest(observed) == expected.result_sha256 else "RESULT_MISMATCH"


class Receiver:
    def __init__(self, source, state):
        self.source, self.state = source, state
        self.token = secrets.token_hex(32)
        self.proc = None
        self.ids = itertools.count(1)
        self.http = urllib.request.build_opener(urllib.request.ProxyHandler({}))
        with socket.socket() as sock:
            sock.bind(("127.0.0.1", 0))
            self.port = sock.getsockname()[1]
        self.url = f"http://127.0.0.1:{self.port}"

    def start(self):
        self.proc = subprocess.Popen([sys.executable, str(self.source), "--state-file", str(self.state),
            "--owner-digest", digest(self.token.encode()), "--port", str(self.port)],
            stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        for _ in range(50):
            if self.proc.poll() is not None:
                raise RuntimeError("RECEIVER_EXIT")
            try:
                with self.http.open(self.url + "/health", timeout=1) as r:
                    if strict_json(r.read(1024)) == {"ok": True}:
                        return
            except OSError:
                time.sleep(.1)
        raise RuntimeError("HEALTH_TIMEOUT")

    def stop(self):
        if self.proc is not None:
            if self.proc.poll() is None:
                self.proc.terminate()
                try:
                    self.proc.wait(timeout=5)
                except subprocess.TimeoutExpired:
                    self.proc.kill()
                    self.proc.wait(timeout=5)
            check(self.proc.poll() is not None, "PROCESS_NOT_STOPPED")
            self.proc = None

    def call(self, action, **args):
        ident = next(self.ids)
        req = urllib.request.Request(self.url + "/mcp", data=json.dumps({"jsonrpc": "2.0", "id": ident,
            "method": "tools/call", "params": {"name": "reconcile_op", "arguments": {"action": action, **args}}}).encode(),
            headers={"Content-Type": "application/json"})
        with self.http.open(req, timeout=5) as r:
            envelope = strict_json(r.read(32769))
            check(r.status == 200 and envelope.get("id") == ident and envelope.get("jsonrpc") == "2.0", "RPC_BINDING")
        result = envelope["result"]
        check(len(result["content"]) == 1 and result["content"][0]["type"] == "text", "RPC_SHAPE")
        reply = strict_json(result["content"][0]["text"].encode())
        check(type(result["isError"]) is bool and result["isError"] == (reply.get("ok") is False), "RPC_DISPOSITION")
        return reply

    def snapshot(self):
        return strict_json(bounded(self.state, 32768))

    def reconcile(self, binding):
        return self.call("reconcile_owner", **{k: getattr(binding, k) for k in
            ("op_id", "checkpoint_id", "workset_id", "actor_id", "generation")}, outcome="committed", owner_token=self.token)


def run(source, work):
    root = work / "results"
    root.mkdir()
    r = Receiver(source, work / "receiver.json")
    a = Binding("session", "turn", "turn-attempt-a", "op-attempt-a", "op-a", 1, 1)
    b = replace(a, turn_attempt="turn-attempt-b", operation_attempt="op-attempt-b", op_id="op-b", epoch=2, generation=2)
    try:
        r.start()
        check(r.call("admit", epoch=1, op_id=a.op_id)["status"] == "inflight", "ADMIT_A")
        check(r.call("client_cancel", op_id=a.op_id)["status"] == "uncertain_inflight", "CANCEL_A")
        check(inspect(a, a, r.snapshot(), root) == "TERMINAL_UNESTABLISHED", "CANCEL_IS_NOT_TERMINAL")
        r.stop()
        r.start()
        reply_a = r.reconcile(a)  # owner declaration, deliberately no result file
        state_a = r.snapshot()
        check(reply_a == {"ok": True, "status": "reconciled_terminal", "outcome": "committed"}, "OWNER_REPLY_A")
        check(inspect(a, a, state_a, root) == "RESULT_NOT_OBSERVED", "BARE_REPLY_FABRICATED_EFFECT")
        check(r.reconcile(a).get("code") == "INVALID_STATE", "DUPLICATE_RECONCILIATION")
        check(r.call("advance_epoch", new_epoch=2, new_generation=2)["ok"], "ADVANCE")
        check(r.call("admit", epoch=2, op_id=b.op_id)["status"] == "inflight", "ADMIT_B")
        # Actual distinct child writes fixed bytes only into its own disposable target.
        child = subprocess.run([sys.executable, "-c", "import sys; from pathlib import Path; "
            "p=Path(sys.argv[1]); f=p.open('xb'); f.write(sys.stdin.buffer.read()); f.close()", str(root / "op-b.bin")],
            input=PAYLOAD, capture_output=True, timeout=5)
        check(child.returncode == 0, "OWNED_WRITER_FAILED")
        check(r.call("client_cancel", op_id=b.op_id)["status"] == "uncertain_inflight", "CANCEL_B")
        check(inspect(b, b, r.snapshot(), root) == "TERMINAL_UNESTABLISHED", "FILE_ALONE_NOT_TERMINAL")
        reply_b = r.reconcile(b)
        check(reply_a == reply_b, "DISTINCT_OPERATIONS_DIFFERENT_REPLY")
        r.stop()
        r.start()
        state_b = r.snapshot()
        check(inspect(b, b, state_b, root) == "OWNED_FIXTURE_RESULT_OBSERVED", "EXACT_EFFECT_UNOBSERVED")
        check(inspect(a, a, state_a, root) == "RESULT_NOT_OBSERVED", "OTHER_OPERATION_FILE_SUBSTITUTED")
        check(inspect(a, a, state_b, root) == "HISTORICAL_OR_STALE", "STALE_EPOCH_PROMOTED")
        for field in ("session", "turn", "turn_attempt", "operation_attempt", "op_id", "checkpoint_id", "workset_id", "actor_id", "result_sha256"):
            check(inspect(b, replace(b, **{field: "foreign"}), state_b, root) == "BINDING_REFUSED", "BINDING_SUBSTITUTION_" + field)
        for field in ("epoch", "generation"):
            check(inspect(b, replace(b, **{field: 3}), state_b, root) == "BINDING_REFUSED", "BINDING_SUBSTITUTION_" + field)
        for field in ("epoch", "generation", "checkpoint_id", "actor_id", "workset_id", "op_id"):
            mutated = copy.deepcopy(state_b)
            mutated["operations"][b.op_id][field] = "foreign"
            check(inspect(b, b, mutated, root) == "OWNER_RECORD_MISMATCH", "OWNER_RECORD_MUTATION_" + field)
        for mutation in ("missing", "duplicate", "wrong_outcome"):
            mutated = copy.deepcopy(state_b)
            hist = mutated["reconciliations"]
            if mutation == "missing": hist.pop()
            elif mutation == "duplicate": hist.append(copy.deepcopy(hist[-1]))
            else: hist[-1]["outcome"] = "aborted"
            check(inspect(b, b, mutated, root) == "OWNER_HISTORY_MISMATCH", "OWNER_HISTORY_" + mutation)
        before = bounded(r.state, 32768)
        check(inspect(b, b, state_b, root) == "OWNED_FIXTURE_RESULT_OBSERVED" and bounded(r.state, 32768) == before,
              "READBACK_REPLAY_MUTATED_STATE")
        (root / "op-b.bin").write_bytes(b"corrupt")
        check(inspect(b, b, state_b, root) == "RESULT_MISMATCH", "WRONG_RESULT_ACCEPTED")
        (root / "op-b.bin").write_bytes(b"x" * 1025)
        check(inspect(b, b, state_b, root) == "RESULT_UNREADABLE", "OVERSIZE_RESULT_ACCEPTED")
        (root / "op-b.bin").unlink()
        check(inspect(b, b, state_b, root) == "RESULT_NOT_OBSERVED", "MISSING_RESULT_ACCEPTED")
        (root / "op-a.bin").write_bytes(PAYLOAD)
        (root / "op-b.bin").symlink_to(root / "op-a.bin")
        check(inspect(b, b, state_b, root) == "RESULT_PATH_REFUSED", "SYMLINK_SUBSTITUTION")
        try:
            strict_json(b'{"epoch":1,"epoch":2}')
        except ValueError:
            check(True, "DUPLICATE_KEY_REFUSED")
        else:
            check(False, "DUPLICATE_KEY_ACCEPTED")
    finally:
        r.stop()


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--donor", type=Path, required=True)
    args = ap.parse_args()
    for path, sha in PINS.items():
        raw = bounded(args.donor / path, 32768)
        blob = hashlib.sha1(f"blob {len(raw)}\0".encode() + raw).hexdigest()
        check(blob == sha, "DONOR_BLOB_PIN")
    with tempfile.TemporaryDirectory() as work:
        run((args.donor / "experiments/gateway-reconcile-e2e/fixture.py").resolve(), Path(work))
    print(f"R18_EFFECT_WITNESS {CHECKS} checks PASS; source-blob-pinned; same terminal reply, absent vs observed owned result; no production attestation")


if __name__ == "__main__":
    main()
