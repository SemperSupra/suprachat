import json
import unittest
from check_coverage import digest, verify


def encode(schema, records):
    return json.dumps({'schema': schema, 'records': records}, sort_keys=True).encode()


class CoverageTests(unittest.TestCase):
    def setUp(self):
        base = {'repository': 'example/project', 'head': 'a' * 40, 'run_id': 9}
        self.a = dict(base, kind='artifact', id=11, sha256='b' * 64, size_bytes=20)
        self.j = dict(base, kind='job', id=12, attempt=1, conclusion='failure', step_count=3)
        self.c = dict(base, kind='job', id=13, attempt=2, conclusion='cancelled', step_count=0)
        self.expected = [self.a, self.j, self.c]
        self.observed = [dict(self.a, evidence={'format': 'artifact-zip', 'sha256': 'b' * 64, 'size_bytes': 20}),
                         dict(self.j, evidence={'format': 'job-log', 'sha256': 'c' * 64, 'size_bytes': 50}),
                         dict(self.c, evidence={'format': 'job-disposition', 'sha256': 'd' * 64, 'size_bytes': 80})]

    def run_case(self, expected=None, observed=None, pin=None):
        a = encode('suprachat-evidence-obligations/v1', self.expected if expected is None else expected)
        b = encode('suprachat-evidence-observations/v1', self.observed if observed is None else observed)
        return verify(a, pin or digest(a), b, digest(b))

    def reject(self, code, **kwargs):
        with self.assertRaisesRegex(ValueError, '^' + code + '$'):
            self.run_case(**kwargs)

    def test_exact_coverage_no_authority(self):
        r = self.run_case(observed=list(reversed(self.observed)))
        self.assertEqual((r['result'], r['records']), ('DECLARED_COVERAGE_MATCH', 3))
        self.assertTrue(all(r[k] is False for k in ('authoritative_completeness_verified', 'evidence_bytes_verified', 'durability_verified', 'closure_authorized')))

    def test_missing_cancelled_receipt(self):
        self.reject('COVERAGE_SET_MISMATCH', observed=self.observed[:2])

    def test_extra_receipt(self):
        self.reject('COVERAGE_SET_MISMATCH', observed=self.observed + [dict(self.observed[2], id=14)])

    def test_duplicate_identity(self):
        self.reject('DUPLICATE_ID', observed=self.observed + [dict(self.observed[2], attempt=3)])

    def test_attempt_substitution(self):
        self.reject('OCCURRENCE_MISMATCH', observed=self.observed[:2] + [dict(self.observed[2], attempt=3)])

    def test_head_substitution(self):
        self.reject('OCCURRENCE_MISMATCH', observed=[dict(self.observed[0], head='f' * 40)] + self.observed[1:])

    def test_run_substitution(self):
        self.reject('OCCURRENCE_MISMATCH', observed=[dict(self.observed[0], run_id=10)] + self.observed[1:])

    def test_nonterminal(self):
        self.reject('JOB_DISPOSITION', observed=self.observed[:1] + [dict(self.observed[1], conclusion='in_progress')] + self.observed[2:])

    def test_unexecuted_success(self):
        self.reject('UNEXECUTED_SUCCESS', observed=self.observed[:2] + [dict(self.observed[2], conclusion='success')])

    def test_negative_relabel(self):
        self.reject('OCCURRENCE_MISMATCH', observed=self.observed[:1] + [dict(self.observed[1], conclusion='success')] + self.observed[2:])

    def test_artifact_digest_substitution(self):
        e = dict(self.observed[0]['evidence'], sha256='e' * 64)
        self.reject('ARTIFACT_RECEIPT_MISMATCH', observed=[dict(self.observed[0], evidence=e)] + self.observed[1:])

    def test_cancelled_log_invention(self):
        e = dict(self.observed[2]['evidence'], format='job-log')
        self.reject('EVIDENCE_METADATA', observed=self.observed[:2] + [dict(self.observed[2], evidence=e)])

    def test_bool_attempt(self):
        self.reject('JOB_DISPOSITION', observed=self.observed[:2] + [dict(self.observed[2], attempt=True)])

    def test_pin_substitution(self):
        self.reject('INPUT_HASH', pin='0' * 64)

    def test_unknown_authority_field(self):
        self.reject('FIELDS', observed=[dict(self.observed[0], closure_authorized=True)] + self.observed[1:])

    def test_empty_expected(self):
        self.reject('RECORD_COUNT', expected=[])

    def test_duplicate_json_key(self):
        a = b'{"schema":"suprachat-evidence-obligations/v1","schema":"suprachat-evidence-obligations/v1","records":[]}'
        b = encode('suprachat-evidence-observations/v1', self.observed)
        with self.assertRaisesRegex(ValueError, '^DUPLICATE_KEY$'):
            verify(a, digest(a), b, digest(b))


if __name__ == '__main__':
    unittest.main()
