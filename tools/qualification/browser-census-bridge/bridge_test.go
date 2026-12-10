package bridge

import (
	"encoding/json"
	"fmt"
	"strings"
	"testing"
	"time"
)

var fixedNow = time.Date(2026, 12, 9, 7, 0, 0, 0, time.UTC)

func fixedScope() Scope {
	return Scope{
		SessionAlias:  "11111111-1111-4111-8111-111111111111",
		HostRunAlias:  "22222222-2222-4222-8222-222222222222",
		ProducerAlias: "33333333-3333-4333-8333-333333333333",
		Engine:        "chromium", Profile: "restricted", SourceClass: "PUBLIC_SYNTHETIC",
		SourceRevision: strings.Repeat("a", 40), ObservedAtUTC: fixedNow.Add(-time.Second),
	}
}

func publicFixture() censusReport {
	return censusReport{Schema: CensusSchema, Handling: "IN_PAGE_ONLY_NO_EXPORT",
		Interpretation: "API presence does not establish function, policy permission, persistence or cross-origin control.",
		Runs:           censusRuns{Inventory: 1, Active: 1, Storage: 1},
		Features: []censusFeature{
			{ID: "dom_elements", Group: "DOM, accessibility & CSS", Label: "DOM element creation", API: "document.createElement", Mode: "active", Status: "VERIFIED", Evidence: "SYNTHETIC_FUNCTIONAL_TEST"},
			{ID: "fetch_same_origin", Mode: "active", Status: "VERIFIED", Evidence: "SYNTHETIC_FUNCTIONAL_TEST"},
			{ID: "websocket", Mode: "presence", Status: "PRESENT", Evidence: "API_PRESENCE"},
			{ID: "webgpu", Mode: "presence", Status: "PRESENT", Evidence: "API_PRESENCE"},
			{ID: "webgl2", Mode: "active", Status: "VERIFIED", Evidence: "SYNTHETIC_FUNCTIONAL_TEST"},
			{ID: "session_storage", Mode: "storage", Status: "VERIFIED", Evidence: "OPT_IN_TEMPORARY_STORAGE_TEST"},
			{ID: "secure_context", Mode: "state", Status: "ENABLED", Evidence: "READ_ONLY_OBSERVATION"},
			{ID: "service_worker_register", Mode: "manual", Status: "POLICY_GATED", Evidence: "NOT_TESTED"},
			{ID: "wasm_shared_memory", Mode: "active", Status: "UNAVAILABLE", Evidence: "API_PRESENCE"},
			{ID: "event_source", Mode: "presence", Status: "NOT_RUN", Evidence: "NOT_TESTED"},
		},
	}
}
func serializeFixture(r censusReport) []byte {
	r.Total = len(r.Features)
	b, e := json.Marshal(r)
	if e != nil {
		panic(e)
	}
	return b
}
func projectFixture(t *testing.T, data []byte, scope Scope) Readout {
	t.Helper()
	r, err := Project(data, scope, fixedNow, time.Minute)
	if err != nil {
		t.Fatalf("project fixture: %v", err)
	}
	return r
}
func rejectFixture(t *testing.T, data []byte, scope Scope) {
	t.Helper()
	if _, err := Project(data, scope, fixedNow, time.Minute); err == nil {
		t.Fatal("malformed or untrusted evidence accepted")
	}
}
func current(r Readout, id string) FeatureResult {
	for _, f := range r.Features {
		if f.ID == id {
			return f
		}
	}
	panic(id)
}
func candidate(r Readout, name string) Candidate {
	for _, f := range r.Candidates {
		if f.Primitive == name {
			return f
		}
	}
	panic(name)
}

