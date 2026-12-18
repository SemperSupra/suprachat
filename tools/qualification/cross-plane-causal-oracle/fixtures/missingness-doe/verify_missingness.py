"""Exact-count and metamorphic checks for the synthetic missingness model."""
from fractions import Fraction
from itertools import product
import json
from missingness_doe import classify, experiment


def require(condition, label):
    if not condition:
        raise SystemExit("ORACLE_FAILED: " + label)


EXPECTED = {
    False: {
        "cases": 196, "UNKNOWN": 144, "SINGLE_REPORT": 48,
        "DUPLICATE_OR_SHARED_SOURCE": 2, "CONSISTENT_REPORTS": 2,
        "agreements_wrong_about_truth": 0,
        "naive_false_positive": 48, "naive_false_negative": 32,
    },
    True: {
        "cases": 256, "UNKNOWN": 144, "SINGLE_REPORT": 96,
        "CONFLICTING_REPORTS": 8, "DUPLICATE_OR_SHARED_SOURCE": 4,
        "CONSISTENT_REPORTS": 4, "agreements_wrong_about_truth": 2,
        "naive_false_positive": 78, "naive_false_negative": 50,
    },
}
for fallible, expected in EXPECTED.items():
    require(experiment(fallible) == expected, "exact tallies")

# I = ineligible; N/P = eligible negative/positive.  The table is a
# separately specified oracle, not the implementation's control flow.
table = {
    ("I", "I"): "UNKNOWN", ("I", "N"): "SINGLE_REPORT",
    ("I", "P"): "SINGLE_REPORT", ("N", "I"): "SINGLE_REPORT",
    ("P", "I"): "SINGLE_REPORT", ("N", "P"): "CONFLICTING_REPORTS",
    ("P", "N"): "CONFLICTING_REPORTS", ("N", "N"): "AGREEMENT",
    ("P", "P"): "AGREEMENT",
}
states = [("I", (None, False)), ("I", (False, False)),
          ("I", (True, False)), ("N", (False, True)), ("P", (True, True))]
checks = {"decision_table": 0, "observer_permutation": 0,
          "ineligible_value_invariance": 0}
for (ak, a), (bk, b), distinct in product(states, states, (False, True)):
    kind = table[ak, bk]
    expected = (kind, None)
    if kind == "AGREEMENT":
        expected = (("CONSISTENT_REPORTS", ak == "P") if distinct
                    else ("DUPLICATE_OR_SHARED_SOURCE", None))
    result = classify(a, b, distinct)
    require(result == expected, "decision table")
    checks["decision_table"] += 1
    require(result == classify(b, a, distinct), "observer permutation")
    checks["observer_permutation"] += 1
    for payload in (None, False, True):
        if not a[1]:
            require(result == classify((payload, False), b, distinct), "ignored A payload")
            checks["ineligible_value_invariance"] += 1
        if not b[1]:
            require(result == classify(a, (payload, False), distinct), "ignored B payload")
            checks["ineligible_value_invariance"] += 1

# A distinct source label does not establish statistical independence.
# Mixture: common-mode Bernoulli error with weight c, otherwise two
# independent Bernoulli errors.  Each observer's marginal error is p.
sensitivity = []
for p, c in product(map(Fraction, ("0.01", "0.05", "0.10", "0.20")),
                    map(Fraction, ("0", "0.25", "0.5", "1"))):
    both_wrong = c*p + (1-c)*p*p
    both_correct = c*(1-p) + (1-c)*(1-p)**2
    disagree_each = (1-c)*p*(1-p)
    require(both_wrong + both_correct + 2*disagree_each == 1, "normalization")
    require(both_wrong + disagree_each == p, "fixed marginal")
    agreement = both_wrong + both_correct
    wrong_given_agreement = both_wrong / agreement
    sensitivity.append({"p": str(p), "common_mode_weight": str(c),
                        "agreement_probability": str(agreement),
                        "wrong_given_agreement": str(wrong_given_agreement)})
require(checks == {"decision_table": 50, "observer_permutation": 50,
                   "ineligible_value_invariance": 180}, "test population")
print(json.dumps({"schema": "synthetic-missingness-verifier/v1", "exact_tally_models": 2,
                  "checks": checks, "sensitivity_cases": sensitivity,
                  "agreement_is_truth": False}, indent=2, sort_keys=True))
