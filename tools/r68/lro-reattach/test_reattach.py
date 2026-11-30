"""Disposable local LRO/reattach experiment; no production scheduler or user processes."""
import hashlib
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import time
import unittest
import uuid

def atomic(path,value):
    tmp=path.with_suffix(".tmp")
    with tmp.open("w",encoding="utf-8") as f:
        json.dump(value,f,sort_keys=True)
        f.flush(); os.fsync(f.fileno())
    os.replace(tmp,path)

def worker(root,attempt):
    start=time.monotonic()
    result={"schema":"suprachat-lro-fixture/v1","operation_id":"owned-operation",
            "attempt_id":attempt,"sequence":1,"state":"RUNNING","pid":os.getpid(),
            "progress":None,"validator":"NOT_RUN"}
    atomic(root/"status.json",result)
    while time.monotonic()-start < 15:
        if (root/"cancel").exists():
            result.update(sequence=2,state="CANCELLED")
            atomic(root/"status.json",result)
            return
        if (root/"release").exists():
            payload=b"owned deterministic outcome"
            (root/"result").write_bytes(payload)
            result.update(sequence=2,state="COMPLETED",result_sha256=hashlib.sha256(payload).hexdigest())
            atomic(root/"status.json",result)
            return
        time.sleep(.03)
    result.update(sequence=2,state="FAILED",error="DEADLINE")
    atomic(root/"status.json",result)

def launch(root,attempt):
    # The launcher exits; only the owned worker holds the operation, with a hard deadline.
    subprocess.Popen([sys.executable,__file__,"--worker",str(root),attempt],
                     stdin=subprocess.DEVNULL,stdout=subprocess.DEVNULL,stderr=subprocess.DEVNULL,
                     start_new_session=True)

def observe(root,attempt,expected=None):
    deadline=time.monotonic()+7
    while time.monotonic()<deadline:
        if (root/"status.json").exists():
            state=json.loads((root/"status.json").read_text())
            if state.get("attempt_id")!=attempt or state.get("operation_id")!="owned-operation":
                raise ValueError("WRONG_ATTEMPT")
            if expected is None or state["state"]==expected:
                return state
        time.sleep(.03)
    raise TimeoutError("OBSERVATION_UNKNOWN")

def verify(root,state):
    if state["state"]!="COMPLETED":
        return "NOT_ACCEPTED"
    if not (root/"result").exists():
        return "RESULT_MISSING"
    payload=(root/"result").read_bytes()
    return "PASS" if (payload==b"owned deterministic outcome" and
        hashlib.sha256(payload).hexdigest()==state.get("result_sha256")) else "RESULT_MISMATCH"

class Tests(unittest.TestCase):
    def run_attempt(self,cancel=False):
        with tempfile.TemporaryDirectory() as temp:
            root=Path(temp); attempt=uuid.uuid4().hex
            # Actual separate controller process exits before observation or completion.
            subprocess.run([sys.executable,__file__,"--launch",str(root),attempt],check=True,timeout=5)
            try:
                first=observe(root,attempt,"RUNNING")
                self.assertEqual(first["sequence"],1)
                self.assertIsNone(first["progress"])
                self.assertEqual(first["validator"],"NOT_RUN")
                with self.assertRaisesRegex(ValueError,"WRONG_ATTEMPT"):
                    observe(root,"different")
                (root/("cancel" if cancel else "release")).touch()
                # Cancellation intent != cancellation confirmation.
                last=observe(root,attempt,"CANCELLED" if cancel else "COMPLETED")
                self.assertEqual(last["sequence"],2)
                self.assertEqual(first["pid"],last["pid"])
                self.assertEqual(last["validator"],"NOT_RUN")
                self.assertEqual(verify(root,last),"NOT_ACCEPTED" if cancel else "PASS")
                if not cancel:
                    (root/"result").write_bytes(b"corrupt")
                    self.assertEqual(verify(root,last),"RESULT_MISMATCH")
                print(json.dumps({"case":"cancel" if cancel else "complete",
                                  "controller_exit":True,"reattach":True,
                                  "terminal":last["state"],"independent_oracle":True}))
            finally:
                # Bounded worker also exits independently after its deadline.
                (root/"cancel").touch()
                deadline=time.monotonic()+16
                while time.monotonic()<deadline:
                    try:
                        if observe(root,attempt)["state"] in {"COMPLETED","CANCELLED","FAILED"}:
                            break
                    except (TimeoutError,ValueError):
                        break
                    time.sleep(.03)
    def test_completion_and_independent_result(self):
        self.run_attempt()
    def test_cancel_confirmation(self):
        self.run_attempt(cancel=True)

if __name__=="__main__":
    if len(sys.argv)>1 and sys.argv[1] in {"--worker","--launch"}:
        (worker if sys.argv[1]=="--worker" else launch)(Path(sys.argv[2]),sys.argv[3])
    else:
        unittest.main()