func TestPublicContractEvidenceGrades(t *testing.T) {
	r := projectFixture(t, serializeFixture(publicFixture()), fixedScope())
	if r.Schema != ProjectionSchema || r.CensusSchema != CensusSchema || r.Freshness != "FRESH" || len(r.Features) != 10 {
		t.Fatalf("unexpected projection %#v", r)
	}
	if r.EvidenceGrade != "CALLER_SUPPLIED_NOT_ATTESTED" || r.Completeness != "UNKNOWN" || r.CanAuthorizeEffects || r.CanProbeProtectedRuntime || r.ProvesPersistence || r.ProvesManagedBrowser {
		t.Fatal("capability report invented trust/effects/persistence")
	}
	if current(r, "websocket").Current != "EXPOSED_ONLY" || candidate(r, "WEBSOCKET_API_WITNESS").Qualification != "API_SURFACE_ONLY" {
		t.Fatal("WebSocket surface promoted to functional transport")
	}
	if current(r, "webgpu").Current != "EXPOSED_ONLY" {
		t.Fatal("WebGPU API promoted to GPU workload")
	}
	if current(r, "webgl2").Current != "BOUNDED_SYNTHETIC_PRIMITIVE" {
		t.Fatal("fixture result lost")
	}
	if candidate(r, "WEBGL2_SYNTHETIC_RENDERER").Authority != "NONE" {
		t.Fatal("actuator was authorized")
	}
	if current(r, "secure_context").Current != "EXPOSED_ONLY" {
		t.Fatal("flag promoted to behavior")
	}
	if current(r, "event_source").Current != "UNKNOWN_NOT_QUALIFIED" {
		t.Fatal("NOT_RUN promoted to network availability")
	}
	if r.ProvesPersistence || candidate(r, "TEMPORARY_SESSION_STORAGE").Qualification != "SYNTHETIC_PRIMITIVE_ONLY" {
		t.Fatal("temporary storage became durable")
	}
}

// The exact public BrowserParity v1 donor uses three distinct CSS.supports
// probe modes. They demonstrate API/CSS surface presence only, never workload
// functionality, and may not be reassigned to arbitrary feature identifiers.
func TestPublicDonorCSSPresenceModes(t *testing.T) {
	css := []struct{ id, mode string }{
		{"css_grid", "css_grid"},
		{"css_container_queries", "css_container"},
		{"css_has_selector", "css_has"},
	}
	f := publicFixture()
	for _, c := range css {
		f.Features = append(f.Features, censusFeature{
			ID: c.id, Mode: c.mode, Status: "PRESENT", Evidence: "API_PRESENCE",
		})
	}
	r := projectFixture(t, serializeFixture(f), fixedScope())
	for _, c := range css {
		got := current(r, c.id)
		if got.Current != "EXPOSED_ONLY" || got.EvidenceClass != "API_PRESENCE_ONLY" {
			t.Fatalf("CSS surface falsely promoted to functional test: %s", c.id)
		}
	}
	if r.CanAuthorizeEffects || r.ProvesManagedBrowser || r.ProvesPersistence {
		t.Fatal("CSS presence authorized a host effect or managed runtime")
	}
	for _, c := range css {
		t.Run(c.id+"-unknown", func(t *testing.T) {
			v := publicFixture()
			v.Features = append(v.Features, censusFeature{
				ID: c.id, Mode: c.mode, Status: "NOT_RUN", Evidence: "NOT_TESTED",
			})
			out := projectFixture(t, serializeFixture(v), fixedScope())
			if current(out, c.id).Current != "UNKNOWN_NOT_QUALIFIED" {
				t.Fatal("untested CSS capability became available")
			}
		})
		t.Run(c.id+"-forged-verified", func(t *testing.T) {
			v := publicFixture()
			v.Features = append(v.Features, censusFeature{
				ID: c.id, Mode: c.mode, Status: "VERIFIED", Evidence: "SYNTHETIC_FUNCTIONAL_TEST",
			})
			rejectFixture(t, serializeFixture(v), fixedScope())
		})
		t.Run(c.id+"-wrong-presence-mode", func(t *testing.T) {
			v := publicFixture()
			v.Features = append(v.Features, censusFeature{
				ID: c.id, Mode: "presence", Status: "PRESENT", Evidence: "API_PRESENCE",
			})
			rejectFixture(t, serializeFixture(v), fixedScope())
		})
		t.Run(c.id+"-mode-hijack", func(t *testing.T) {
			v := publicFixture()
			v.Features[0].Mode = c.mode
			v.Features[0].Status = "PRESENT"
			v.Features[0].Evidence = "API_PRESENCE"
			rejectFixture(t, serializeFixture(v), fixedScope())
		})
	}
}

