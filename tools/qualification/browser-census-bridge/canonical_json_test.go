package bridge

import (
	"encoding/json"
	"strings"
	"testing"
	"time"
)

func TestCanonicalScopeGapBoundary(t *testing.T) {
	s := fixedScope()
	s.CaptureGap = true
	raw, err := json.Marshal(s)
	if err != nil {
		t.Fatal(err)
	}
	valid := string(raw)
	anchor := `"capture_gap":true`
	if !strings.Contains(valid, anchor) {
		t.Fatal("fixture no longer contains explicit gap assertion")
	}
	cases := map[string]string{
		"missing": strings.Replace(valid, `,"capture_gap":true`, "", 1),
		"null": strings.Replace(valid, anchor, `"capture_gap":null`, 1),
		"wrong_type": strings.Replace(valid, anchor, `"capture_gap":"false"`, 1),
		"case_alias": strings.Replace(valid, anchor, `"CAPTURE_GAP":false`, 1),
		"conflicting_case_alias": strings.Replace(valid, anchor, `"capture_gap":true,"CAPTURE_GAP":false`, 1),
		"exact_duplicate": strings.Replace(valid, anchor, `"capture_gap":true,"capture_gap":false`, 1),
	}
	for name, input := range cases {
		t.Run(name, func(t *testing.T) {
			if input == valid {
				t.Fatal("mutation failed")
			}
			if _, err := ParseScope([]byte(input)); err == nil {
				t.Fatal("ambiguous or absent gap assertion accepted")
			}
		})
	}
	for _, gap := range []bool{false, true} {
		s.CaptureGap = gap
		data, err := json.Marshal(s)
		if err != nil {
			t.Fatal(err)
		}
		parsed, err := ParseScope(data)
		if err != nil || parsed.CaptureGap != gap {
			t.Fatalf("explicit gap %v not preserved: %v", gap, err)
		}
		out, err := Project(serializeFixture(publicFixture()), parsed, fixedNow, time.Minute)
		if err != nil {
			t.Fatal(err)
		}
		want := "FRESH"
		if gap {
			want = "GAP"
		}
		if out.Freshness != want || out.CanAuthorizeEffects || out.CanProbeProtectedRuntime {
			t.Fatalf("gap or authority boundary lost: %v", out.Freshness)
		}
	}
}

func TestCanonicalReportKeys(t *testing.T) {
	valid := string(serializeFixture(publicFixture()))
	cases := map[string]string{
		"top_level_case_alias": strings.Replace(valid, `"schema":`, `"Schema":`, 1),
		"nested_case_alias": strings.Replace(valid, `"active":1`, `"ACTIVE":1`, 1),
		"nested_conflicting_case_alias": strings.Replace(valid, `"active":1`, `"active":0,"ACTIVE":1`, 1),
		"nested_exact_duplicate": strings.Replace(valid, `"active":1`, `"active":0,"active":1`, 1),
		"feature_case_alias": strings.Replace(valid, `"status":`, `"Status":`, 1),
	}
	for name, input := range cases {
		t.Run(name, func(t *testing.T) {
			if input == valid {
				t.Fatal("mutation failed")
			}
			rejectFixture(t, []byte(input), fixedScope())
		})
	}
	projectFixture(t, []byte(valid), fixedScope())
}
