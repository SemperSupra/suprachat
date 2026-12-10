package main

import (
    "encoding/json"
    "os"
    "os/exec"
    "path/filepath"
    "strings"
    "testing"
    "time"

    bridge "github.com/SemperSupra/suprachat/tools/qualification/browser-census-bridge"
)

func TestNativeCLIExplicitNoNetworkAndNoSecrets(t *testing.T) {
    root:=t.TempDir()
    reportFile:=filepath.Join(root,"public-synthetic.json")
    scopeFile:=filepath.Join(root,"caller-asserted-scope.json")
    report:=map[string]any{
        "schema":bridge.CensusSchema,"handling":"IN_PAGE_ONLY_NO_EXPORT",
        "interpretation":"Public synthetic fixture only; no work runtime inspected",
        "total":2,"runs":map[string]int{"inventory":1,"active":1,"storage":0},
        "features":[]map[string]string{
            {"id":"dom_elements","mode":"active","status":"VERIFIED","evidence":"SYNTHETIC_FUNCTIONAL_TEST","label":"SECRET_TEXT_NOT_OUTPUT"},
            {"id":"websocket","mode":"presence","status":"PRESENT","evidence":"API_PRESENCE"},
        },
    }
    scope:=bridge.Scope{
        SessionAlias:"11111111-1111-4111-8111-111111111111",
        HostRunAlias:"22222222-2222-4222-8222-222222222222",
        ProducerAlias:"33333333-3333-4333-8333-333333333333",
        Engine:"chromium",Profile:"restricted",SourceClass:"PUBLIC_SYNTHETIC",
        SourceRevision:strings.Repeat("a",40),ObservedAtUTC:time.Now().UTC().Add(-time.Second),
    }
    b,err:=json.Marshal(report);if err!=nil{t.Fatal(err)}
    if err:=os.WriteFile(reportFile,b,0600);err!=nil{t.Fatal(err)}
    b,err=json.Marshal(scope);if err!=nil{t.Fatal(err)}
    if err:=os.WriteFile(scopeFile,b,0600);err!=nil{t.Fatal(err)}
    cmd:=exec.Command("go","run",".","-report",reportFile,"-scope",scopeFile)
    cmd.Env=append(os.Environ(),"GOPROXY=off","GOSUMDB=off","GOTOOLCHAIN=local")
    out,err:=cmd.CombinedOutput();if err!=nil{t.Fatalf("offline CLI invocation failed: %v: %s",err,string(out))}
    var result bridge.Readout
    if err:=json.Unmarshal(out,&result);err!=nil{t.Fatalf("invalid machine readout: %v: %s",err,string(out))}
    if result.Schema!=bridge.ProjectionSchema||result.CanAuthorizeEffects||result.ProvesManagedBrowser||len(result.Features)!=2{t.Fatal("wrong CLI bridge contract")}
    if strings.Contains(string(out),"SECRET_TEXT_NOT_OUTPUT")||strings.Contains(string(out),"Public synthetic fixture only"){t.Fatal("raw report metadata escaped")}
    // Missing explicit files must be refused; there is no ambient capture.
    deny:=exec.Command("go","run",".")
    if err:=deny.Run();err==nil{t.Fatal("implicit browser sensing allowed")}
}