func TestStaleAndGapDoNotPromoteFeatures(t *testing.T) {
	input := serializeFixture(publicFixture())
	scope := fixedScope()
	stale := scope
	stale.ObservedAtUTC = fixedNow.Add(-90 * time.Second)
	r := projectFixture(t, input, stale)
	if r.Freshness != "STALE" || current(r, "fetch_same_origin").Current != "UNKNOWN_STALE" || candidate(r, "SAME_ORIGIN_SYNTHETIC_FETCH").Qualification != "NOT_QUALIFIED" {
		t.Fatal("stale observation promoted")
	}
	gap := scope
	gap.CaptureGap = true
	r = projectFixture(t, input, gap)
	if r.Freshness != "GAP" || current(r, "webgl2").Current != "UNKNOWN_GAP" || candidate(r, "WEBGL2_SYNTHETIC_RENDERER").Qualification != "NOT_QUALIFIED" {
		t.Fatal("capture gap promoted")
	}
}

func TestManagedBrowserAlwaysUnattested(t *testing.T) {
	scope := fixedScope()
	scope.SourceClass = "MANAGED_UNATTESTED"
	scope.Engine = "unknown"
	scope.Profile = "unknown"
	r := projectFixture(t, serializeFixture(publicFixture()), scope)
	if r.ProvesManagedBrowser || r.CanProbeProtectedRuntime || r.CanAuthorizeEffects || r.EvidenceGrade != "CALLER_SUPPLIED_NOT_ATTESTED" {
		t.Fatal("caller-supplied managed labels became host attestation")
	}
}

func TestPrivacyNoRawMetadataEcho(t *testing.T) {
	f := publicFixture()
	f.Features[0].Label = "PRIVATE_PROMPT_OR_ACCOUNT_MARKER"
	f.Features[0].Group = "SECRET_GROUP"
	f.Features[0].API = "https://private.example/path?token=credential"
	f.Features[0].Reason = "RAW_SESSION_COOKIE_DO_NOT_EMIT"
	r := projectFixture(t, serializeFixture(f), fixedScope())
	blob, err := json.Marshal(r)
	if err != nil {
		t.Fatal(err)
	}
	for _, v := range []string{"PRIVATE_PROMPT", "SECRET_GROUP", "private.example", "RAW_SESSION_COOKIE"} {
		if strings.Contains(string(blob), v) {
			t.Fatalf("unexpected raw metadata export: %s", v)
		}
	}
}

func TestCanonicalDeterminism(t *testing.T) {
	f := publicFixture()
	r1 := projectFixture(t, serializeFixture(f), fixedScope())
	for i, j := 0, len(f.Features)-1; i < j; i, j = i+1, j-1 {
		f.Features[i], f.Features[j] = f.Features[j], f.Features[i]
	}
	r2 := projectFixture(t, serializeFixture(f), fixedScope())
	x, _ := json.Marshal(r1)
	y, _ := json.Marshal(r2)
	if string(x) != string(y) {
		t.Fatal("source enumeration order changed normalized result")
	}
}

