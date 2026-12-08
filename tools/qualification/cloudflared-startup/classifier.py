"""Fixed source-derived categories for pre-URL cloudflared 2026.10.1 failures."""
import re

MAX_LOG = 65536
STATUS_PREFIX = re.compile(rb"quick tunnel provisioning failed with status\b", re.I)
STATUS = re.compile(rb"quick tunnel provisioning failed with status ([1-5][0-9]{2})(?=$|[\s:;,.'\"}\]])", re.I)
PATTERNS = (
    ("provisioning_json", rb"failed to unmarshal quick tunnel"),
    ("provisioning_response_read", rb"failed to read quick-tunnel response"),
    ("provisioning_response_oversize", rb"quick tunnel provisioning response exceeds maximum size"),
    ("provisioning_id", rb"failed to parse quick tunnel id"),
    ("provisioning_request_build", rb"failed to build quick tunnel request"),
    ("provisioning_request", rb"failed to request quick tunnel"),
    ("provisioning_unsuccessful", rb"quick tunnel provisioning failed(?! with status\b)"),
)
def classify(raw):
    if len(raw) > MAX_LOG:
        raise ValueError("unbounded diagnostic input")
    matches = list(STATUS.finditer(raw))
    statuses = sorted({int(m.group(1)) for m in matches})
    malformed = len(list(STATUS_PREFIX.finditer(raw))) != len(matches)
    families = {category for category, pattern in PATTERNS if re.search(pattern, raw, re.I)}
    if statuses or malformed:
        families.add("http_status")
    # Multiple distinct hints are not a unique failure diagnosis. The generic
    # phrase excludes the status prefix so a single HTTP hint is not double counted.
    if len(families) > 1:
        return {"category":"ambiguous_error_family", "status":None}
    if malformed:
        return {"category":"malformed_status", "status":None}
    if len(statuses) == 1:
        return {"category":"provisioning_http_status", "status":statuses[0]}
    if len(statuses) > 1:
        return {"category":"ambiguous_status", "status":None}
    if families:
        return {"category":next(iter(families)),"status":None}
    return {"category":"unclassified","status":None}
