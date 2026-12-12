"""Actual signed-out ACP session lifecycle scout, isolated from external networking."""
import hashlib, json, os, queue, re, signal, subprocess, sys, tempfile, threading, time, uuid
from socket import if_nameindex
from pathlib import Path
ADAPTER="2.12.1"
CODEX="0.172.0"
def require(ok,code):
    if not ok: raise RuntimeError(code)
def digest(b):return hashlib.sha256(b).hexdigest()
def error_category(error):
    code=error.get("code") if isinstance(error,dict) else None
    msg=error.get("message","") if isinstance(error,dict) else ""
    if not isinstance(msg,str):msg=""
    m=msg.lower()
    if any(x in m for x in ("authenticat","sign in","login","api key","unauthoriz","credential")):return "AUTHENTICATION_BOUNDARY"
    if any(x in m for x in ("network","connect","offline","dns","timed out")):return "NETWORK_BOUNDARY"
    if any(x in m for x in ("not found","unknown session","no session","invalid session","thread not found")):return "UNKNOWN_SESSION"
    return {-32601:"METHOD_NOT_FOUND",-32602:"INVALID_PARAMS",-32603:"INTERNAL",-32000:"SERVER"}.get(code,"RPC_ERROR_OTHER")
class Rpc:
    def __init__(self,entry,cwd,env):
        self.p=subprocess.Popen(["node",str(entry)],cwd=cwd,env=env,stdin=subprocess.PIPE,stdout=subprocess.PIPE,stderr=subprocess.DEVNULL,start_new_session=True)
        self.q=queue.Queue(maxsize=32)
        self.serial=0
        self.notifications=0
        def reader():
            try:
                for _ in range(256):
                    frame=self.p.stdout.readline(65537)
                    self.q.put(frame,timeout=2)
                    if not frame or len(frame)>65536:break
            except Exception:pass
        threading.Thread(target=reader,daemon=True).start()
    def call(self,method,params):
        require(method in ("initialize","session/new","session/load"),"METHOD_SCOPE")
        self.serial+=1
        self.p.stdin.write((json.dumps({"jsonrpc":"2.0","id":self.serial,"method":method,"params":params})+"\n").encode())
        self.p.stdin.flush()
        deadline=time.monotonic()+35
        for _ in range(128):
            try: raw=self.q.get(timeout=max(.001,deadline-time.monotonic()))
            except queue.Empty: raise RuntimeError("RPC_DEADLINE")
            require(0<len(raw)<=65536 and raw.endswith(b"\n"),"FRAME_LIMIT_OR_EOF")
            frame=json.loads(raw)
            require(isinstance(frame,dict) and frame.get("jsonrpc")=="2.0","RPC_ENVELOPE")
            if "method" in frame:
                # A server request is an unadmitted effect/callback. No reply,
                # tool dispatch, filesystem operation or login is authorized.
                require("id" not in frame,"UNADMITTED_SERVER_REQUEST")
                require(isinstance(frame["method"],str) and "result" not in frame and "error" not in frame,"BAD_NOTIFICATION")
                self.notifications+=1
                continue
            require(type(frame.get("id")) is int and frame["id"]==self.serial,"RPC_ID_MISMATCH")
            require(("result" in frame)!=("error" in frame),"RPC_OUTCOME")
            if "error" in frame:return None,error_category(frame["error"])
            require(isinstance(frame["result"],dict),"RPC_RESULT")
            return frame["result"],None
        raise RuntimeError("FRAME_COUNT_BOUND")
    def close(self):
        try:
            self.p.stdin.close()
            require(self.p.wait(timeout=10)==0,"DONOR_EOF_EXIT")
        finally:
            self.cleanup()
    def cleanup(self):
        if self.p.poll() is None:
            os.killpg(self.p.pid,signal.SIGKILL)
            self.p.wait(timeout=5)
def initialize(r):
    result,err=r.call("initialize",{"protocolVersion":1,"clientCapabilities":{},"clientInfo":{"name":"suprachat-r81-local-session","version":"0.1.0"}})
    if err:return None,err
    require(type(result.get("protocolVersion")) is int and result["protocolVersion"]==1,"PROTOCOL_MISMATCH")
    caps=result.get("agentCapabilities")
    require(isinstance(caps,dict),"CAPABILITIES_MISSING")
    require(type(caps.get("loadSession",False)) is bool,"LOAD_CAPABILITY_TYPE")
    return caps,None
def safe_receipt(out,stage,result,**extra):
    receipt={"schema":"suprachat-r81-acp-session-recovery/v1","adapter":ADAPTER,"codex":CODEX,
             "protocol":1,"result":result,"stage":stage,"external_network":False,"account_auth":False,
             "provider_inference":False,"prompt_sent":False,"tool_dispatch":False,**extra}
    (out/"receipt.json").write_text(json.dumps(receipt,indent=2)+"\n",encoding="utf-8")
    print("R81_ACP_SESSION_"+result+" stage="+stage,flush=True)
