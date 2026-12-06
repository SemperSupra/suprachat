"""Offline negative controls for the existing disposable MCP client."""
import json
import socket
import ssl
import threading
import unittest
import urllib.error
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

import verify_remote as v

class InitializationChecks(unittest.TestCase):
    def probe(self, responses, attempts=12):
        items = iter(responses)
        pauses = []
        def sender(*args):
            result = next(items)
            if isinstance(result, Exception):
                raise result
            return result
        return v.probe_initialize("synthetic", "synthetic", attempts, pauses.append, sender), pauses

    def test_exact_endpoint(self):
        self.assertTrue(v.exact_quick_tunnel("https://a-b.trycloudflare.com"))
        for bad in ["http://a.trycloudflare.com", "https://a.trycloudflare.com.evil.invalid",
                    "https://evil.invalid/a.trycloudflare.com", "https://user@a.trycloudflare.com",
                    "https://a.trycloudflare.com:443", "https://a.trycloudflare.com?x=y",
                    "https://a.trycloudflare.com#x", "https://a.trycloudflare.com/"]:
            self.assertFalse(v.exact_quick_tunnel(bad))

    def test_transient_then_success(self):
        success = (200, {"jsonrpc":"2.0","id":2,"result":{"protocolVersion":"2025-06-18"}})
        receipt, pauses = self.probe([(503, {}), urllib.error.URLError(socket.gaierror()),
                                      success])
        self.assertEqual(receipt["categories"], {"edge_or_origin_unavailable":1,"dns_error":1,"initialized":1})
        self.assertEqual(receipt["attempts"], 3)
        self.assertTrue(receipt["initialized"])
        self.assertEqual(pauses, [2,2])

    def test_permanent_stops(self):
        for status, payload, expected in [(401,{},"auth_refused"),(403,{},"auth_refused"),
             (302,{},"redirect_refused"),(200,{},"rpc_shape_or_version"),
             (200,{"jsonrpc":"2.0","id":9,"result":{"protocolVersion":"2025-06-18"}},"rpc_shape_or_version")]:
            result, pauses = self.probe([(status,payload)])
            self.assertEqual(result["terminal_category"],expected)
            self.assertEqual(result["attempts"],1)
            self.assertFalse(result["initialized"])
            self.assertEqual(pauses,[])

    def test_exception_redaction(self):
        for exc, category in [(ssl.SSLCertVerificationError("SECRET"),"certificate_refused"),
              (ssl.SSLError("SECRET"),"tls_error"), (ValueError("SECRET"),"invalid_json")]:
            result, pauses = self.probe([exc])
            self.assertEqual(result["terminal_category"],category)
            self.assertNotIn("SECRET",json.dumps(result))
            self.assertEqual(pauses,[])

    def test_bounded_exhaustion(self):
        result, pauses = self.probe([TimeoutError("SECRET")]*3,3)
        self.assertEqual(result,{"attempts":3,"categories":{"timeout":3},
                                 "terminal_category":"timeout","initialized":False})
        self.assertEqual(pauses,[2,2])

    def test_actual_http_redirect_is_not_followed(self):
        observed=[]
        class Handler(BaseHTTPRequestHandler):
            def log_message(self,*args): pass
            def do_POST(self):
                observed.append(self.path)
                self.send_response(307)
                self.send_header("Location","/other")
                self.end_headers()
        with ThreadingHTTPServer(("127.0.0.1",0),Handler) as server:
            thread=threading.Thread(target=server.serve_forever,daemon=True)
            thread.start()
            try:
                status, _ = v.send("http://127.0.0.1:"+str(server.server_port),
                                   "synthetic-not-a-secret", "initialize", 2)
                self.assertEqual(status,307)
                self.assertEqual(observed,["/mcp"])
            finally:
                server.shutdown()
                thread.join(2)

if __name__ == "__main__":
    unittest.main()
