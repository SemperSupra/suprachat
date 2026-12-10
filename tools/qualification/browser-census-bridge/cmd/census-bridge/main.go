// census-bridge is an explicit, offline, evidence-only operator diagnostic.
// It reads caller-supplied files and prints only bounded normalized metadata.
package main

import (
	"encoding/json"
	"flag"
	"fmt"
	"io"
	"os"
	"time"

	bridge "github.com/SemperSupra/suprachat/tools/qualification/browser-census-bridge"
)

func readLimited(path string, limit int64) ([]byte, error) {
	f, err := os.Open(path)
	if err != nil {
		return nil, err
	}
	defer f.Close()
	data, err := io.ReadAll(io.LimitReader(f, limit+1))
	if err != nil {
		return nil, err
	}
	if int64(len(data)) > limit {
		return nil, fmt.Errorf("bounded input exceeded")
	}
	return data, nil
}

func main() {
	reportFile := flag.String("report", "", "explicit BrowserParity public-safe JSON report path")
	scopeFile := flag.String("scope", "", "explicit, untrusted scope assertion JSON file path")
	flag.Parse()
	if *reportFile == "" || *scopeFile == "" || flag.NArg() != 0 {
		fmt.Fprintln(os.Stderr, "refused: explicit -report and -scope files required; no automatic browser access")
		os.Exit(2)
	}
	input, err := readLimited(*reportFile, bridge.MaxInputBytes)
	if err != nil {
		fmt.Fprintln(os.Stderr, "refused: report unavailable or exceeds bound")
		os.Exit(2)
	}
	rawScope, err := readLimited(*scopeFile, 4096)
	if err != nil {
		fmt.Fprintln(os.Stderr, "refused: scope unavailable or exceeds bound")
		os.Exit(2)
	}
	scope, err := bridge.ParseScope(rawScope)
	if err != nil {
		fmt.Fprintln(os.Stderr, "refused: untrusted scope")
		os.Exit(2)
	}
	result, err := bridge.Project(input, scope, time.Now().UTC(), time.Minute)
	if err != nil {
		fmt.Fprintln(os.Stderr, "refused: unsupported or contradictory census evidence")
		os.Exit(2)
	}
	enc := json.NewEncoder(os.Stdout)
	enc.SetIndent("", "  ")
	if err := enc.Encode(result); err != nil {
		fmt.Fprintln(os.Stderr, "refused: output unavailable")
		os.Exit(2)
	}
}
