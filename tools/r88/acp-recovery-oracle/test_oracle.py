"""R88 offline contract oracle; not actual donor/HIL recovery qualification.

Source: agentclientprotocol/codex-acp v2.12.1, commit
5fa267a01c4a6eae1b26d3852ee2bab84bd37354:
src/CodexThreadErrors.ts (typed ResourceNotFound, session identity),
src/CodexAcpClient.ts (first user message materializes the rollout).
No provider, network, credential, prompt, or tool execution.
"""
import unittest
from uuid import UUID

PIN = "5fa267a01c4a6eae1b26d3852ee2bab84bd37354"
OWNED = "12345678-1234-4234-8234-123456789abc"
ABSENT = "87654321-4321-4321-8321-cba987654321"


def unknown_session_outcome(frame, request_id, absent_id, restored_id):
    """PASS only for the exact typed rejection of a distinct, valid UUID."""
    try:
        if str(UUID(absent_id)) != absent_id or str(UUID(restored_id)) != restored_id:
            return "EVIDENCE_INCOMPLETE"
    except (ValueError, TypeError, AttributeError):
        return "EVIDENCE_INCOMPLETE"
    if absent_id == restored_id or type(request_id) is not int:
        return "EVIDENCE_INCOMPLETE"
    if (not isinstance(frame, dict) or frame.get("jsonrpc") != "2.0"
            or type(frame.get("id")) is not int or frame["id"] != request_id
            or "method" in frame or ("result" in frame) == ("error" in frame)):
        return "EVIDENCE_INCOMPLETE"
    if "result" in frame:
        return "FAIL_UNEXPECTED_ACCEPTANCE"
    error = frame["error"]
    if not isinstance(error, dict) or type(error.get("code")) is not int:
        return "EVIDENCE_INCOMPLETE"
    if error["code"] == -32000:
        return "EVIDENCE_INCOMPLETE_AUTH_OR_SERVER"
    if (error["code"] == -32002
            and error.get("message") == "Session not found: " + absent_id
            and error.get("data") == {"sessionId": absent_id}):
        return "PASS_TYPED_UNKNOWN_SESSION"
    return "EVIDENCE_INCOMPLETE"


def recovery_outcome(*, created_id, loaded_id, process_replaced,
                     materialized_witness, replay_witness, unknown_outcome):
    """Synthetic evidence gate, not evidence that these witnesses exist."""
    try:
        if str(UUID(created_id)) != created_id:
            return "EVIDENCE_INCOMPLETE"
    except (ValueError, TypeError, AttributeError):
        return "EVIDENCE_INCOMPLETE"
    if loaded_id != created_id:
        return "FAIL_IDENTITY"
    if (process_replaced is not True or materialized_witness is not True
            or replay_witness is not True
            or unknown_outcome != "PASS_TYPED_UNKNOWN_SESSION"):
        return "EVIDENCE_INCOMPLETE"
    return "PASS_SYNTHETIC_CONTRACT_ONLY"


def reply(code=-32002, message=None, data=None, request_id=7):
    return {"jsonrpc": "2.0", "id": request_id, "error": {
        "code": code, "message": message if message is not None else "Session not found: " + ABSENT,
        "data": data if data is not None else {"sessionId": ABSENT}}}


class OracleTests(unittest.TestCase):
    def classify(self, frame, absent=ABSENT, restored=OWNED):
        return unknown_session_outcome(frame, 7, absent, restored)

    def test_exact_typed_rejection(self):
        self.assertEqual(self.classify(reply()), "PASS_TYPED_UNKNOWN_SESSION")

    def test_other_errors_never_pass(self):
        for code in (-32000, -32601, -32602, -32603, -32001, -32003):
            with self.subTest(code=code):
                self.assertTrue(self.classify(reply(code=code)).startswith("EVIDENCE_INCOMPLETE"))

    def test_resource_not_found_for_other_resource(self):
        for data in ({}, {"sessionId": OWNED}, {"sessionId": ABSENT, "reason": "archived"},
                     {"path": "missing"}, "not found"):
            with self.subTest(data=data):
                self.assertEqual(self.classify(reply(data=data)), "EVIDENCE_INCOMPLETE")

    def test_contradictory_message(self):
        for message in ("network unavailable", "authentication required", "Session not found: " + OWNED):
            self.assertEqual(self.classify(reply(message=message)), "EVIDENCE_INCOMPLETE")

    def test_invalid_identity(self):
        self.assertEqual(self.classify(reply(), absent=OWNED), "EVIDENCE_INCOMPLETE")
        self.assertEqual(self.classify(reply(), absent="not-a-uuid"), "EVIDENCE_INCOMPLETE")

    def test_invalid_envelope(self):
        for frame in (None, {}, reply(request_id=8), reply(request_id=True),
                      dict(reply(), result={}), dict(reply(), method="session/update"),
                      dict(reply(), jsonrpc="1.0"), reply(code="-32002")):
            with self.subTest(frame=frame):
                self.assertEqual(self.classify(frame), "EVIDENCE_INCOMPLETE")

    def test_unexpected_acceptance(self):
        self.assertEqual(self.classify({"jsonrpc": "2.0", "id": 7, "result": {}}),
                         "FAIL_UNEXPECTED_ACCEPTANCE")

    def test_recovery_requires_all_independent_witnesses(self):
        facts = dict(created_id=OWNED, loaded_id=OWNED, process_replaced=True,
                     materialized_witness=True, replay_witness=True,
                     unknown_outcome="PASS_TYPED_UNKNOWN_SESSION")
        self.assertEqual(recovery_outcome(**facts), "PASS_SYNTHETIC_CONTRACT_ONLY")
        for key in ("process_replaced", "materialized_witness", "replay_witness"):
            self.assertEqual(recovery_outcome(**(facts | {key: False})), "EVIDENCE_INCOMPLETE")
            self.assertEqual(recovery_outcome(**(facts | {key: 1})), "EVIDENCE_INCOMPLETE")
        self.assertEqual(recovery_outcome(**(facts | {"unknown_outcome": "EVIDENCE_INCOMPLETE"})),
                         "EVIDENCE_INCOMPLETE")
        self.assertEqual(recovery_outcome(**(facts | {"loaded_id": ABSENT})), "FAIL_IDENTITY")
        self.assertEqual(recovery_outcome(**(facts | {"created_id": "bad", "loaded_id": "bad"})),
                         "EVIDENCE_INCOMPLETE")


if __name__ == "__main__":
    unittest.main(verbosity=2)
