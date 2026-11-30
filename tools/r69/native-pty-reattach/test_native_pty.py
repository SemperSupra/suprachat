"""Owned Unix PTY reattachment RDT&E. No production supervisor, shell, or account."""
import csv
import errno
import hashlib
import json
import os
from pathlib import Path
import pty
import select
import shutil
import signal
import socket
import subprocess
import sys
import tempfile
import time
import unittest
import uuid

READY = b"R69_TERMINAL_READY"
ACK = b"R69_TERMINAL_ACK"
MARKER = "r69-fixed-input"
MAX = 4096

def require(condition, code):
    if not condition:
        raise RuntimeError(code)

def terminal_child(root):
    signal.alarm(20)
    require(all(os.isatty(fd) for fd in (0, 1, 2)), "NOT_PTY")
    print(READY.decode(), flush=True)
    require(sys.stdin.readline(128).strip() == MARKER, "INPUT_MISMATCH")
    # Actual fixed, bounded product, never an arbitrary command. Exclusive
    # creation means a duplicate input cannot silently replace a result.
    product = Path(root) / "result.csv"
    with product.open("x", encoding="utf-8", newline="") as stream:
        writer = csv.writer(stream, lineterminator="\n")
        writer.writerow(["n","square","cube"])
        for n in range(1,129):
            writer.writerow([n,n*n,n*n*n])
        stream.flush()
        os.fsync(stream.fileno())
    print("R82_PRODUCT_ROWS=128", flush=True)
    print(ACK.decode(), flush=True)

def supervisor(root, attempt):
    root = Path(root)
    sockpath = root / "s"
    os.umask(0o077)
    pid, master = pty.fork()
    if pid == 0:
        os.execv(sys.executable, [sys.executable, __file__, "child", str(root)])
    out = bytearray()
    exit_status = None
    sent = False
    stop = False
    eof = False
    def drain():
        nonlocal eof
        if eof:
            return
        while select.select([master], [], [], 0)[0]:
            try:
                data = os.read(master, 512)
            except OSError as e:
                if e.errno == errno.EIO:
                    eof = True
                    return
                raise
            if not data:
                eof = True
                return
            out.extend(data)
            require(len(out) <= MAX, "OUTPUT_LIMIT")
    try:
        with socket.socket(socket.AF_UNIX, socket.SOCK_STREAM) as server:
            server.bind(str(sockpath))
            server.listen(2)
            server.settimeout(.1)
            deadline = time.monotonic() + 16
            while not stop and time.monotonic() < deadline:
                drain()
                if exit_status is None:
                    reaped, status = os.waitpid(pid, os.WNOHANG)
                    if reaped:
                        exit_status = os.waitstatus_to_exitcode(status)
                try:
                    conn, _ = server.accept()
                except socket.timeout:
                    continue
                with conn:
                    conn.settimeout(1)
                    with conn.makefile("rb") as stream:
                        try:
                            request = json.loads(stream.readline(1025))
                            if set(request) != {"attempt","op"} or request["attempt"] != attempt:
                                reply = {"result":"REFUSED"}
                            elif request["op"] == "observe":
                                drain()
                                reply = {"result":"OBSERVED","pid":pid,"ready":READY in out,
                                         "ack":ACK in out,"sent":sent,"exit":exit_status,
                                         "output_sha256":hashlib.sha256(out).hexdigest(),
                                         "output_bytes":len(out),"product_marker":b"R82_PRODUCT_ROWS=128" in out}
                            elif request["op"] == "write-fixed":
                                if sent:
                                    reply = {"result":"DUPLICATE"}
                                elif exit_status is not None or READY not in out:
                                    reply = {"result":"NOT_READY"}
                                else:
                                    require(os.write(master,(MARKER+"\n").encode()) == len(MARKER)+1,
                                            "PARTIAL_INPUT")
                                    sent = True
                                    reply = {"result":"ACCEPTED"}
                            elif request["op"] == "shutdown" and exit_status is not None:
                                stop = True
                                reply = {"result":"STOPPED"}
                            else:
                                reply = {"result":"REFUSED"}
                        except (ValueError, TypeError, socket.timeout):
                            reply = {"result":"REFUSED"}
                        conn.sendall((json.dumps(reply)+"\n").encode())
            require(stop, "SUPERVISOR_DEADLINE")
    finally:
        os.close(master)
        if exit_status is None:
            try:
                os.kill(pid, signal.SIGKILL)
            except ProcessLookupError:
                pass
            os.waitpid(pid, 0)
        if sockpath.exists():
            sockpath.unlink()

def request(root, attempt, op):
    with socket.socket(socket.AF_UNIX, socket.SOCK_STREAM) as conn:
        conn.settimeout(2)
        conn.connect(str(Path(root)/"s"))
        conn.sendall((json.dumps({"attempt":attempt,"op":op})+"\n").encode())
        with conn.makefile("rb") as stream:
            return json.loads(stream.readline(MAX+1))

