package bridge

import "testing"

// Frozen fixture expectations derived from the reviewed public v1 catalog,
// not from the production candidateFeatureModes map.
func TestCandidateFeatureModeContract(t *testing.T) {
	expected := map[string]string{
		"dom_elements": "active",
		"mutation_observer": "presence",
		"shadow_dom": "active",
		"fetch_same_origin": "active",
		"websocket": "presence",
		"event_source": "presence",
		"webgl2": "active",
		"webgpu": "presence",
		"wasm_scalar": "active",
		"indexed_db": "storage",
		"session_storage": "storage",
		"service_worker": "presence",
		"pointer_events": "presence",
	}
	modes := []string{"active", "presence", "storage", "state", "manual", "css_grid", "css_container", "css_has"}
	if len(candidateFeatures) != len(expected) || len(candidateFeatureModes) != len(expected) {
		t.Fatal("candidate-mode coverage drift")
	}
	for id, mode := range expected {
		if _, ok := candidateFeatures[id]; !ok || candidateFeatureModes[id] != mode {
			t.Fatalf("candidate-mode coverage drift: %s", id)
		}
		for _, proposed := range modes {
			t.Run(id+"/"+proposed, func(t *testing.T) {
				f := publicFixture()
				f.Features = []censusFeature{{ID: id, Mode: proposed, Status: "NOT_RUN", Evidence: "NOT_TESTED"}}
				input := serializeFixture(f)
				if proposed != mode {
					rejectFixture(t, input, fixedScope())
					return
				}
				out := projectFixture(t, input, fixedScope())
				if out.CanAuthorizeEffects || out.CanProbeProtectedRuntime || out.ProvesManagedBrowser || out.ProvesPersistence {
					t.Fatal("unattested metadata promoted")
				}
				if len(out.Candidates) == 0 || current(out, id).Current != "UNKNOWN_NOT_QUALIFIED" {
					t.Fatal("untested candidate missing or promoted")
				}
				for _, c := range out.Candidates {
					if c.Authority != "NONE" || c.Qualification != "NOT_QUALIFIED" {
						t.Fatal("untested candidate gained qualification or authority")
					}
				}
			})
		}
	}
}
