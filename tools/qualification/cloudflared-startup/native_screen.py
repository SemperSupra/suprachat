"""Native pinned CLI negative controls. Never provision a live tunnel.

All responses come from an owned loopback mock of the public provisioning
contract and deliberately fail before the CLI reaches edge registration.
"""
import argparse
import hashlib
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
import os
from pathlib import Path
import subprocess
import tempfile
import threading
from classifier import classify, MAX_LOG

PIN = "3bfc539f45d2620c71debb7a86be0efa737ed5ccbad9eb85c787116900e5c586"
CASES = (
    ("rate_limit",429,b'{"success":false,"errors":[]}',"provisioning_http_status",429),
    ("server_error",503,b'{"success":false,"errors":[]}',"provisioning_http_status",503),
    ("invalid_json",200,b'not-json-synthetic',"provisioning_json",None),
    ("unsuccessful",200,b'{"success":false}',"provisioning_unsuccessful",None),
    ("invalid_id",200,b'{"success":true,"result":{"id":"not-a-uuid"}}',"provisioning_id",None),
    ("oversize",200,b'x'*(1048577),"provisioning_response_oversize",None),
)
def classify_log(stream):
    # Read a sentinel byte: a truncated prefix cannot establish a unique hint.
    raw = stream.read(MAX_LOG + 1)
    if len(raw) > MAX_LOG:
        return {"category":"unbounded_diagnostic_input","status":None}
    return classify(raw)

def run_case(binary, case):
    name,status,payload,expected,expected_status = case
    seen = []
    class Handler(BaseHTTPRequestHandler):
        def log_message(self,*args): pass
        def do_POST(self):
            n=int(self.headers.get("Content-Length","0"))
            if n>128:
                self.send_error(400)
                return
            body=self.rfile.read(n)
            seen.append(self.path=="/tunnel" and body==b"" and self.headers.get("Authorization") is None)
            self.send_response(status)
            self.send_header("Content-Type","application/json")
            self.send_header("Content-Length",str(len(payload)))
            self.end_headers()
            try:self.wfile.write(payload)
            except (BrokenPipeError,ConnectionResetError):pass
    with tempfile.TemporaryDirectory() as work:
        env={"PATH":os.defpath,"HOME":work,"XDG_CONFIG_HOME":work,"LANG":"C"}
        log=Path(work)/"private.log"
        with ThreadingHTTPServer(("127.0.0.1",0),Handler) as server:
            thread=threading.Thread(target=server.serve_forever,daemon=True)
            thread.start()
            timed_out=False
            try:
                with log.open("wb") as stream:
                    proc=subprocess.Popen([str(binary),"tunnel","--url","http://127.0.0.1:9",
                        "--quick-service","http://127.0.0.1:"+str(server.server_port),
                        "--no-autoupdate","--loglevel","info"],cwd=work,env=env,
                        stdout=stream,stderr=subprocess.STDOUT)
                    try:exit_code=proc.wait(timeout=12)
                    except subprocess.TimeoutExpired:
                        timed_out=True
                        proc.kill()
                        exit_code=proc.wait(timeout=3)
            finally:
                server.shutdown()
                thread.join(2)
        with log.open("rb") as stream: category=classify_log(stream)
        passed=(not timed_out and exit_code!=0 and seen==[True] and
                category=={"category":expected,"status":expected_status})
        return {"case":name,"exit_code":exit_code,"timed_out":timed_out,
                "exact_local_request_observed":seen==[True],"observation":category,
                "expected_category":expected,"expected_status":expected_status,"passed":passed}

def main():
    p=argparse.ArgumentParser()
    p.add_argument("--binary",required=True,type=Path)
    p.add_argument("--receipt",required=True,type=Path)
    a=p.parse_args()
    binary=a.binary.resolve()
    with binary.open("rb") as stream: digest=hashlib.file_digest(stream,"sha256").hexdigest()
    if digest!=PIN:raise SystemExit("BINARY_PIN_MISMATCH")
    results=[run_case(binary,case) for case in CASES]
    receipt={"schema":"suprachat-cloudflared-startup-native-negative/v1",
        "binary_sha256":digest,"native_cases":results,
        "passed":all(x["passed"] for x in results),"live_provisioning_attempted":False,
        "live_failure_cause_established":False,"raw_export":False}
    with a.receipt.open("x",encoding="utf-8") as out:
        json.dump(receipt,out,sort_keys=True,indent=2);out.write("\n")
    for result in results:
        print(result["case"],"PASS" if result["passed"] else "FAIL",
              result["observation"]["category"],result["observation"]["status"],"exit",result["exit_code"])
    print("R4C_NATIVE_NEGATIVE",sum(x["passed"] for x in results),"/",len(results))
    raise SystemExit(0 if receipt["passed"] else 1)

if __name__=="__main__":main()
