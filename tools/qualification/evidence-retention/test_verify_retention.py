import hashlib
import json
from pathlib import Path
import tempfile
import unittest
from verify_retention import verify


def digest(raw):
    return hashlib.sha256(raw).hexdigest()


class RetentionTests(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.root = Path(self.tmp.name)
        self.custody = self.root / 'custody'
        self.custody.mkdir()
        self.inventory = self.root / 'inventory.json'
        self.raw = b'synthetic historical evidence'
        self.a = {'repository': 'example/project', 'head': 'a' * 40, 'run_id': 9,
                  'artifact_id': 11, 'sha256': digest(self.raw), 'size_bytes': len(self.raw)}
        self.file = self.custody / (self.a['sha256'] + '.zip')
        self.file.write_bytes(self.raw)
        self.inv = {'schema': 'suprachat-retention-inventory/v1', 'artifacts': [self.a]}

    def tearDown(self):
        self.tmp.cleanup()

    def run_inventory(self, inv=None, raw=None, pin=None):
        if raw is None:
            raw = json.dumps(self.inv if inv is None else inv).encode()
        self.inventory.write_bytes(raw)
        return verify(self.inventory, pin or digest(raw), self.custody)

    def reject(self, code, **kwargs):
        with self.assertRaisesRegex(ValueError, '^' + code + '$'):
            self.run_inventory(**kwargs)

    def test_exact_bytes_no_authority(self):
        result = self.run_inventory()
        self.assertEqual(result['result'], 'BYTES_VERIFIED')
        self.assertEqual(result['count'], 1)
        for field in ('inventory_completeness_verified', 'durability_verified', 'closure_authorized'):
            self.assertIs(result[field], False)

    def test_inventory_substitution(self):
        self.reject('INVENTORY_HASH', pin='0' * 64)

    def test_duplicate_key(self):
        self.reject('DUPLICATE_KEY', raw=b'{"schema":1,"schema":2,"artifacts":[]}')

    def test_empty_inventory(self):
        self.reject('INVENTORY_COUNT', inv=dict(self.inv, artifacts=[]))

    def test_duplicate_identity(self):
        self.reject('DUPLICATE_ARTIFACT', inv=dict(self.inv, artifacts=[self.a, dict(self.a, repository='EXAMPLE/project')]))

    def test_invalid_source(self):
        self.reject('SOURCE_PIN', inv=dict(self.inv, artifacts=[dict(self.a, head='main')]))

    def test_boolean_id(self):
        self.reject('ARTIFACT_ID', inv=dict(self.inv, artifacts=[dict(self.a, artifact_id=True)]))

    def test_path_injection(self):
        self.reject('ARTIFACT_PIN', inv=dict(self.inv, artifacts=[dict(self.a, sha256='../other')]))

    def test_unexpected_authority(self):
        self.reject('SCHEMA_FIELDS', inv=dict(self.inv, closure_authorized=True))

    def test_budget(self):
        self.reject('ARTIFACT_BUDGET', inv=dict(self.inv, artifacts=[dict(self.a, size_bytes=2**25)]))

    def test_missing(self):
        self.file.unlink()
        self.reject('MISSING_ARCHIVE')

    def test_corrupted_same_size(self):
        self.file.write_bytes(b'x' * len(self.raw))
        self.reject('ARCHIVE_HASH')

    def test_wrong_size(self):
        self.file.write_bytes(self.raw + b'x')
        self.reject('SIZE_MISMATCH')

    def test_symlink(self):
        target = self.root / 'other.zip'
        target.write_bytes(self.raw)
        self.file.unlink()
        try:
            self.file.symlink_to(target)
        except (OSError, NotImplementedError):
            self.skipTest('symlink not available')
        self.reject('SYMLINK_REFUSED')

    def test_nonregular(self):
        self.file.unlink()
        self.file.mkdir()
        self.reject('NOT_REGULAR_FILE')


if __name__ == '__main__':
    unittest.main()