func TestRefuseMalformedEvidence(t *testing.T) {
	base := publicFixture()
	cases := map[string]func(*censusReport){
		"bad-schema":                 func(f *censusReport) { f.Schema = "other" },
		"export-policy":              func(f *censusReport) { f.Handling = "UPLOAD_AUTOMATICALLY" },
		"duplicate-feature":          func(f *censusReport) { f.Features = append(f.Features, f.Features[0]) },
		"bad-id":                     func(f *censusReport) { f.Features[0].ID = "user@example.com" },
		"bad-status":                 func(f *censusReport) { f.Features[0].Status = "CAUSAL_VERIFIED" },
		"present-verified":           func(f *censusReport) { f.Features[2].Status = "VERIFIED" },
		"verification-from-presence": func(f *censusReport) { f.Features[0].Evidence = "API_PRESENCE" },
		"missing-active-rep":         func(f *censusReport) { f.Runs.Active = 0 },
		"unconsented-storage":        func(f *censusReport) { f.Runs.Storage = 0 },
		"storage-as-permanent":       func(f *censusReport) { f.Features[5].Evidence = "PERSISTENCE_VERIFIED" },
		"bad-state":                  func(f *censusReport) { f.Features[6].Evidence = "API_PRESENCE" },
		"manual-run":                 func(f *censusReport) { f.Features[7].Status = "VERIFIED" },
		"unknown-mode":               func(f *censusReport) { f.Features[0].Mode = "credential_capture" },
		"invalid-counter":            func(f *censusReport) { f.Runs.Inventory = -1 },
	}
	for name, change := range cases {
		t.Run(name, func(t *testing.T) {
			f := base
			f.Features = append([]censusFeature(nil), base.Features...)
			change(&f)
			rejectFixture(t, serializeFixture(f), fixedScope())
		})
	}
	t.Run("total-mismatch", func(t *testing.T) {
		blob := serializeFixture(base)
		blob = []byte(strings.Replace(string(blob), `"total":10`, `"total":11`, 1))
		rejectFixture(t, blob, fixedScope())
	})
	t.Run("oversize", func(t *testing.T) { rejectFixture(t, []byte(strings.Repeat("x", MaxInputBytes+1)), fixedScope()) })
	t.Run("extra-field", func(t *testing.T) {
		blob := serializeFixture(base)
		blob = []byte(strings.Replace(string(blob), `"total":10`, `"unknown_person":"secret","total":10`, 1))
		rejectFixture(t, blob, fixedScope())
	})
	t.Run("duplicate-json-field", func(t *testing.T) {
		blob := serializeFixture(base)
		blob = []byte(strings.Replace(string(blob), `"schema":"`+CensusSchema+`"`, `"schema":"`+CensusSchema+`","schema":"UNTRUSTED"`, 1))
		rejectFixture(t, blob, fixedScope())
	})
	t.Run("duplicate-nested-field", func(t *testing.T) {
		blob := serializeFixture(base)
		blob = []byte(strings.Replace(string(blob), `"status":"VERIFIED"`, `"status":"VERIFIED","status":"PRESENT"`, 1))
		rejectFixture(t, blob, fixedScope())
	})
	t.Run("trailing-json", func(t *testing.T) { rejectFixture(t, append(serializeFixture(base), []byte(`{}`)...), fixedScope()) })
	t.Run("too-many-features", func(t *testing.T) {
		f := base
		f.Features = make([]censusFeature, 201)
		for i := range f.Features {
			f.Features[i] = censusFeature{ID: fmt.Sprintf("feature_%03d", i), Mode: "presence", Status: "NOT_RUN", Evidence: "NOT_TESTED"}
		}
		rejectFixture(t, serializeFixture(f), fixedScope())
	})
}

func TestRejectFalseScope(t *testing.T) {
	data := serializeFixture(publicFixture())
	s := fixedScope()
	cases := map[string]func(*Scope){
		"no-host-run":             func(s *Scope) { s.HostRunAlias = "" },
		"forged-empty-host-run":   func(s *Scope) { s.HostRunAlias = "00000000-0000-0000-0000-000000000000" },
		"overlapping-session-run": func(s *Scope) { s.HostRunAlias = s.SessionAlias },
		"nonhex-revision":         func(s *Scope) { s.SourceRevision = "not-a-git-commit" },
		"foreign-engine":          func(s *Scope) { s.Engine = "menlo-proven" },
		"privileged-source":       func(s *Scope) { s.SourceClass = "AUTHORIZED" },
		"future-timestamp":        func(s *Scope) { s.ObservedAtUTC = fixedNow.Add(time.Second) },
		"no-timestamp":            func(s *Scope) { s.ObservedAtUTC = time.Time{} },
	}
	for name, mutate := range cases {
		t.Run(name, func(t *testing.T) { x := s; mutate(&x); rejectFixture(t, data, x) })
	}
	if _, err := Project(data, s, fixedNow, 6*time.Minute); err == nil {
		t.Fatal("unbounded freshness accepted")
	}
}

