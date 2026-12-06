#!/usr/bin/env python3
"""Retain only allowlisted startup facts from a disposable tunnel process."""
import argparse
import json
from pathlib import Path
import re

SCHEMA = "oec-ephemeral-tunnel-startup-receipt/v1"
STAGES = {"local_fixture_failed", "tunnel_exited_before_url", "url_discovery_timeout"}
# Text classifications are hypotheses from private provider diagnostics, not
# proof of a unique root cause. Never export lines, URLs, credentials or paths.
PATTERNS = {
    "dns": rb"no such host|temporary failure in name resolution|dns lookup",
    "tls": rb"x509:|tls handshake|certificate verify|certificate signed",
    "rate_limit": rb"too many requests|rate limit|status code[: =]+429",
    "connection": rb"connection refused|connection reset|network is unreachable|i/o timeout",
    "quick_tunnel_api": rb"failed to request quick tunnel|failed to create quick tunnel",
    "config": rb"configuration file|config file|origin certificate",
    "edge_registration": rb"failed to register tunnel|failed to serve tunnel connection",
}
URL = rb"https://[a-zA-Z0-9-]+[.]trycloudflare[.]com"

def classify(stage, exit_code, raw):
    if stage not in STAGES or (exit_code is not None and
        (type(exit_code) is not int or not 0 <= exit_code <= 255)):
        raise ValueError("invalid bounded startup observation")
    if len(raw) > 65536:
        raise ValueError("startup log sample exceeds bound")
    categories = sorted(name for name, pattern in PATTERNS.items()
                        if re.search(pattern, raw, re.IGNORECASE))
    return {"schema": SCHEMA, "evidence_class":"STARTUP_NOT_QUALIFIED",
            "mcp_initialization":"NOT_REACHED", "stage":stage,
            "process_exit_code":exit_code, "temporary_url_marker_observed":bool(re.search(URL, raw)),
            "private_log_category_hints":categories or ["unclassified"],
            "root_cause_established":False, "secrets_or_endpoints_exported":False,
            "chatgpt_internal_visibility":False}

def read_sample(path):
    if not path.is_file():
        return b""
    with path.open("rb") as stream:
        return stream.read(65536)

def main():
    p = argparse.ArgumentParser()
    p.add_argument("--receipt", required=True, type=Path)
    p.add_argument("--log", required=True, type=Path)
    p.add_argument("--stage", required=True, choices=sorted(STAGES))
    p.add_argument("--exit-code", type=int)
    a = p.parse_args()
    receipt = classify(a.stage, a.exit_code, read_sample(a.log))
    # Refuse stale receipt replacement; use a fresh CI workspace.
    with a.receipt.open("x", encoding="utf-8") as out:
        json.dump(receipt, out, sort_keys=True, indent=2)
        out.write("\n")
    print("QUICK_TUNNEL_STARTUP_NOT_QUALIFIED stage=" + a.stage +
          " categories=" + ",".join(receipt["private_log_category_hints"]))

if __name__ == "__main__":
    main()
