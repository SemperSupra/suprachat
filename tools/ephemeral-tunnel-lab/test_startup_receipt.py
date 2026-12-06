import json
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest
import startup_receipt as s

class StartupReceiptChecks(unittest.TestCase):
    def test_native_child_exit_and_private_log(self):
        with tempfile.TemporaryDirectory() as tmp:
            log = Path(tmp) / "provider.log"
            with log.open("wb") as stream:
                p = subprocess.run([sys.executable, "-c",
                    "import sys; print('failed to request quick tunnel: too many requests SECRET https://private-test.trycloudflare.com'); sys.exit(7)"],
                    stdout=stream, stderr=subprocess.STDOUT, timeout=5)
            r = s.classify("tunnel_exited_before_url", p.returncode, s.read_sample(log))
            self.assertEqual(r["process_exit_code"],7)
            self.assertTrue(r["temporary_url_marker_observed"])
            self.assertEqual(r["private_log_category_hints"],["quick_tunnel_api","rate_limit"])
            self.assertFalse(r["root_cause_established"])
            self.assertNotIn("SECRET",json.dumps(r))
            self.assertNotIn("private-test",json.dumps(r))

    def test_timeout_unknown_exit(self):
        r=s.classify("url_discovery_timeout",None,b"other PRIVATE")
        self.assertIsNone(r["process_exit_code"])
        self.assertFalse(r["temporary_url_marker_observed"])
        self.assertEqual(r["private_log_category_hints"],["unclassified"])

    def test_no_log_and_local_failure(self):
        with tempfile.TemporaryDirectory() as tmp:
            r=s.classify("local_fixture_failed",None,s.read_sample(Path(tmp)/"absent"))
        self.assertEqual(r["mcp_initialization"],"NOT_REACHED")

    def test_fixed_category_multiple(self):
        r=s.classify("tunnel_exited_before_url",1,b"x509: no such host network is unreachable")
        self.assertEqual(r["private_log_category_hints"],["connection","dns","tls"])

    def test_invalid_bounds(self):
        for stage,code,raw in [("SECRET",1,b""),("tunnel_exited_before_url",256,b""),
            ("tunnel_exited_before_url",True,b""),("url_discovery_timeout",None,b"a"*65537)]:
            with self.assertRaises(ValueError):s.classify(stage,code,raw)

    def test_sample_bound_and_receipt_cli(self):
        with tempfile.TemporaryDirectory() as tmp:
            log=Path(tmp)/"log"; out=Path(tmp)/"receipt.json"
            log.write_bytes(b"x"*70000)
            self.assertEqual(len(s.read_sample(log)),65536)
            cmd=[sys.executable,str(Path(s.__file__).resolve()),"--receipt",str(out),
                 "--log",str(log),"--stage","url_discovery_timeout"]
            p=subprocess.run(cmd,capture_output=True,timeout=5)
            self.assertEqual(p.returncode,0)
            self.assertEqual(json.loads(out.read_text())["stage"],"url_discovery_timeout")
            self.assertNotIn(str(log),p.stdout.decode())
            self.assertNotEqual(subprocess.run(cmd,capture_output=True,timeout=5).returncode,0)

if __name__=="__main__":unittest.main()
