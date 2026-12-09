"""Synthetic two-observer agreement experiment, not a truth or authority oracle."""
from collections import Counter
from itertools import product
import json

MODES = ("complete_correct", "missing", "incomplete_negative",
         "foreign_positive", "foreign_negative", "stale_positive", "stale_negative")


def report(mode, truth):
    if mode == "complete_correct":
        return truth, True
    if mode == "complete_wrong":
        return not truth, True
    if mode == "missing":
        return None, False
    return mode.endswith("positive"), False


def classify(a, b, distinct):
    valid = [value for value, eligible in (a, b) if eligible]
    if not valid:
        return "UNKNOWN", None
    if len(valid) == 1:
        return "SINGLE_REPORT", None
    if valid[0] != valid[1]:
        return "CONFLICTING_REPORTS", None
    if not distinct:
        return "DUPLICATE_OR_SHARED_SOURCE", None
    return "CONSISTENT_REPORTS", valid[0]


def experiment(fallible):
    modes = MODES + (("complete_wrong",) if fallible else ())
    counts = Counter()
    for truth, ma, mb, distinct in product((False, True), modes, modes, (False, True)):
        a, b = report(ma, truth), report(mb, truth)
        naive = any(value is True for value, _ in (a, b))
        state, agreement = classify(a, b, distinct)
        counts["cases"] += 1
        counts[state] += 1
        counts["naive_false_positive"] += naive and not truth
        counts["naive_false_negative"] += not naive and truth
        if agreement is not None:
            counts["agreements_wrong_about_truth"] += agreement != truth
            assert a[1] and b[1] and distinct and a[0] == b[0]
        if ma == "missing" and mb == "missing":
            assert state == "UNKNOWN" and agreement is None
        if a[1] and b[1] and a[0] != b[0]:
            assert state == "CONFLICTING_REPORTS" and agreement is None
    return dict(counts)


if __name__ == "__main__":
    ideal = experiment(False)
    fallible = experiment(True)
    assert ideal["cases"] == 196 and fallible["cases"] == 256
    assert ideal["agreements_wrong_about_truth"] == 0
    assert fallible["agreements_wrong_about_truth"] > 0
    print(json.dumps({"schema": "synthetic-missingness-doe/v1", "ideal": ideal,
                      "fallible": fallible, "agreement_is_truth": False,
                      "can_assert_causality": False}, sort_keys=True, indent=2))
