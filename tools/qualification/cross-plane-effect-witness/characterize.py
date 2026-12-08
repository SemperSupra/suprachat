#!/usr/bin/env python3
"""Characterize the exact R18 owned-fixture trust boundary, not a production verifier."""
import copy
from dataclasses import replace
import json
import math
import os
from pathlib import Path
import shutil
import tempfile
import unittest

from probe import Binding, PAYLOAD, inspect, strict_json

OBSERVED = "OWNED_FIXTURE_RESULT_OBSERVED"


def owner_snapshot(binding):
    fields = {k: getattr(binding, k) for k in
              ("op_id", "checkpoint_id", "workset_id", "actor_id", "generation")}
    return {"epoch": binding.epoch, "generation": binding.generation,
            "operations": {binding.op_id: {**fields, "epoch": binding.epoch,
                           "status": "reconciled_terminal", "outcome": "committed"}},
            "reconciliations": [{**fields, "outcome": "committed"}]}


class WitnessBoundary(unittest.TestCase):
    """Expected observations of the intentionally trusted R18 test seam."""

    def setUp(self):
        self.work = tempfile.TemporaryDirectory()
        self.addCleanup(self.work.cleanup)
        self.root = Path(self.work.name)
        self.b = Binding("session", "turn", "turn-attempt-b", "op-attempt-b", "op-b", 2, 2)
        self.state = owner_snapshot(self.b)
        self.target = self.root / "op-b.bin"

    def read(self, supplied=None, state=None):
        return inspect(self.b, self.b if supplied is None else supplied,
                       self.state if state is None else state, self.root)

    def test_control_missing_and_exact(self):
        self.assertEqual(self.read(), "RESULT_NOT_OBSERVED")
        self.target.write_bytes(PAYLOAD)
        self.assertEqual(self.read(), OBSERVED)
        self.target.write_bytes(b"not the admitted result")
        self.assertEqual(self.read(), "RESULT_MISMATCH")

    def test_distinct_origins_same_content(self):
        # Matched content and owner state; only the creation mechanism varies.
        self.target.write_bytes(PAYLOAD)
        direct = self.read()
        self.target.unlink()
        other = self.root / "op-a.bin"
        other.write_bytes(PAYLOAD)
        shutil.copyfile(other, self.target)
        self.assertNotEqual(other.stat().st_ino, self.target.stat().st_ino)
        copied = self.read()
        self.target.unlink()
        os.link(other, self.target)
        self.assertEqual(other.stat().st_ino, self.target.stat().st_ino)
        linked = self.read()
        self.assertEqual((direct, copied, linked), (OBSERVED,) * 3)

    def test_freshness_requires_separate_custody(self):
        self.target.write_bytes(PAYLOAD)
        historical = copy.deepcopy(self.state)
        # A controlled newer snapshot, NOT actual receiver execution.
        newer = copy.deepcopy(self.state)
        newer.update(epoch=3, generation=3)
        self.assertEqual(self.read(state=newer), "HISTORICAL_OR_STALE")
        self.assertEqual(self.read(state=historical), OBSERVED)

    def test_numeric_type_equality_is_not_strict_binding(self):
        self.target.write_bytes(PAYLOAD)
        self.assertEqual(self.read(supplied=replace(self.b, epoch=2.0)), OBSERVED)
        mutated = copy.deepcopy(self.state)
        mutated["generation"] = 2.0
        mutated["operations"][self.b.op_id]["generation"] = 2.0
        mutated["reconciliations"][0]["generation"] = 2.0
        self.assertEqual(self.read(state=mutated), OBSERVED)
        self.assertEqual(self.read(supplied=replace(self.b, epoch=3)), "BINDING_REFUSED")

    def test_duplicate_keys_refused_but_nonfinite_not_strict(self):
        with self.assertRaises(ValueError):
            strict_json(b'{"epoch":2,"epoch":3}')
        self.assertTrue(math.isnan(strict_json(b'{"measurement":NaN}')["measurement"]))
        self.assertTrue(math.isinf(strict_json(b'{"measurement":Infinity}')["measurement"]))

    def test_shape_error_is_exception_not_typed_disposition(self):
        malformed = copy.deepcopy(self.state)
        malformed["operations"] = []
        with self.assertRaises(AttributeError):
            self.read(state=malformed)


if __name__ == "__main__":
    unittest.main(verbosity=2)
