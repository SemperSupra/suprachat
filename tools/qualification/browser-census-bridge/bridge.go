// Package bridge evaluates public-safe BrowserParity census observations without
// extending authority, collecting browser state, or launching an actuator.
// This is an evidence-advisory consumer, not a sensor or a credential broker.
package bridge

import (
	"bytes"
	_ "embed"
	"encoding/json"
	"errors"
	"io"
	"regexp"
	"sort"
	"strings"
	"time"
)

const (
	CensusSchema     = "browserparity.runtime-capabilities/v1"
	ProjectionSchema = "suprachat-browser-census-observation/v1"
	MaxInputBytes    = 96 * 1024
	MaxFeatures      = 200
)

var featureID = regexp.MustCompile(`^[a-z][a-z0-9_]{0,63}$`)
var canonicalJSONKey = regexp.MustCompile(`^[a-z][a-z0-9_]{0,63}$`)
var opaqueID = regexp.MustCompile(`^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$`)
var revisionID = regexp.MustCompile(`^([0-9a-f]{40}|[0-9a-f]{64})$`)

// The pinned public donor qualification checks this list against all report IDs.
//
//go:embed canonical-feature-ids.txt
var canonicalFeatureCatalog string

var canonicalFeatureIDs = func() map[string]struct{} {
	ids := make(map[string]struct{})
	for _, id := range strings.Fields(canonicalFeatureCatalog) {
		ids[id] = struct{}{}
	}
	return ids
}()

// Scope is supplied by a caller. Matching IDs are NOT authentication or proof
// that an observation came from the asserted runtime or host process.
type Scope struct {
	SessionAlias   string    `json:"session_alias"`
	HostRunAlias   string    `json:"host_run_alias"`
	ProducerAlias  string    `json:"producer_alias"`
	Engine         string    `json:"engine"`
	Profile        string    `json:"profile"`
	SourceClass    string    `json:"source_class"`
	SourceRevision string    `json:"source_revision"`
	ObservedAtUTC  time.Time `json:"observed_at_utc"`
	CaptureGap     bool      `json:"capture_gap"`
}

type censusRuns struct {
	Inventory int `json:"inventory"`
	Active    int `json:"active"`
	Storage   int `json:"storage"`
}

type censusFeature struct {
	ID       string `json:"id"`
	Group    string `json:"group"`
	Label    string `json:"label"`
	API      string `json:"api"`
	Mode     string `json:"mode"`
	Status   string `json:"status"`
	Evidence string `json:"evidence"`
	Reason   string `json:"reason,omitempty"`
}

type censusReport struct {
	Schema         string          `json:"schema"`
	Handling       string          `json:"handling"`
	Interpretation string          `json:"interpretation"`
	Total          int             `json:"total"`
	Runs           censusRuns      `json:"runs"`
	Features       []censusFeature `json:"features"`
}

// FeatureResult intentionally has no group/label/API/reason or provider data.
// Such strings are not needed for this cross-plane capability decision.
type FeatureResult struct {
	ID            string `json:"id"`
	Status        string `json:"status"`
	EvidenceClass string `json:"evidence_class"`
	Current       string `json:"current"`
}

type Candidate struct {
	Primitive     string `json:"primitive"`
	Capability    string `json:"capability"`
	Role          string `json:"role"`
	Qualification string `json:"qualification"`
	Authority     string `json:"authority"`
}

