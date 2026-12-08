# Evidence retention byte-verification prototype

Before supersession, independently enumerate and pin required positive and negative evidence, including run IDs, source revisions, artifact digests, expiration, and custody location. The owner/controller must verify inventory completeness, trust in metadata, durable storage readback, open descendants, source-equivalence/semantic review, and closure authorization separately. This tool verifies only the bytes of a bounded artifact set against a separately supplied inventory SHA-256. It cannot certify inventory completeness, durable storage, provenance authenticity, non-artifact failure receipts or permission to close. It never deletes or mutates anything, accesses network credentials, extracts archives, or runs bundled code.

Inventory schema `suprachat-retention-inventory/v1`: exact keys `schema` and `artifacts` (1–128 records); each record has `repository` (owner/name), `head` (40 lowercase hex), `run_id`, `artifact_id`, `sha256` (64 lowercase hex), `size_bytes` (positive integer). Total bytes <=16 MiB. SHA-256 of exact inventory bytes must be supplied by an independent trusted authority, not self-derived from an untrusted replacement. Stage exact copies in a trusted, quiescent, offline custody directory, named `<sha256>.zip`. This is not a hostile-concurrent-filesystem sandbox; no concurrent writers or attacker-controlled ancestor paths are admitted. Bytes are opaque; archive format/semantic verification is separate.

```
python3 verify_retention.py inventory.json PINNED_INVENTORY_SHA256 custody
python3 -m unittest -v
python3 -O -m unittest -v
```

Expected typed result `BYTES_VERIFIED` with `inventory_completeness_verified`, `durability_verified`, and `closure_authorized` always false; invalid inputs HOLD, exit 1. No source or evidence deletion authority. Synthetic tests include positive and 14 negatives; source-only proposal, not a workflow or adopted policy. For actual custody, include missing-log/cancelled-run receipts in a separate evidence inventory and independently verify the retained Git or other durable store. Large binaries require a separately qualified streaming custody lane, not budget bypass.
