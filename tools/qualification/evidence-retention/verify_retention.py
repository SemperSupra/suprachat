#!/usr/bin/env python3
"""Verify a bounded, independently supplied artifact inventory against offline custody bytes."""
import argparse
import hashlib
import json
from pathlib import Path
import re
import stat
import sys

MAX_INVENTORY = 65536
MAX_ARTIFACTS = 128
MAX_BYTES = 16 * 1024 * 1024
HEX64 = re.compile(r'[0-9a-f]{64}\Z')
HEX40 = re.compile(r'[0-9a-f]{40}\Z')
REPO = re.compile(r'[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+\Z')


def require(ok, code):
    if not ok:
        raise ValueError(code)


def strict_json(raw):
    def pairs(items):
        result = {}
        for k, v in items:
            require(k not in result, 'DUPLICATE_KEY')
            result[k] = v
        return result
    return json.loads(raw, object_pairs_hook=pairs)


def exact_keys(obj, keys):
    require(isinstance(obj, dict) and set(obj) == set(keys), 'SCHEMA_FIELDS')


def matches(pattern, value):
    return isinstance(value, str) and pattern.fullmatch(value) is not None


def positive_int(value):
    return type(value) is int and value > 0


def load_inventory(path, pinned_sha):
    require(matches(HEX64, pinned_sha), 'INVENTORY_PIN')
    with path.open('rb') as f:
        raw = f.read(MAX_INVENTORY + 1)
    require(len(raw) <= MAX_INVENTORY, 'INVENTORY_BOUND')
    require(hashlib.sha256(raw).hexdigest() == pinned_sha, 'INVENTORY_HASH')
    inv = strict_json(raw)
    exact_keys(inv, ('schema', 'artifacts'))
    require(inv['schema'] == 'suprachat-retention-inventory/v1', 'SCHEMA_VERSION')
    items = inv['artifacts']
    require(isinstance(items, list) and 0 < len(items) <= MAX_ARTIFACTS, 'INVENTORY_COUNT')
    seen = set()
    total = 0
    for a in items:
        exact_keys(a, ('repository', 'head', 'run_id', 'artifact_id', 'sha256', 'size_bytes'))
        require(matches(REPO, a['repository']) and matches(HEX40, a['head']), 'SOURCE_PIN')
        require(positive_int(a['run_id']) and positive_int(a['artifact_id']), 'ARTIFACT_ID')
        require(matches(HEX64, a['sha256']) and positive_int(a['size_bytes']), 'ARTIFACT_PIN')
        identity = (a['repository'].lower(), a['artifact_id'])
        require(identity not in seen, 'DUPLICATE_ARTIFACT')
        seen.add(identity)
        total += a['size_bytes']
        require(total <= MAX_BYTES, 'ARTIFACT_BUDGET')
    return items


def verify(inventory, pin, custody):
    items = load_inventory(inventory, pin)
    require(custody.is_dir() and not custody.is_symlink(), 'CUSTODY_ROOT')
    # Flat content-addressed filenames; no caller-supplied path or extraction.
    checked = []
    for a in items:
        path = custody / (a['sha256'] + '.zip')
        require(not path.is_symlink(), 'SYMLINK_REFUSED')
        try:
            mode = path.stat().st_mode
        except FileNotFoundError:
            raise ValueError('MISSING_ARCHIVE') from None
        require(stat.S_ISREG(mode), 'NOT_REGULAR_FILE')
        with path.open('rb') as f:
            raw = f.read(a['size_bytes'] + 1)
        require(len(raw) == a['size_bytes'], 'SIZE_MISMATCH')
        require(hashlib.sha256(raw).hexdigest() == a['sha256'], 'ARCHIVE_HASH')
        checked.append({'repository': a['repository'], 'head': a['head'], 'run_id': a['run_id'],
                        'artifact_id': a['artifact_id'], 'sha256': a['sha256'], 'size_bytes': len(raw)})
    return {'schema': 'suprachat-retention-receipt/v1', 'result': 'BYTES_VERIFIED',
            'inventory_sha256': pin, 'artifacts': checked, 'count': len(checked),
            'inventory_completeness_verified': False, 'durability_verified': False,
            'closure_authorized': False}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('inventory', type=Path)
    parser.add_argument('inventory_sha256')
    parser.add_argument('custody', type=Path)
    args = parser.parse_args()
    try:
        receipt = verify(args.inventory, args.inventory_sha256, args.custody)
    except (OSError, ValueError, TypeError, RecursionError) as exc:
        print(json.dumps({'result': 'HOLD', 'reason': str(exc) if isinstance(exc, ValueError) else type(exc).__name__,
                          'closure_authorized': False}), file=sys.stderr)
        return 1
    print(json.dumps(receipt, sort_keys=True))
    return 0


if __name__ == '__main__':
    sys.exit(main())