type Readout struct {
	Schema                   string          `json:"schema"`
	CensusSchema             string          `json:"census_schema"`
	SessionAlias             string          `json:"session_alias"`
	HostRunAlias             string          `json:"host_run_alias"`
	ProducerAlias            string          `json:"producer_alias"`
	ObservedAtUTC            time.Time       `json:"observed_at_utc"`
	Engine                   string          `json:"engine"`
	Profile                  string          `json:"profile"`
	SourceClass              string          `json:"source_class"`
	SourceRevision           string          `json:"source_revision"`
	Freshness                string          `json:"freshness"`
	CaptureGap               bool            `json:"capture_gap"`
	EvidenceGrade            string          `json:"evidence_grade"`
	Completeness             string          `json:"completeness"`
	CanAuthorizeEffects      bool            `json:"can_authorize_effects"`
	CanProbeProtectedRuntime bool            `json:"can_probe_protected_runtime"`
	ProvesManagedBrowser     bool            `json:"proves_managed_browser"`
	ProvesPersistence        bool            `json:"proves_persistence"`
	UnknownFeatureCount      int             `json:"unknown_feature_count,omitempty"`
	Features                 []FeatureResult `json:"features"`
	Candidates               []Candidate     `json:"candidates"`
}

type candidateDef struct{ primitive, role string }

var candidateFeatures = map[string][]candidateDef{
	"dom_elements":      {{"DOM_SEMANTIC_OBSERVER", "SENSOR"}},
	"mutation_observer": {{"DOM_MUTATION_OBSERVER", "SENSOR"}},
	"shadow_dom":        {{"SHADOW_DOM_OBSERVER", "SENSOR"}},
	"fetch_same_origin": {{"SAME_ORIGIN_SYNTHETIC_FETCH", "ACTUATOR_CANDIDATE"}, {"FETCH_COMPLETION_WITNESS", "SENSOR"}},
	"websocket":         {{"WEBSOCKET_API_WITNESS", "SENSOR"}},
	"event_source":      {{"SSE_API_WITNESS", "SENSOR"}},
	"webgl2":            {{"WEBGL2_SYNTHETIC_RENDERER", "ACTUATOR_CANDIDATE"}},
	"webgpu":            {{"WEBGPU_API_SURFACE", "SENSOR"}},
	"wasm_scalar":       {{"WASM_SYNTHETIC_EXECUTION", "ACTUATOR_CANDIDATE"}},
	"indexed_db":        {{"TEMPORARY_INDEXED_DB", "ACTUATOR_CANDIDATE"}},
	"session_storage":   {{"TEMPORARY_SESSION_STORAGE", "ACTUATOR_CANDIDATE"}},
	"service_worker":    {{"SERVICE_WORKER_API_SURFACE", "SENSOR"}},
	"pointer_events":    {{"SYNTHETIC_POINTER_EVENT", "ACTUATOR_CANDIDATE"}},
}

// Expected modes are taken from the pinned public v1 report vocabulary.
// This constrains metadata only; matching a mode never authenticates a report.
var candidateFeatureModes = map[string]string{
	"dom_elements":      "active",
	"mutation_observer": "presence",
	"shadow_dom":        "active",
	"fetch_same_origin": "active",
	"websocket":         "presence",
	"event_source":      "presence",
	"webgl2":            "active",
	"webgpu":            "presence",
	"wasm_scalar":       "active",
	"indexed_db":        "storage",
	"session_storage":   "storage",
	"service_worker":    "presence",
	"pointer_events":    "presence",
}

func validAlias(v string) bool {
	return opaqueID.MatchString(v) && v != "00000000-0000-0000-0000-000000000000"
}

func validateScope(s Scope, now time.Time, age time.Duration) error {
	if !validAlias(s.SessionAlias) || !validAlias(s.HostRunAlias) || !validAlias(s.ProducerAlias) ||
		len(map[string]bool{s.SessionAlias: true, s.HostRunAlias: true, s.ProducerAlias: true}) != 3 ||
		!revisionID.MatchString(s.SourceRevision) || s.ObservedAtUTC.Location().String() != "UTC" ||
		s.ObservedAtUTC.IsZero() || now.IsZero() || now.Location().String() != "UTC" ||
		s.ObservedAtUTC.After(now) || age <= 0 || age > 5*time.Minute {
		return errors.New("INVALID_UNATTESTED_SCOPE")
	}
	switch s.Engine {
	case "chromium", "firefox", "webkit", "unknown":
	default:
		return errors.New("UNSUPPORTED_ENGINE_CLASS")
	}
	switch s.Profile {
	case "baseline", "restricted", "unknown":
	default:
		return errors.New("UNSUPPORTED_PROFILE_CLASS")
	}
	switch s.SourceClass {
	case "PUBLIC_SYNTHETIC", "OPERATOR_REPORTED", "MANAGED_UNATTESTED":
	default:
		return errors.New("UNSUPPORTED_SOURCE_CLASS")
	}
	return nil
}

