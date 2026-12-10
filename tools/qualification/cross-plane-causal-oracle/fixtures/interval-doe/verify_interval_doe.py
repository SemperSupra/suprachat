"""Offline regression and calibration sensitivity for synthetic interval order."""
import itertools
import json
import sys


def require(condition, label):
    if not condition:
        raise SystemExit("ORACLE_FAILED: " + label)


def sensitivity(scale):
    cases = positive = false_positive = missed = eligible = 0
    for separation, ae, be in itertools.product(
        (-12, -5, -1, 0, 1, 5, 12), (0, 2, 5), (0, 2, 5)
    ):
        aoffset = (0,) if ae == 0 else (-scale * ae, 0, scale * ae)
        boffset = (0,) if be == 0 else (-scale * be, 0, scale * be)
        for ao, bo in itertools.product(aoffset, boffset):
            cases += 1
            truth = separation > 0
            claim = ao + ae < separation + bo - be
            positive += claim
            eligible += truth
            false_positive += claim and not truth
            missed += truth and not claim
    return (cases, eligible, positive, false_positive, missed)


report = json.load(sys.stdin)
require(report["schema"] == "synthetic-cross-plane-order-doe/v1", "schema")
require(report["eligible_forward"] == 147, "eligible count")
require(report["can_assert_causality"] is False, "causality nonpromotion")
require(report["can_authorize_effects"] is False, "authority nonpromotion")
expected = {
    "point_order": (2744, 1272, 1152, 27),
    "interval_order": (2744, 584, 511, 74),
    "scope_and_interval_order": (2744, 73, 0, 74),
    "eligible_point_order": (343, 159, 39, 27),
    "eligible_interval_order": (343, 73, 0, 74),
}
keys = ("cases", "positive", "false_positive", "missed_eligible_forward")
for name, want in expected.items():
    require(tuple(report[name][key] for key in keys) == want, name)
for scale, want in {
    1: (343, 147, 73, 0, 74),
    2: (343, 147, 99, 23, 71),
    3: (343, 147, 119, 43, 71),
}.items():
    result = sensitivity(scale)
    require(result == want, "calibration sensitivity " + str(scale))
    print(json.dumps({"actual_bound_multiplier": scale, "cases": result[0],
                      "eligible_forward": result[1], "positive": result[2],
                      "false_positive": result[3], "unresolved": result[4]}))
print("SYNTHETIC_INTERVAL_DOE_AND_CALIBRATION_SENSITIVITY_PASS")
