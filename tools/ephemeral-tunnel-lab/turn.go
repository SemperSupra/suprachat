package tunnelexperiment

import (
 "bytes"
 "encoding/json"
 "errors"
 "fmt"
 "io"
 "regexp"
 "strings"
 "sync"
)

const maxTurnEvents = 32
var syntheticID = regexp.MustCompile(`^[A-Za-z0-9._-]{1,48}$`)

type syntheticTurn struct {
 Host string
 UI string
 Prepared bool
 ClientSeq int
 HostSeq int
 Count int
 Seen map[string]string
}

// The state lives only in the disposable runner. It is not a DLE, session
// authority, authenticated ChatGPT hook, or production event journal.
type turnStore struct {
 gate sync.Mutex
 turns map[string]*syntheticTurn
}

type turnInput struct {
 Turn string `json:"turn"`
 EventID string `json:"event_id"`
 Sequence int `json:"sequence"`
 Event string `json:"event"`
}
type turnLookup struct {Turn string `json:"turn"`}
func decodeStrict(raw json.RawMessage, target any) error {
 if len(raw)==0 {return errors.New("missing parameters")}
 d:=json.NewDecoder(bytes.NewReader(raw));d.DisallowUnknownFields()
 if err:=d.Decode(target);err!=nil{return err}
 var trailing any
 if d.Decode(&trailing)!=io.EOF{return errors.New("extra input")}
 return nil
}
func (s *Server) syntheticTurnCall(role, name string, raw json.RawMessage)(map[string]any,error){
 s.turns.gate.Lock()
 defer s.turns.gate.Unlock()
 if name=="lab.turn.read" {
  var q turnLookup
  if err:=decodeStrict(raw,&q);err!=nil{return nil,err}
  if q.Turn!="A" && q.Turn!="B" {return nil,errors.New("unknown fixture turn")}
  t:=s.turns.turns[q.Turn]
  return viewTurn(q.Turn,t),nil
 }
 if name!="lab.turn.record" {return nil,errors.New("unknown tool")}
 var q turnInput
 if err:=decodeStrict(raw,&q);err!=nil{return nil,err}
 if q.Turn!="A" && q.Turn!="B" || !syntheticID.MatchString(q.EventID) ||
  q.Sequence<1 || q.Sequence>maxTurnEvents {return nil,errors.New("invalid fixture event")}
 isHost:=strings.HasPrefix(q.Event,"host.")
 if isHost && role!="fixture-host" {return nil,errors.New("host fixture event requires fixture host")}
 if !isHost && role!="observer" {return nil,errors.New("client event requires observer")}
 t:=s.turns.turns[q.Turn]
 if t==nil {t=&syntheticTurn{Host:"unknown",UI:"unknown",Seen:map[string]string{}}}
 fingerprint:=fmt.Sprintf("%s:%d:%s",role,q.Sequence,q.Event)
 if old,ok:=t.Seen[q.EventID];ok {
  if old!=fingerprint{return nil,errors.New("event identifier conflict")}
  return map[string]any{"turn":q.Turn,"disposition":"DUPLICATE","event_count":t.Count,"host_phase":t.Host,"ui_phase":t.UI,"awaiting_user":t.Host=="awaiting_user","evidence_class":"SYNTHETIC_FIXTURE_ONLY"},nil
 }
 if t.Count>=maxTurnEvents {return nil,errors.New("event limit reached")}
 lastSeq:=t.ClientSeq
 if isHost {lastSeq=t.HostSeq}
 if q.Sequence!=lastSeq+1 {return nil,errors.New("sequence gap or stale")}
 nextHost,nextUI,nextPrepared:=t.Host,t.UI,t.Prepared
 switch q.Event {
 case "ui.input_submitted":
  if isHost {return nil,errors.New("source mismatch")}
  nextUI="input_submitted"
 case "ui.assistant_first_visible":
  if isHost {return nil,errors.New("source mismatch")}
  nextUI="assistant_visible"
 case "ui.composer_ready":
  if isHost {return nil,errors.New("source mismatch")}
  nextUI="composer_ready"
 case "assistant.reply_prepared":
  if isHost {return nil,errors.New("source mismatch")}
  nextPrepared=true
 case "host.input_accepted":
  if !isHost || t.Host!="unknown" {return nil,errors.New("host state mismatch")}
  nextHost="accepted"
 case "host.processing_started":
  if !isHost || t.Host!="accepted" {return nil,errors.New("host state mismatch")}
  nextHost="processing"
 case "host.generation_completed":
  if !isHost || t.Host!="processing" {return nil,errors.New("host state mismatch")}
  nextHost="generated"
 case "host.reply_delivered":
  if !isHost || t.Host!="generated" {return nil,errors.New("host state mismatch")}
  nextHost="delivered"
 case "host.awaiting_user":
  if !isHost || t.Host!="delivered" {return nil,errors.New("host state mismatch")}
  nextHost="awaiting_user"
 default:return nil,errors.New("unsupported fixture event")
 }
 t.Host=nextHost;t.UI=nextUI;t.Prepared=nextPrepared
 if isHost{t.HostSeq=q.Sequence}else{t.ClientSeq=q.Sequence}
 t.Seen[q.EventID]=fingerprint;t.Count++
 s.turns.turns[q.Turn]=t
 view:=viewTurn(q.Turn,t)
 view["disposition"]="APPLIED"
 return view,nil
}
func viewTurn(id string,t *syntheticTurn) map[string]any {
 m:=map[string]any{
  "turn":id,"schema":"oec-synthetic-turn/v1","evidence_class":"SYNTHETIC_FIXTURE_ONLY",
  "host_phase":"unknown","ui_phase":"unknown","assistant_reply_prepared":false,
  "awaiting_user":false,"event_count":0,"host_attestation":"NOT_A_REAL_CHATGPT_HOST",
  "complete_external_jobs":"NOT_OBSERVED",
 }
 if t!=nil {m["host_phase"]=t.Host;m["ui_phase"]=t.UI;m["assistant_reply_prepared"]=t.Prepared;m["awaiting_user"]=t.Host=="awaiting_user";m["event_count"]=t.Count}
 return m
}