// checkJSONSyntax rejects duplicate keys, including nested objects. JSON's
// normal last-key-wins and case-insensitive struct-field matching would
// otherwise hide conflicting evidence. This versioned schema uses only
// canonical lowercase ASCII snake_case keys.
func checkJSONSyntax(input []byte) error {
	dec := json.NewDecoder(bytes.NewReader(input))
	if err := parseValue(dec, 0); err != nil {
		return err
	}
	if _, err := dec.Token(); err != io.EOF {
		return errors.New("TRAILING_JSON_DATA")
	}
	return nil
}
func parseValue(dec *json.Decoder, depth int) error {
	if depth > 12 {
		return errors.New("EXCESSIVE_JSON_DEPTH")
	}
	t, err := dec.Token()
	if err != nil {
		return err
	}
	v, ok := t.(json.Delim)
	if !ok {
		return nil
	}
	if v == '{' {
		seen := map[string]bool{}
		for dec.More() {
			tok, err := dec.Token()
			if err != nil {
				return err
			}
			key, ok := tok.(string)
			if !ok || !canonicalJSONKey.MatchString(key) || seen[key] {
				return errors.New("DUPLICATE_OR_INVALID_JSON_KEY")
			}
			seen[key] = true
			if err := parseValue(dec, depth+1); err != nil {
				return err
			}
		}
		end, err := dec.Token()
		if err != nil || end != json.Delim('}') {
			return errors.New("UNCLOSED_JSON_OBJECT")
		}
	} else if v == '[' {
		for dec.More() {
			if err := parseValue(dec, depth+1); err != nil {
				return err
			}
		}
		end, err := dec.Token()
		if err != nil || end != json.Delim(']') {
			return errors.New("UNCLOSED_JSON_ARRAY")
		}
	} else {
		return errors.New("UNEXPECTED_JSON_DELIMITER")
	}
	return nil
}

func validateFeature(f censusFeature, runs censusRuns) error {
	if !featureID.MatchString(f.ID) {
		return errors.New("INVALID_FEATURE_ID")
	}
	if _, mapped := candidateFeatures[f.ID]; mapped {
		expected, ok := candidateFeatureModes[f.ID]
		if !ok || f.Mode != expected {
			return errors.New("CANDIDATE_FEATURE_MODE_MISMATCH")
		}
	}
	// The public donor has three CSS.supports-specific *presence* probe
	// modes. Bind each mode to its exact catalog feature: never treat them
	// as an active functional test or accept a forged cross-feature mode.
	cssModes := map[string]string{
		"css_grid":              "css_grid",
		"css_container_queries": "css_container",
		"css_has_selector":      "css_has",
	}
	if cssMode, expected := cssModes[f.ID]; expected && f.Mode != cssMode {
		return errors.New("CSS_FEATURE_MODE_MISMATCH")
	}
	switch f.Mode {
	case "active", "presence", "storage", "state", "manual":
	case "css_grid", "css_container", "css_has":
		if cssModes[f.ID] != f.Mode {
			return errors.New("CSS_MODE_CROSS_FEATURE_REFUSED")
		}
	default:
		return errors.New("INVALID_FEATURE_MODE")
	}
	valid := false
	switch f.Status {
	case "NOT_RUN":
		valid = f.Evidence == "NOT_TESTED"
	case "PRESENT":
		valid = f.Evidence == "API_PRESENCE" && f.Mode != "state"
	case "UNAVAILABLE":
		valid = f.Evidence == "API_PRESENCE" || f.Evidence == "READ_ONLY_OBSERVATION"
	case "ENABLED", "DISABLED":
		valid = f.Evidence == "READ_ONLY_OBSERVATION" && f.Mode == "state"
	case "VERIFIED", "FAILED":
		valid = f.Mode == "active" && f.Evidence == "SYNTHETIC_FUNCTIONAL_TEST" && runs.Active > 0 ||
			f.Mode == "storage" && f.Evidence == "OPT_IN_TEMPORARY_STORAGE_TEST" && runs.Storage > 0
	case "BLOCKED", "INCONCLUSIVE":
		valid = f.Evidence == "READ_ONLY_OBSERVATION" ||
			f.Mode == "active" && f.Evidence == "SYNTHETIC_FUNCTIONAL_TEST" && runs.Active > 0 ||
			f.Mode == "storage" && f.Evidence == "OPT_IN_TEMPORARY_STORAGE_TEST" && runs.Storage > 0
	case "POLICY_GATED":
		valid = f.Evidence == "NOT_TESTED" && f.Mode == "manual"
	}
	if !valid {
		return errors.New("CONTRADICTORY_FEATURE_EVIDENCE")
	}
	return nil
}

