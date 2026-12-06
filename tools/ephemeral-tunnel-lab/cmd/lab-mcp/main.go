package main
import (
 "flag"
 "fmt"
 "log"
 "os"
 "net/http"
 "github.com/SemperSupra/suprachat/tools/ephemeral-tunnel-lab"
)
func main(){
 addr:=flag.String("listen","127.0.0.1:18761","loopback-only local fixture port")
 flag.Parse()
 if *addr!="127.0.0.1:18761" {log.Fatal("fixed loopback fixture only")}
 token:=os.Getenv("OEC_LAB_TOKEN")
 hostToken:=os.Getenv("OEC_LAB_HOST_TOKEN")
 var h interface{ServeHTTP(http.ResponseWriter,*http.Request)}
 var err error
 if hostToken!="" {h,err=tunnelexperiment.HandlerWithFixtureHost(token,hostToken)} else {h,err=tunnelexperiment.Handler(token)}
 if err!=nil{log.Fatal(err)}
 fmt.Fprintln(os.Stderr,"OEC_LAB_MCP_READY scope=synthetic_only (no token, URL or raw payload logged)")
 log.Fatal(tunnelexperiment.HTTPServer(*addr,h).ListenAndServe())
}