def separate_client(root, attempt, op):
    result = subprocess.run([sys.executable,__file__,"client",str(root),attempt,op],
                            capture_output=True,text=True,check=True,timeout=4)
    return json.loads(result.stdout)

class Tests(unittest.TestCase):
    def test_real_pty_survives_client_exit_and_reattaches(self):
        with tempfile.TemporaryDirectory(prefix="sc69-",dir="/tmp") as root:
            attempt=uuid.uuid4().hex
            process=subprocess.Popen([sys.executable,__file__,"supervisor",root,attempt],
                                     stdin=subprocess.DEVNULL,stdout=subprocess.DEVNULL,
                                     stderr=subprocess.PIPE)
            try:
                deadline=time.monotonic()+5
                first=None
                while time.monotonic()<deadline:
                    try:
                        first=separate_client(root,attempt,"observe")
                        if first["ready"]:
                            break
                    except subprocess.CalledProcessError:
                        pass
                    time.sleep(.05)
                self.assertIsNotNone(first)
                self.assertTrue(first["ready"])
                self.assertIsNone(first["exit"])
                # The client that observed READY has exited. New client receives same PTY child.
                second=separate_client(root,attempt,"observe")
                self.assertEqual(first["pid"],second["pid"])
                self.assertIsNone(second["exit"])
                self.assertFalse(second["ack"])
                product=Path(root)/"result.csv"
                self.assertFalse(product.exists())
                self.assertEqual(separate_client(root,"wrong","write-fixed")["result"],"REFUSED")
                self.assertFalse(separate_client(root,attempt,"observe")["sent"])
                self.assertFalse(product.exists())
                self.assertEqual(separate_client(root,attempt,"write-fixed")["result"],"ACCEPTED")
                self.assertEqual(separate_client(root,attempt,"write-fixed")["result"],"DUPLICATE")
                deadline=time.monotonic()+5
                while time.monotonic()<deadline:
                    last=separate_client(root,attempt,"observe")
                    if last["exit"] is not None and last["ack"]:
                        break
                    time.sleep(.05)
                self.assertEqual(last["pid"],first["pid"])
                self.assertTrue(last["ack"])
                self.assertTrue(last["product_marker"])
                self.assertEqual(last["exit"],0)
                raw=product.read_bytes()
                # Independently parse and recompute every result in the parent,
                # not the native terminal child that generated the file.
                with product.open(encoding="utf-8",newline="") as stream:
                    rows=list(csv.reader(stream))
                self.assertEqual(rows,[["n","square","cube"]]+[[str(n),str(n**2),str(n**3)] for n in range(1,129)])
                self.assertLessEqual(len(raw),65536)
                self.assertEqual(separate_client(root,attempt,"write-fixed")["result"],"DUPLICATE")
                self.assertEqual(product.read_bytes(),raw)
                self.assertEqual(separate_client(root,attempt,"shutdown")["result"],"STOPPED")
                self.assertEqual(process.wait(timeout=4),0)
                self.assertFalse((Path(root)/"s").exists())
                receipt={"schema":"suprachat-r82-native-pty-product/v1",
                         "legacy_schema":"suprachat-r69-native-pty-reattach/v1",
                         "result":"PASS","native_pty":True,"separate_clients":True,
                         "same_owned_child":True,"wrong_attempt_refused":True,
                         "duplicate_input_refused":True,"post_exit_duplicate_refused":True,
                         "exit_observed":True,"exit_code":0,"supervisor_cleanup":True,
                         "rows":128,"result_sha256":hashlib.sha256(raw).hexdigest(),
                         "terminal_output_sha256":last["output_sha256"],"terminal_output_bytes":last["output_bytes"],
                         "attempt_id":attempt,"host_reboot":"NOT_TESTED",
                         "product_integration":"NOT_TESTED","production_authority":False}
                target=os.environ.get("R82_PTY_OUTPUT")
                if target:
                    out=Path(target).resolve()
                    out.mkdir(parents=True,exist_ok=False)
                    shutil.copyfile(product,out/"result.csv")
                    (out/"receipt.json").write_text(json.dumps(receipt,indent=2)+"\n",encoding="utf-8")
                print(json.dumps(receipt))
                print("R82_ACTUAL_DETACHED_PTY_PRODUCT_PASS")
            finally:
                if process.poll() is None:
                    # Allow bounded supervisor/child teardown, never signal an arbitrary PID.
                    try:
                        process.wait(timeout=17)
                    except subprocess.TimeoutExpired:
                        process.kill()
                        process.wait(timeout=5)
                process.stderr.close()

if __name__=="__main__":
    if len(sys.argv)>1 and sys.argv[1]=="child":
        terminal_child(sys.argv[2])
    elif len(sys.argv)>1 and sys.argv[1]=="supervisor":
        supervisor(sys.argv[2],sys.argv[3])
    elif len(sys.argv)>1 and sys.argv[1]=="client":
        print(json.dumps(request(*sys.argv[2:])))
    else:
        unittest.main()
