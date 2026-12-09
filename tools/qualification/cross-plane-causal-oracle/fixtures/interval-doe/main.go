// Standalone synthetic DOE. Models order evidence, not causality or authority.
package main

import (
	"encoding/json"
	"fmt"
)

type tally struct {
	Cases                 int `json:"cases"`
	Positive              int `json:"positive"`
	FalsePositive         int `json:"false_positive"`
	MissedEligibleForward int `json:"missed_eligible_forward"`
}

type report struct {
	Schema              string `json:"schema"`
	Truth               string `json:"truth"`
	EligibleForward     int    `json:"eligible_forward"`
	Point               tally  `json:"point_order"`
	Interval            tally  `json:"interval_order"`
	Qualified           tally  `json:"scope_and_interval_order"`
	EligiblePoint       tally  `json:"eligible_point_order"`
	EligibleInterval    tally  `json:"eligible_interval_order"`
	CanAssertCausality  bool   `json:"can_assert_causality"`
	CanAuthorizeEffects bool   `json:"can_authorize_effects"`
}

func offsets(e int) []int {
	if e == 0 {
		return []int{0}
	}
	return []int{-e, 0, e}
}

func count(t *tally, positive, truth bool) {
	t.Cases++
	if positive {
		t.Positive++
	}
	if positive && !truth {
		t.FalsePositive++
	}
	if !positive && truth {
		t.MissedEligibleForward++
	}
}

func main() {
	r := report{Schema: "synthetic-cross-plane-order-doe/v1", Truth: "modeled strict forward order with matching scope, calibrated clocks and no capture gap"}
	for _, separation := range []int{-12, -5, -1, 0, 1, 5, 12} {
		for _, ae := range []int{0, 2, 5} {
			for _, be := range []int{0, 2, 5} {
				for _, ao := range offsets(ae) {
					for _, bo := range offsets(be) {
						for _, sameScope := range []bool{false, true} {
							for _, gap := range []bool{false, true} {
								for _, calibrated := range []bool{false, true} {
									// Truth is generated from model times, not observed timestamps.
									eligible := sameScope && !gap && calibrated
									truth := eligible && separation > 0
									if truth {
										r.EligibleForward++
									}
									a, b := ao, separation+bo
									point := a < b
									interval := a+ae < b-be // strict disjoint intervals
									count(&r.Point, point, truth)
									count(&r.Interval, interval, truth)
									count(&r.Qualified, eligible && interval, truth)
									if eligible {
										count(&r.EligiblePoint, point, separation > 0)
										count(&r.EligibleInterval, interval, separation > 0)
									}
								}
							}
						}
					}
				}
			}
		}
	}
	if r.Qualified.Cases != 2744 || r.EligibleForward != 147 || r.Qualified.FalsePositive != 0 || r.EligiblePoint.FalsePositive == 0 || r.Qualified.Positive == 0 || r.Qualified.MissedEligibleForward == 0 || r.CanAssertCausality || r.CanAuthorizeEffects {
		panic(fmt.Sprintf("unexpected oracle result: %+v", r))
	}
	b, err := json.MarshalIndent(r, "", "  ")
	if err != nil {
		panic(err)
	}
	fmt.Println(string(b))
}
