"""Read-only agreement check for an independently pinned evidence obligation set."""
import argparse
import hashlib
import json
from pathlib import Path
import re
import sys

MAX_BYTES = 65536
MAX_RECORDS = 128
HEX40 = re.compile(r'[0-9a-f]{40}\Z')
HEX64 = re.compile(r'[0-9a-f]{64}\Z')
REPO = re.compile(r'[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+\Z')
TERMINAL = {'success', 'failure', 'cancelled', 'skipped', 'timed_out', 'neutral', 'action_required', 'startup_failure', 'stale'}
BASE = {'repository', 'head', 'run_id', 'kind', 'id'}


def need(ok, code):
    if not ok:
        raise ValueError(code)


def unique(pairs):
    result = {}
    for key, value in pairs:
        need(key not in result, 'DUPLICATE_KEY')
        result[key] = value
    return result


def match(pattern, value):
    return isinstance(value, str) and pattern.fullmatch(value) is not None


def positive(value):
    return type(value) is int and value > 0


def digest(raw):
    return hashlib.sha256(raw).hexdigest()


def load(raw, pin, schema):
    need(len(raw) <= MAX_BYTES and match(HEX64, pin), 'INPUT_BOUND_OR_PIN')
    need(digest(raw) == pin, 'INPUT_HASH')
    doc = json.loads(raw, object_pairs_hook=unique)
    need(isinstance(doc, dict) and set(doc) == {'schema', 'records'} and doc['schema'] == schema, 'SCHEMA')
    records = doc['records']
    need(isinstance(records, list) and 0 < len(records) <= MAX_RECORDS, 'RECORD_COUNT')
    return records


def index(records, observed):
    result = {}
    for row in records:
        need(isinstance(row, dict), 'RECORD_TYPE')
        kind = row.get('kind')
        need(kind in ('artifact', 'job'), 'KIND')
        detail = {'sha256', 'size_bytes'} if kind == 'artifact' else {'attempt', 'conclusion', 'step_count'}
        need(set(row) == BASE | detail | ({'evidence'} if observed else set()), 'FIELDS')
        need(match(REPO, row['repository']) and match(HEX40, row['head']), 'SOURCE')
        need(positive(row['run_id']) and positive(row['id']), 'ID')
        if kind == 'artifact':
            need(match(HEX64, row['sha256']) and positive(row['size_bytes']), 'ARTIFACT_METADATA')
            key = (row['repository'].lower(), kind, row['id'])
            required_format = 'artifact-zip'
        else:
            need(positive(row['attempt']) and isinstance(row['conclusion'], str) and row['conclusion'] in TERMINAL and
                 type(row['step_count']) is int and row['step_count'] >= 0, 'JOB_DISPOSITION')
            need(row['conclusion'] != 'success' or row['step_count'] > 0, 'UNEXECUTED_SUCCESS')
            key = (row['repository'].lower(), kind, row['id'])
            required_format = 'job-log' if row['step_count'] else 'job-disposition'
        need(key not in result, 'DUPLICATE_ID')
        fields = {k: v for k, v in row.items() if k != 'evidence'}
        if observed:
            e = row['evidence']
            need(isinstance(e, dict) and set(e) == {'format', 'sha256', 'size_bytes'}, 'EVIDENCE_FIELDS')
            need(e['format'] == required_format and match(HEX64, e['sha256']) and positive(e['size_bytes']), 'EVIDENCE_METADATA')
            if kind == 'artifact':
                need((e['sha256'], e['size_bytes']) == (row['sha256'], row['size_bytes']), 'ARTIFACT_RECEIPT_MISMATCH')
        result[key] = fields
    return result


def verify(expected_raw, expected_pin, observed_raw, observed_pin):
    expected = index(load(expected_raw, expected_pin, 'suprachat-evidence-obligations/v1'), False)
    observed = index(load(observed_raw, observed_pin, 'suprachat-evidence-observations/v1'), True)
    need(expected.keys() == observed.keys(), 'COVERAGE_SET_MISMATCH')
    need(expected == observed, 'OCCURRENCE_MISMATCH')
    return {'result': 'DECLARED_COVERAGE_MATCH', 'records': len(expected), 'expected_sha256': expected_pin,
            'observed_sha256': observed_pin, 'authoritative_completeness_verified': False,
            'evidence_bytes_verified': False, 'durability_verified': False, 'closure_authorized': False}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('expected', type=Path)
    parser.add_argument('expected_sha256')
    parser.add_argument('observed', type=Path)
    parser.add_argument('observed_sha256')
    args = parser.parse_args()
    try:
        with args.expected.open('rb') as f:
            expected = f.read(MAX_BYTES + 1)
        with args.observed.open('rb') as f:
            observed = f.read(MAX_BYTES + 1)
        result = verify(expected, args.expected_sha256, observed, args.observed_sha256)
    except (OSError, ValueError, TypeError, RecursionError) as exc:
        print(json.dumps({'result': 'HOLD', 'reason': str(exc) if isinstance(exc, ValueError) else type(exc).__name__, 'closure_authorized': False}), file=sys.stderr)
        return 1
    print(json.dumps(result, sort_keys=True))
    return 0


if __name__ == '__main__':
    sys.exit(main())