def main():
    out=Path(sys.argv[1]).resolve();out.mkdir(parents=True,exist_ok=True)
    require(os.geteuid()!=0,"ROOT_REFUSED")
    # sysfs can still reflect the namespace in which it was mounted.
    require({name for _, name in if_nameindex()}=={"lo"},"EXTERNAL_NETWORK_INTERFACE")
    root=Path.cwd()
    adapter=root/"node_modules/@agentclientprotocol/codex-acp"
    codex=root/"node_modules/@openai/codex"
    require(json.loads((adapter/"package.json").read_text())["version"]==ADAPTER,"ADAPTER_PIN")
    require(json.loads((codex/"package.json").read_text())["version"]==CODEX,"CODEX_PIN")
    lock=digest((root/"package-lock.json").read_bytes())
    with tempfile.TemporaryDirectory(prefix="sc81-acp-") as home:
        h=Path(home)
        env={"PATH":os.environ["PATH"],"HOME":home,"CODEX_HOME":str(h/"codex"),"XDG_CONFIG_HOME":str(h/"config"),
             "XDG_CACHE_HOME":str(h/"cache"),"NO_BROWSER":"1","LANG":"C.UTF-8"}
        for k in ("CODEX_HOME","XDG_CONFIG_HOME","XDG_CACHE_HOME"):Path(env[k]).mkdir(mode=0o700)
        cwd=h/"workspace";cwd.mkdir(mode=0o700)
        version=subprocess.run(["node",str(codex/"bin/codex.js"),"--version"],cwd=cwd,env=env,capture_output=True,timeout=15)
        require(version.returncode==0 and version.stdout.strip()==b"codex-cli 0.172.0","NATIVE_VERSION_PIN")
        entry=adapter/"dist/index.js"
        stage="initialize";r=None
        try:
            r=Rpc(entry,cwd,env)
            caps,err=initialize(r)
            if err:
                safe_receipt(out,stage,"BLOCKED",boundary=err,lock_sha256=lock);return 2
            if not caps.get("loadSession",False):
                safe_receipt(out,stage,"BLOCKED",boundary="LOAD_NOT_ADVERTISED",lock_sha256=lock);return 2
            stage="session_new"
            result,err=r.call("session/new",{"cwd":str(cwd),"mcpServers":[]})
            if err:
                safe_receipt(out,stage,"BLOCKED",boundary=err,load_advertised=True,lock_sha256=lock);return 2
            ident=result.get("sessionId")
            require(isinstance(ident,str) and 0<len(ident)<=256,"SESSION_ID_MISSING")
            ident_hash=digest(ident.encode())
            r.close();r=None
            stage="restart_initialize"
            r=Rpc(entry,cwd,env)
            caps2,err=initialize(r)
            if err or not caps2.get("loadSession",False):
                safe_receipt(out,stage,"BLOCKED",boundary=err or "LOAD_NOT_ADVERTISED",session_created=True,session_id_sha256=ident_hash,lock_sha256=lock);return 2
            stage="session_load"
            result,err=r.call("session/load",{"sessionId":ident,"cwd":str(cwd),"mcpServers":[]})
            if err:
                safe_receipt(out,stage,"BLOCKED",boundary=err,session_created=True,session_id_sha256=ident_hash,lock_sha256=lock);return 2
            if "sessionId" in result: require(result["sessionId"]==ident,"RETURNED_DIFFERENT_SESSION")
            stage="unknown_session_negative"
            wrong=str(uuid.uuid4())
            require(wrong!=ident,"NEGATIVE_ID_COLLISION")
            bad,err=r.call("session/load",{"sessionId":wrong,"cwd":str(cwd),"mcpServers":[]})
            require(bad is None and err is not None,"UNKNOWN_SESSION_ACCEPTED")
            r.close();r=None
            safe_receipt(out,"complete","PASS",session_created=True,adapter_restarted=True,load_advertised=True,
                         same_session_load_response=True,unknown_session_refused=True,unknown_session_error=err,
                         session_id_sha256=ident_hash,lock_sha256=lock,clean_eof=True,
                         history_replay="NOT_TESTED",production_authority=False)
            return 0
        except RuntimeError as e:
            category=str(e) if re.fullmatch(r"[A-Z0-9_]{1,80}",str(e)) else "FIXED_FAILURE"
            safe_receipt(out,stage,"BLOCKED" if category in ("RPC_DEADLINE","FRAME_LIMIT_OR_EOF","UNADMITTED_SERVER_REQUEST") else "FAIL",
                         boundary=category,lock_sha256=lock,production_authority=False)
            return 2
        except Exception as e:
            safe_receipt(out,stage,"FAIL",boundary=type(e).__name__,lock_sha256=lock,production_authority=False)
            return 2
        finally:
            if r is not None:r.cleanup()
if __name__=="__main__":
    try:sys.exit(main())
    except RuntimeError as e:
        print("R81_ACP_PRECONDITION_FAILED:"+str(e),file=sys.stderr)
        sys.exit(2)
