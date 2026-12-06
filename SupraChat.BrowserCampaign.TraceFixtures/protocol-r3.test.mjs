import assert from "node:assert/strict";
import {test} from "node:test";
import https from "node:https";
import {mkdtempSync,readFileSync,rmSync} from "node:fs";
import {tmpdir} from "node:os";
import {join} from "node:path";
import {spawnSync} from "node:child_process";
import {TextDecoder} from "node:util";
import {SyntheticTraceShape} from "./shape.mjs";

// Owned synthetic endpoint only. No actual provider/account/browser payloads.
// Compare fixture bytes locally; export only bounded classifications/counts.
const MAX_BYTES=8192;
const SENTINEL="SYNTHETIC_PRIVATE_SENTINEL";
const grade="OWNED_SYNTHETIC_ENDPOINT";
const delay=ms=>new Promise(resolve=>setTimeout(resolve,ms));
function frame(turn,seq,kind,text){
  const value=kind==="delta"?{turn,seq,kind,text}:{turn,seq,kind};
  return "id: "+seq+"\r\nevent: "+kind+"\r\ndata: "+JSON.stringify(value)+"\r\n\r\n";
}
class Observer {
  #decoder=new TextDecoder("utf-8",{fatal:true});
  #pending=""; #turn; #events=[]; #received=0; #seq=0;
  #state="empty"; #closed=false; #rendered=false; #failure=null; #text="";
  constructor(turn){if(!["A","B"].includes(turn))throw Error("fixture turn");this.#turn=turn;}
  #fail(reason){this.#failure??=reason;this.#state="unknown";this.#text="";this.#pending="";}
  chunk(bytes){
    if(this.#failure)return;
    if(this.#closed){this.#fail("late_chunk");return;}
    this.#received+=bytes.length;
    if(this.#received>MAX_BYTES){this.#fail("byte_limit");return;}
    try {this.#pending+=this.#decoder.decode(bytes,{stream:true});}
    catch {this.#fail("invalid_utf8");return;}
    this.#drain();
  }
  #drain(){
    for(;;){
      const boundary=/\r?\n\r?\n/.exec(this.#pending);
      if(!boundary||this.#failure)return;
      const record=this.#pending.slice(0,boundary.index);
      this.#pending=this.#pending.slice(boundary.index+boundary[0].length);
      this.#parse(record);
    }
  }
  #parse(record){
    if(this.#state==="end_seen"){this.#fail("post_end_frame");return;}
    let id=null,event=null;const data=[];
    for(const line of record.split(/\r?\n/)){
      if(line.startsWith(":"))continue;
      if(line.startsWith("id: ")&&id===null)id=line.slice(4);
      else if(line.startsWith("event: ")&&event===null)event=line.slice(7);
      else if(line.startsWith("data: "))data.push(line.slice(6));
      else {this.#fail("unsupported_fixture_field");return;}
    }
    let obj;
    try{obj=JSON.parse(data.join("\n"));}catch{this.#fail("invalid_json");return;}
    if(!obj||typeof obj!=="object"||Array.isArray(obj)||
       !Number.isSafeInteger(obj.seq)||obj.seq!==this.#seq+1||String(obj.seq)!==id||
       obj.turn!==this.#turn||obj.kind!==event||!["delta","done"].includes(event)||
       Object.keys(obj).sort().join(",")!==(event==="delta"?"kind,seq,text,turn":"kind,seq,turn")||
       (event==="delta"&&(typeof obj.text!=="string"||obj.text.length>1024))){
      this.#fail("frame_scope_sequence_or_schema");return;
    }
    if(this.#seq>=32){this.#fail("frame_limit");return;}
    this.#seq=obj.seq;
    this.#events.push({plane:"protocol",kind:event,sequence:obj.seq});
    if(event==="delta"){
      this.#text+=obj.text;this.#state="streaming";
      this.#events.push({plane:"client",kind:"delta_applied",sequence:obj.seq});
    }else{
      this.#state="end_seen";
      this.#events.push({plane:"client",kind:"end_seen",sequence:obj.seq});
    }
  }
  close(){
    if(this.#closed)return;
    this.#closed=true;
    if(!this.#failure){
      try{this.#pending+=this.#decoder.decode();}catch{this.#fail("invalid_utf8");}
      this.#drain();
      if(!this.#failure&&this.#pending.length)this.#fail("partial_frame");
      if(!this.#failure&&this.#state!=="end_seen")this.#fail("missing_end_marker");
    }
    this.#events.push({plane:"transport",kind:"closed"});
  }
  renderFixture(){
    // Not a real DOM observation; separately driven synthetic render oracle.
    if(this.#failure||!this.#closed||this.#state!=="end_seen")return false;
    if(!this.#rendered)this.#events.push({plane:"synthetic_render",kind:"ready"});
    this.#rendered=true;return true;
  }
  compareSyntheticText(expected){return this.#failure===null&&this.#text===expected;}
  receipt(){return {schema:"suprachat-protocol-fixture/v1",grade,turn:this.#turn,
    frames:this.#seq,bytes:this.#received,transport_closed:this.#closed,
    client_state:this.#state,synthetic_render_ready:this.#rendered&&!this.#failure,
    failure:this.#failure,events:this.#events.map(e=>({...e})),
    host_delivery:"UNKNOWN",host_awaiting_user:"UNKNOWN",real_dom_observed:false,
    completeness:"UNKNOWN"};}
}

const reqBody=turn=>Buffer.from(JSON.stringify({turn,fixture:SENTINEL}));
const textA="Grüße ไทย "+SENTINEL;
const textB="อื่น ๆ "+SENTINEL;
const bodies={
  "/A":Buffer.from(frame("A",1,"delta",textA)+frame("A",2,"done")),
  "/B":Buffer.from(frame("B",1,"delta",textB)+frame("B",2,"done")),
  "/partial":Buffer.from(frame("A",1,"delta",textA)),
};
async function fixture(t){
  const dir=mkdtempSync(join(tmpdir(),"suprachat-r3-tls-"));
  t.after(()=>rmSync(dir,{recursive:true,force:true}));
  const keyPath=join(dir,"key.pem"),certPath=join(dir,"cert.pem");
  const keygen=spawnSync("openssl",["req","-x509","-newkey","rsa:2048","-nodes","-days","1",
    "-subj","/CN=localhost","-addext","subjectAltName=IP:127.0.0.1",
    "-keyout",keyPath,"-out",certPath],{stdio:"ignore",timeout:10000});
  assert.equal(keygen.status,0,"disposable TLS fixture certificate");
  const cert=readFileSync(certPath),key=readFileSync(keyPath);
  const witnessed=new Map();let concurrent=0,maxConcurrent=0;
  let releasePair;const pair=new Promise(resolve=>{releasePair=resolve;});
  const server=https.createServer({cert,key},async(req,res)=>{
    const chunks=[];let total=0;
    for await(const part of req){
      total+=part.length;
      if(total>MAX_BYTES){res.writeHead(413);res.end();return;}
      chunks.push(part);
    }
    const response=bodies[req.url];
    if(req.method!=="POST"||!response){res.writeHead(404);res.end();return;}
    const received=Buffer.concat(chunks);
    const turn=req.url==="/B"?"B":"A";
    if(!received.equals(reqBody(turn))){res.writeHead(400);res.end();return;}
    witnessed.set(req.url,{requestMatched:true,encrypted:req.socket.encrypted===true,
      responseBytes:response.length});
    concurrent++;maxConcurrent=Math.max(concurrent,maxConcurrent);
    try{
      if(req.url==="/A"||req.url==="/B"){
        if(witnessed.has("/A")&&witnessed.has("/B"))releasePair();
        await pair;
      }
      res.writeHead(200,{"content-type":"text/event-stream","cache-control":"no-store"});
      // Explicitly split source bytes (including inside UTF-8 where possible).
      const multibyte=response.findIndex(byte=>byte>=0xc0);
      const cut=multibyte>0?multibyte+1:Math.floor(response.length/2);
      res.write(response.subarray(0,cut));await delay(35);
      res.write(response.subarray(cut,cut+1));await delay(5);
      res.end(response.subarray(cut+1));
    }finally{concurrent--;}
  });
  await new Promise((resolve,reject)=>{server.once("error",reject);server.listen(0,"127.0.0.1",resolve);});
  t.after(async()=>{server.closeAllConnections();await new Promise(resolve=>server.close(resolve));});
  const port=server.address().port;
  return {port,cert,witnessed,overlap:()=>maxConcurrent};
}
function call(f,path,turn,trust=true){
  return new Promise((resolve,reject)=>{
    const observer=new Observer(turn);
    const bytes=reqBody(turn);
    const shape=new SyntheticTraceShape("https://127.0.0.1:"+f.port,32);
    const cap=shape.session();shape.enable(cap,true);
    const origin="https://127.0.0.1:"+f.port+path,requestId="synthetic-"+turn;
    const project=(name,fields={})=>shape.ingest(cap,name,JSON.stringify({requestId,...fields}));
    const request=https.request({hostname:"127.0.0.1",port:f.port,path,method:"POST",
      ca:trust?f.cert:undefined,rejectUnauthorized:true,agent:false,
      headers:{"content-type":"application/json","content-length":bytes.length}},res=>{
      const actual=[];let n=0;const tlsAuthorized=res.socket.authorized&&res.socket.encrypted;
      project("responseReceived",{response:{url:origin,status:res.statusCode}});
      res.on("data",part=>{
        n+=part.length;if(n>MAX_BYTES){request.destroy(Error("bounded fixture"));return;}
        actual.push(part);observer.chunk(part);
        project("dataReceived",{dataLength:part.length});
      });
      res.on("error",reject);
      res.on("end",()=>{
        observer.close();project("loadingFinished");
        const projection=shape.snapshot(cap);shape.revoke(cap);
        resolve({observer,status:res.statusCode,tlsAuthorized,
          responseMatched:Buffer.concat(actual).equals(bodies[path]),shape:projection});
      });
    });
    request.setTimeout(3000,()=>request.destroy(Error("fixture timeout")));
    request.on("error",reject);
    project("requestWillBeSent",{request:{url:origin}});
    request.end(bytes);
  });
}

test("actual owned HTTPS concurrent A/B plaintext and independent client/render state",async t=>{
  const f=await fixture(t);
  const [a,b]=await Promise.all([call(f,"/A","A"),call(f,"/B","B")]);
  assert.ok(f.overlap()>=2,"concurrent stream witness");
  for(const [result,path,expected] of [[a,"/A",textA],[b,"/B",textB]]){
    assert.equal(result.status,200);assert.ok(result.tlsAuthorized);
    assert.ok(f.witnessed.get(path).requestMatched&&f.witnessed.get(path).encrypted);
    assert.ok(result.responseMatched,"byte equality at client endpoint");
    assert.ok(result.observer.compareSyntheticText(expected),"decoded fixture equality");
    const before=result.observer.receipt();
    assert.equal(before.client_state,"end_seen");assert.equal(before.synthetic_render_ready,false);
    assert.equal(before.host_delivery,"UNKNOWN");
    assert.equal(before.host_awaiting_user,"UNKNOWN");
    assert.ok(result.observer.renderFixture());
    const after=result.observer.receipt();
    assert.equal(after.synthetic_render_ready,true);
    assert.equal(after.real_dom_observed,false);
    assert.deepEqual(after.events.map(e=>e.plane+":"+e.kind),[
      "protocol:delta","client:delta_applied","protocol:done","client:end_seen",
      "transport:closed","synthetic_render:ready"]);
    assert.equal(result.shape.grade,"SYNTHETIC_ONLY"); // derived fixture shape, not CDP capture
    const safe=JSON.stringify({after,shape:result.shape});
    assert.ok(!safe.includes(SENTINEL)&&!safe.includes("127.0.0.1")&&!safe.includes(textA));
  }
  const partial=await call(f,"/partial","A");
  assert.ok(partial.responseMatched);
  assert.equal(partial.observer.receipt().failure,"missing_end_marker");
  assert.equal(partial.observer.receipt().transport_closed,true);
  assert.equal(partial.observer.renderFixture(),false);
  await assert.rejects(call(f,"/A","A",false)); // normal trust failure; no bypass
});
test("deterministic bytewise UTF-8/CRLF and multi-line fixture JSON",()=>{
  const o=new Observer("A");
  const multi='id: 1\r\nevent: delta\r\ndata: {"turn":"A","seq":1,\r\ndata: "kind":"delta","text":"ไทย"}\r\n\r\n';
  const all=Buffer.from(multi+frame("A",2,"done"));
  for(const byte of all)o.chunk(Buffer.from([byte]));
  assert.ok(o.compareSyntheticText("ไทย"));assert.equal(o.renderFixture(),false);
  o.close();assert.ok(o.renderFixture());
});
test("adverse frames: wrong scope, replay, sequence gap, malformed, missing, late, limits",()=>{
  const cases=[
    ["wrong turn",Buffer.from(frame("B",1,"delta","x")),"frame_scope_sequence_or_schema"],
    ["replay",Buffer.from(frame("A",1,"delta","x")+frame("A",1,"delta","x")),"frame_scope_sequence_or_schema"],
    ["gap",Buffer.from(frame("A",2,"done")),"frame_scope_sequence_or_schema"],
    ["malformed",Buffer.from("id: 1\nevent: delta\ndata: {broken}\n\n"),"invalid_json"],
    ["partial",Buffer.from("id: 1\nevent: done"),"partial_frame"],
    ["post-end",Buffer.from(frame("A",1,"done")+frame("A",2,"done")),"post_end_frame"],
    ["invalid utf8",Buffer.from([0xc3,0x28]),"invalid_utf8"],
    ["oversize",Buffer.alloc(MAX_BYTES+1,0x41),"byte_limit"],
    ["extra field",Buffer.from('id: 1\nevent: done\ndata: {"turn":"A","seq":1,"kind":"done","secret":"'+SENTINEL+'"}\n\n'),"frame_scope_sequence_or_schema"],
    ["empty",Buffer.alloc(0),"missing_end_marker"]
  ];
  for(const [label,bytes,expected] of cases){
    const o=new Observer("A");o.chunk(bytes);o.close();
    assert.equal(o.receipt().failure,expected,label);
    assert.equal(o.renderFixture(),false,label);
    assert.equal(o.receipt().host_awaiting_user,"UNKNOWN",label);
    assert.ok(!JSON.stringify(o.receipt()).includes(SENTINEL));
  }
});