func evidenceClass(f censusFeature) string {
	switch f.Status {
	case "VERIFIED":
		if f.Mode == "storage" {
			return "OPT_IN_TEMPORARY_STORAGE_FIXTURE"
		}
		return "SYNTHETIC_FUNCTIONAL_FIXTURE"
	case "PRESENT":
		return "API_PRESENCE_ONLY"
	case "ENABLED", "DISABLED":
		return "READ_ONLY_FLAG"
	case "UNAVAILABLE", "BLOCKED", "FAILED":
		return "MISSING_BLOCKED_OR_FAILED"
	case "POLICY_GATED":
		return "POLICY_GATED_NOT_TESTED"
	default:
		return "NOT_ESTABLISHED"
	}
}

func currentClass(feature censusFeature, freshness string) string {
	if freshness == "GAP" {
		return "UNKNOWN_GAP"
	}
	if freshness == "STALE" {
		return "UNKNOWN_STALE"
	}
	if feature.Status == "VERIFIED" {
		return "BOUNDED_SYNTHETIC_PRIMITIVE"
	}
	if feature.Status == "PRESENT" || feature.Status == "ENABLED" {
		return "EXPOSED_ONLY"
	}
	if feature.Status == "UNAVAILABLE" || feature.Status == "DISABLED" || feature.Status == "BLOCKED" || feature.Status == "FAILED" {
		return "NEGATIVE_OBSERVATION"
	}
	return "UNKNOWN_NOT_QUALIFIED"
}

