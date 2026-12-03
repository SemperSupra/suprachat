"""Bounded qualification for one harmless operation over real MCP stdio."""

import json
from pathlib import Path
import sys
import unittest

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "r68" / "mcp-catalog"))
from test_catalog import Catalog, Client


def dispatch_status(client, actor, session, server, revision, schema_digest, arguments):
    """Check the bound catalog immediately before sending one fixed operation."""
    if server != client.server or not client.catalog.admit(
        actor, session, server, "status", revision, schema_digest, arguments
    ):
        raise PermissionError("MCP_STATUS_NOT_ADMITTED")

    # Transport failure propagates. No repeat of an ambiguously completed call.
    result = client.call("tools/call", {"name": "status", "arguments": arguments})
    if result.get("isError") is not False:
        raise RuntimeError("MCP_STATUS_FAILED")
    return result


class GuardedDispatchTest(unittest.TestCase):
    def test_actual_status_and_transport_refusal(self):
        catalog = Catalog()
        client = Client(catalog, "selected")
        self.addCleanup(client.close)
        catalog.install(client.server, client.discover())
        catalog.grant("actor", "session", client.server, "status")
        revision = catalog.revision
        schema_digest = catalog.entries[client.server]["status"]
        before = client.serial

        def refuse(**overrides):
            request = dict(actor="actor", session="session", server=client.server,
                           revision=revision, schema_digest=schema_digest, arguments={})
            request.update(overrides)
            with self.assertRaisesRegex(PermissionError, "MCP_STATUS_NOT_ADMITTED"):
                dispatch_status(client, **request)

        for override in (
            {"actor": "other"},
            {"session": "other"},
            {"server": "other"},
            {"revision": revision - 1},
            {"schema_digest": "wrong"},
            {"arguments": {"extra": True}},
        ):
            with self.subTest(override=override):
                refuse(**override)
        self.assertEqual(client.serial, before)

        response = dispatch_status(client, "actor", "session", client.server,
                                   revision, schema_digest, {})
        self.assertEqual(response["content"], [{"type": "text", "text": "1"}])
        self.assertEqual(client.serial, before + 1)
        self.assertNotIn(client.server, catalog.valid)
        refuse()
        self.assertEqual(client.serial, before + 1)
        print(json.dumps({
            "schema": "suprachat-r75-mcp-guarded-dispatch/v1",
            "operation": "status",
            "observed_tool_calls": 1,
            "pre_dispatch_refusals": 6,
            "post_invalidation_refusals": 1,
            "result": "PASS",
        }, sort_keys=True))


if __name__ == "__main__":
    unittest.main()