func TestAll100RecordsBounded(t *testing.T) {
	ids := strings.Fields(canonicalFeatureCatalog)
	if len(ids) != 100 || len(canonicalFeatureIDs) != len(ids) {
		t.Fatal("expected 100 distinct catalog IDs")
	}
	f := publicFixture()
	f.Features = nil
	for _, id := range ids {
		mode := "presence"
		switch id {
		case "css_grid":
			mode = "css_grid"
		case "css_container_queries":
			mode = "css_container"
		case "css_has_selector":
			mode = "css_has"
		default:
			if expected, ok := candidateFeatureModes[id]; ok {
				mode = expected
			}
		}
		f.Features = append(f.Features, censusFeature{ID: id, Mode: mode, Status: "NOT_RUN", Evidence: "NOT_TESTED"})
	}
	r := projectFixture(t, serializeFixture(f), fixedScope())
	if len(r.Features) != 100 || r.UnknownFeatureCount != 0 || r.CanAuthorizeEffects || r.Completeness != "UNKNOWN" {
		t.Fatal("100-row census was not bounded or invented authority")
	}
}

func TestUnknownFeatureIDsAreCountedWithoutEcho(t *testing.T) {
	f := publicFixture()
	known := len(f.Features)
	advisory := censusFeature{ID: "unlisted_fixture", Mode: "presence", Status: "NOT_RUN", Evidence: "NOT_TESTED"}
	f.Features = append(f.Features, advisory)
	r := projectFixture(t, serializeFixture(f), fixedScope())
	encoded, err := json.Marshal(r)
	if err != nil {
		t.Fatal(err)
	}
	if len(r.Features) != known || r.UnknownFeatureCount != 1 || r.CanAuthorizeEffects || strings.Contains(string(encoded), advisory.ID) {
		t.Fatal("unknown ID was emitted or received authority")
	}
	advisory.Evidence = "API_PRESENCE"
	f.Features = []censusFeature{advisory}
	if _, err := Project(serializeFixture(f), fixedScope(), fixedNow, time.Minute); err == nil || err.Error() != "CONTRADICTORY_FEATURE_EVIDENCE" {
		t.Fatal("contradictory input must return a fixed diagnostic")
	}
}

func TestParseScopeStrict(t *testing.T) {
	b, err := json.Marshal(fixedScope())
	if err != nil {
		t.Fatal(err)
	}
	parsed, err := ParseScope(b)
	if err != nil || parsed.SessionAlias != fixedScope().SessionAlias {
		t.Fatalf("valid scope refused: %v", err)
	}
	if _, err := ParseScope([]byte(strings.Replace(string(b), `"session_alias":`, `"session_alias":"override","session_alias":`, 1))); err == nil {
		t.Fatal("duplicate scope key accepted")
	}
	if _, err := ParseScope([]byte(strings.Replace(string(b), `"engine":`, `"unknown_person":"secret","engine":`, 1))); err == nil {
		t.Fatal("unknown sensitive scope key accepted")
	}
	if _, err := ParseScope([]byte(strings.Repeat("a", 4097))); err == nil {
		t.Fatal("overlarge scope accepted")
	}
}

func TestOffsetTimeRefused(t *testing.T) {
	s := fixedScope()
	s.ObservedAtUTC = s.ObservedAtUTC.In(time.FixedZone("local", 3600))
	rejectFixture(t, serializeFixture(publicFixture()), s)
}