// Project consumes only an explicitly provided in-page BrowserParity public-safe
// report. It never fetches browser data, exports a report or grants authority.
func Project(input []byte, scope Scope, now time.Time, maxAge time.Duration) (Readout, error) {
	out := Readout{}
	if err := validateScope(scope, now, maxAge); err != nil {
		return out, err
	}
	if len(input) == 0 || len(input) > MaxInputBytes {
		return out, errors.New("CENSUS_SIZE_REFUSED")
	}
	if err := checkJSONSyntax(input); err != nil {
		return out, err
	}
	dec := json.NewDecoder(bytes.NewReader(input))
	dec.DisallowUnknownFields()
	var r censusReport
	if err := dec.Decode(&r); err != nil {
		return out, errors.New("CENSUS_SCHEMA_OR_FIELDS_REFUSED")
	}
	if r.Schema != CensusSchema || r.Handling != "IN_PAGE_ONLY_NO_EXPORT" ||
		r.Total < 1 || r.Total > MaxFeatures || r.Total != len(r.Features) ||
		r.Runs.Inventory < 0 || r.Runs.Active < 0 || r.Runs.Storage < 0 ||
		r.Runs.Inventory > 100000 || r.Runs.Active > 100000 || r.Runs.Storage > 100000 {
		return out, errors.New("UNTRUSTED_CENSUS_CONTRACT")
	}
	seen := map[string]bool{}
	for _, f := range r.Features {
		if seen[f.ID] {
			return out, errors.New("DUPLICATE_FEATURE_ID")
		}
		seen[f.ID] = true
		if err := validateFeature(f, r.Runs); err != nil {
			return out, err
		}
	}
	freshness := "FRESH"
	if scope.CaptureGap {
		freshness = "GAP"
	} else if now.Sub(scope.ObservedAtUTC) > maxAge {
		freshness = "STALE"
	}
	out = Readout{Schema: ProjectionSchema, CensusSchema: r.Schema, SessionAlias: scope.SessionAlias,
		HostRunAlias: scope.HostRunAlias, ProducerAlias: scope.ProducerAlias, ObservedAtUTC: scope.ObservedAtUTC, Engine: scope.Engine, Profile: scope.Profile,
		SourceClass: scope.SourceClass, SourceRevision: scope.SourceRevision, Freshness: freshness,
		CaptureGap: scope.CaptureGap, EvidenceGrade: "CALLER_SUPPLIED_NOT_ATTESTED",
		Completeness: "UNKNOWN", CanAuthorizeEffects: false, CanProbeProtectedRuntime: false,
		ProvesManagedBrowser: false, ProvesPersistence: false,
		Features: make([]FeatureResult, 0, len(r.Features)), Candidates: []Candidate{}}
	for _, f := range r.Features {
		if _, ok := canonicalFeatureIDs[f.ID]; !ok {
			out.UnknownFeatureCount++
			continue
		}
		grade := evidenceClass(f)
		cur := currentClass(f, freshness)
		out.Features = append(out.Features, FeatureResult{ID: f.ID, Status: f.Status, EvidenceClass: grade, Current: cur})
		for _, def := range candidateFeatures[f.ID] {
			qualification := "NOT_QUALIFIED"
			if cur == "BOUNDED_SYNTHETIC_PRIMITIVE" {
				qualification = "SYNTHETIC_PRIMITIVE_ONLY"
			} else if cur == "EXPOSED_ONLY" {
				qualification = "API_SURFACE_ONLY"
			}
			out.Candidates = append(out.Candidates, Candidate{Primitive: def.primitive, Capability: f.ID,
				Role: def.role, Qualification: qualification, Authority: "NONE"})
		}
	}
	sort.Slice(out.Features, func(i, j int) bool { return out.Features[i].ID < out.Features[j].ID })
	sort.Slice(out.Candidates, func(i, j int) bool {
		return strings.Compare(out.Candidates[i].Primitive, out.Candidates[j].Primitive) < 0
	})
	return out, nil
}

// ParseScope decodes an explicit host-supplied scope, not an authenticated host
// assertion. It refuses unknown or duplicate keys and oversized JSON.
func ParseScope(input []byte) (Scope, error) {
	var s Scope
	if len(input) == 0 || len(input) > 4096 {
		return s, errors.New("SCOPE_SIZE_REFUSED")
	}
	if err := checkJSONSyntax(input); err != nil {
		return s, err
	}
	// Missing or null gap information is not equivalent to an explicit false.
	// Do not let Go's zero value manufacture a no-gap observation.
	var fields map[string]json.RawMessage
	if err := json.Unmarshal(input, &fields); err != nil {
		return s, errors.New("UNTRUSTED_SCOPE_FIELDS")
	}
	gap := bytes.TrimSpace(fields["capture_gap"])
	if !bytes.Equal(gap, []byte("true")) && !bytes.Equal(gap, []byte("false")) {
		return s, errors.New("CAPTURE_GAP_REQUIRED")
	}
	dec := json.NewDecoder(bytes.NewReader(input))
	dec.DisallowUnknownFields()
	if err := dec.Decode(&s); err != nil {
		return Scope{}, errors.New("UNTRUSTED_SCOPE_FIELDS")
	}
	return s, nil
}
