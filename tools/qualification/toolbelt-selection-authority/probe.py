#!/usr/bin/env python3
"""Characterize selection versus revocation on a disposable synthetic gateway."""
import itertools
import json
import pathlib
import sys
import time
import make_issuer
from modern_mcp import rpc, URL

assert URL == "http://127.0.0.1:39200/mcp", "Unexpected fixture origin"
seq = itertools.count(1)
now = int(time.time())
expected = {
    belt: {f"svc{i:02d}_t{j}" for i in range(start, start + 4) for j in range(1, 6)}
    for belt, start in (("read", 1), ("ops", 5), ("admin", 9))
}
out = {"schema": "synthetic-selection-authority-v1", "controls": [],
       "observations": [], "disposition": "UNKNOWN",
       "production_admitted": False}

def mint(belt, generation, aud="m1-synthetic-client"):
    return make_issuer.sign({"iss": "https://issuer.invalid/m1", "aud": aud,
        "sub": "agent-alpha", "belt": belt, "iat": now, "exp": now + 300,
        "jti": f"synthetic-{generation}"})

def observe(method, token, belt, tool=None):
    if time.time() >= now + 240:
        raise RuntimeError("fixture window exhausted")
    ident = next(seq)
    params = {} if tool is None else {"name": tool, "arguments": {}}
    status, body = rpc(method, ident, token, params, name=tool)
    result = body.get("result") if isinstance(body, dict) else None
    if status in (401, 403, 404) and not result:
        return "denied_response", status
    if status == 200 and isinstance(body, dict) and body.get("id") == ident:
        if isinstance(body.get("error"), dict) and not result:
            return "rpc_error", status
        if isinstance(result, dict):
            if method == "tools/list":
                names = [x.get("name") for x in result.get("tools", [])]
                if len(names) == len(expected[belt]) and set(names) == expected[belt]:
                    return "expected_catalog", status
                if not names:
                    return "empty_catalog", status
            else:
                try:
                    p = json.loads(result["content"][0]["text"])
                    service, t = tool.split("_", 1)
                    if result.get("isError") is False and p.get("ok") is True and p.get("service") == service and p.get("tool") == t:
                        return "expected_fixture_reply", status
                except (KeyError, TypeError, ValueError, IndexError):
                    pass
    return "UNKNOWN", status

def sample(label, token, belt, tool):
    rows = []
    for method, name in (("tools/list", None), ("tools/call", tool)):
        verdict, http = observe(method, token, belt, name)
        row = {"case": label, "method": method, "verdict": verdict, "http": http}
        out["observations"].append(row)
        rows.append(verdict)
    return rows

def positive(label, token, belt, tool):
    ok = sample(label, token, belt, tool) == ["expected_catalog", "expected_fixture_reply"]
    out["controls"].append({"name": label, "pass": ok})
    if not ok:
        raise RuntimeError("positive control failed")

def main():
    read1 = mint("read", 1)
    positive("read_initial", read1, "read", "svc01_t1")
    ops2 = mint("ops", 2)
    positive("ops_current", ops2, "ops", "svc05_t2")
    old_after_ops = sample("read_original_after_ops", read1, "read", "svc01_t1")
    admin3 = mint("admin", 3)
    positive("admin_current", admin3, "admin", "svc10_t3")
    old_after_admin = sample("read_original_after_admin", read1, "read", "svc01_t1")
    read4 = mint("read", 4)
    if read4 == read1:
        raise RuntimeError("distinct token control failed")
    positive("read_reselected_new_token", read4, "read", "svc01_t1")
    old_after_aba = sample("read_original_after_reselection", read1, "read", "svc01_t1")
    bad = mint("read", 5, "invalid-fixture-audience")
    bad_result, status = observe("tools/call", bad, "read", "svc01_t1")
    out["controls"].append({"name": "wrong_audience", "pass": bad_result in ("denied_response", "rpc_error"), "http": status})
    if not out["controls"][-1]["pass"]:
        raise RuntimeError("negative control failed")
    pairs = [old_after_ops, old_after_admin, old_after_aba]
    if all(x == ["expected_catalog", "expected_fixture_reply"] for x in pairs):
        out["disposition"] = "SELECTION_ONLY_OBSERVED"
    elif all(x[0] in ("denied_response", "rpc_error", "empty_catalog") and x[1] in ("denied_response", "rpc_error") for x in pairs):
        out["disposition"] = "OLD_TOKEN_RESPONSE_DENIED"
    else:
        out["disposition"] = "MIXED_OR_UNKNOWN"
    return 0 if out["disposition"] != "MIXED_OR_UNKNOWN" else 1

if __name__ == "__main__":
    rc = 1
    try:
        rc = main()
    except Exception as exc:
        # Fixed category only: never serialize token, exception text or raw payload.
        out["failure_type"] = type(exc).__name__
    finally:
        pathlib.Path(sys.argv[1]).write_text(json.dumps(out, indent=2, sort_keys=True) + "\n")
        print(json.dumps(out, sort_keys=True))
    sys.exit(rc)
