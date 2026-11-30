"""R68 scoped MCP discovery fixture: real stdio children, synthetic tools only."""
import hashlib
import json
import re
import subprocess
import sys
import unittest

VERSION = "2025-11-25"
NAME = re.compile(r"[A-Za-z0-9_.-]{1,128}\Z")
SCHEMA = {"type":"object","properties":{},"additionalProperties":False}

def digest(value):
    return hashlib.sha256(json.dumps(value,sort_keys=True,separators=(",",":")).encode()).hexdigest()

class Catalog:
    def __init__(self):
        self.entries = {}
        self.revision = 0
        self.valid = set()
        self.grants = {}
    def invalidate(self, server):
        self.valid.discard(server)
        self.revision += 1
    def install(self, server, pages):
        self.invalidate(server)
        entries = {}
        for tool in pages:
            name = tool.get("name")
            if not isinstance(name,str) or not NAME.fullmatch(name) or name in entries:
                raise ValueError("INVALID_OR_DUPLICATE_TOOL")
            schema = tool.get("inputSchema")
            if not isinstance(schema,dict) or schema.get("type") != "object":
                raise ValueError("INVALID_SCHEMA")
            entries[name] = digest(schema)
        self.entries[server] = entries
        self.valid.add(server)
    def grant(self, actor, session, server, name):
        if server not in self.valid or name not in self.entries[server]:
            raise ValueError("UNKNOWN_TOOL")
        self.grants[(actor,session,server,name)] = (self.revision,self.entries[server][name])
    def revoke(self, actor, session, server, name):
        self.grants.pop((actor,session,server,name),None)
    def admit(self, actor, session, server, name, revision, schema_digest, args):
        return (server in self.valid and revision == self.revision and
                self.entries.get(server,{}).get(name) == schema_digest and
                self.grants.get((actor,session,server,name)) == (revision,schema_digest)
                and args == {})

def serve():
    initialized = False
    calls = 0
    for line in sys.stdin:
        req = json.loads(line)
        method = req["method"]
        params = req.get("params",{})
        if method == "notifications/initialized":
            initialized = True
            continue
        if method == "initialize":
            result = {"protocolVersion":VERSION,"capabilities":{"tools":{"listChanged":True}},
                      "serverInfo":{"name":"r68-disposable","version":"1"}}
        elif not initialized:
            raise RuntimeError("UNINITIALIZED")
        elif method == "tools/list":
            result = {"tools":[{"name":"status" if not params else "health","inputSchema":SCHEMA}]}
            if not params:
                result["nextCursor"] = "page2"
        elif method == "tools/call":
            assert params == {"name":"status","arguments":{}}
            calls += 1
            result = {"content":[{"type":"text","text":str(calls)}],"isError":False}
        else:
            raise RuntimeError("INVALID_METHOD")
        print(json.dumps({"jsonrpc":"2.0","id":req["id"],"result":result}),flush=True)
        if method == "tools/call":
            print(json.dumps({"jsonrpc":"2.0","method":"notifications/tools/list_changed"}),flush=True)

class Client:
    def __init__(self):
        self.proc = subprocess.Popen([sys.executable,__file__,"--fixture"],stdin=subprocess.PIPE,
                                     stdout=subprocess.PIPE,text=True)
        self.serial = 0
    def read(self):
        line = self.proc.stdout.readline(65537)
        if not line or len(line)>65536:
            raise ValueError("FRAME_LIMIT_OR_EOF")
        return json.loads(line)
    def send(self, msg):
        self.proc.stdin.write(json.dumps({"jsonrpc":"2.0",**msg})+"\n")
        self.proc.stdin.flush()
    def call(self, method, params):
        self.serial += 1
        self.send({"id":self.serial,"method":method,"params":params})
        r = self.read()
        if r.get("jsonrpc")!="2.0" or r.get("id")!=self.serial or "error" in r:
            raise ValueError("RESPONSE_BINDING")
        return r["result"]
    def discover(self):
        init = self.call("initialize",{"protocolVersion":VERSION,"capabilities":{},
                         "clientInfo":{"name":"r68","version":"1"}})
        if init["protocolVersion"]!=VERSION or "tools" not in init["capabilities"]:
            raise ValueError("UNSUPPORTED_PROTOCOL")
        self.send({"method":"notifications/initialized"})
        tools, cursors, params = [], set(), {}
        for _ in range(8):
            result = self.call("tools/list",params)
            tools += result["tools"]
            cursor = result.get("nextCursor")
            if not cursor:
                return tools
            if cursor in cursors:
                raise ValueError("CURSOR_CYCLE")
            cursors.add(cursor)
            params = {"cursor":cursor}
        raise ValueError("PAGE_BUDGET")
    def close(self):
        self.proc.stdin.close()
        try:
            if self.proc.wait(timeout=5)!=0:
                raise ValueError("FIXTURE_EXIT")
        finally:
            if self.proc.poll() is None:
                self.proc.kill(); self.proc.wait(timeout=5)
            self.proc.stdout.close()

class Tests(unittest.TestCase):
    def test_real_discovery_and_fences(self):
        a,b = Client(),Client()
        self.addCleanup(a.close); self.addCleanup(b.close)
        c=Catalog()
        c.install("a",a.discover()); c.install("b",b.discover())
        self.assertEqual(set(c.entries["a"]),{"status","health"})
        c.grant("actor","session","a","status")
        rev=c.revision; d=digest(SCHEMA)
        self.assertTrue(c.admit("actor","session","a","status",rev,d,{}))
        self.assertFalse(c.admit("actor","session","b","status",rev,d,{}))
        self.assertFalse(c.admit("other","session","a","status",rev,d,{}))
        self.assertFalse(c.admit("actor","other","a","status",rev,d,{}))
        self.assertFalse(c.admit("actor","session","a","status",rev,"wrong",{}))
        self.assertFalse(c.admit("actor","session","a","status",rev,d,{"x":1}))
        response=a.call("tools/call",{"name":"status","arguments":{}})
        self.assertEqual(response["content"][0]["text"],"1")
        self.assertEqual(a.read()["method"],"notifications/tools/list_changed")
        c.invalidate("a")
        self.assertFalse(c.admit("actor","session","a","status",rev,d,{}))
        c.install("a",[{"name":"status","inputSchema":SCHEMA}])
        self.assertFalse(c.admit("actor","session","a","status",c.revision,d,{}))
        c.grant("actor","session","a","status")
        c.revoke("actor","session","a","status")
        self.assertFalse(c.admit("actor","session","a","status",c.revision,d,{}))
    def test_duplicate_fail_closed(self):
        c=Catalog()
        item={"name":"status","inputSchema":SCHEMA}
        c.install("a",[item]); c.grant("actor","session","a","status")
        with self.assertRaises(ValueError):
            c.install("a",[item,item])
        self.assertFalse(c.admit("actor","session","a","status",c.revision,digest(SCHEMA),{}))

if __name__=="__main__":
    if "--fixture" in sys.argv:
        serve()
    else:
        unittest.main()
