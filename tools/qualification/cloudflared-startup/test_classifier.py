import io
import unittest
from classifier import classify, MAX_LOG
from native_screen import classify_log

class ClassifierChecks(unittest.TestCase):
    def test_exact_status_not_body(self):
        for status in (400,429,503):
            self.assertEqual(classify(f"quick tunnel provisioning failed with status {status}: PRIVATE".encode()),
                {"category":"provisioning_http_status","status":status})
    def test_specific_errors(self):
        for message,category in [
            (b"failed to unmarshal quick Tunnel: PRIVATE","provisioning_json"),
            (b"failed to read quick-tunnel response","provisioning_response_read"),
            (b"quick tunnel provisioning response exceeds maximum size","provisioning_response_oversize"),
            (b"failed to parse quick Tunnel ID","provisioning_id"),
            (b"failed to build quick tunnel request","provisioning_request_build"),
            (b"failed to request quick Tunnel","provisioning_request"),
            (b"quick tunnel provisioning failed","provisioning_unsuccessful")]:
            self.assertEqual(classify(message),{"category":category,"status":None})
    def test_ambiguity_and_unknown(self):
        self.assertEqual(classify(b"quick tunnel provisioning failed with status 429; quick tunnel provisioning failed with status 503"),
                         {"category":"ambiguous_status","status":None})
        self.assertEqual(classify(b"PRIVATE URL status 503"),{"category":"unclassified","status":None})
    def test_bounded_input(self):
        with self.assertRaises(ValueError):classify(b'x'*65537)

    def test_conflicting_error_families_abstain(self):
        for raw in (
            b"failed to unmarshal quick tunnel\nfailed to parse quick tunnel id",
            b"quick tunnel provisioning failed with status 429\nfailed to unmarshal quick tunnel",
            b"failed to parse quick tunnel id\nquick tunnel provisioning failed",
        ):
            self.assertEqual(classify(raw), {"category":"ambiguous_error_family","status":None})
            self.assertEqual(classify(b"\n".join(reversed(raw.split(b"\n")))),
                             {"category":"ambiguous_error_family","status":None})
    def test_malformed_status_abstains(self):
        for raw in (b"429abc", b"4290", b"000", b"", b"429_foo"):
            self.assertEqual(classify(b"quick tunnel provisioning failed with status " + raw),
                             {"category":"malformed_status","status":None})
        self.assertEqual(classify(b"quick tunnel provisioning failed with status 429\nquick tunnel provisioning failed with status 503x"),
                         {"category":"malformed_status","status":None})
    def test_duplicate_witness_does_not_create_ambiguity(self):
        self.assertEqual(classify(b"quick tunnel provisioning failed with status 429\nquick tunnel provisioning failed with status 429"),
                         {"category":"provisioning_http_status","status":429})
        self.assertEqual(classify(b"failed to parse quick tunnel id\nfailed to parse quick tunnel id"),
                         {"category":"provisioning_id","status":None})
        self.assertEqual(classify(b'x'*65536), {"category":"unclassified","status":None})

    def test_native_log_reader_refuses_truncated_prefix(self):
        hint = b"quick tunnel provisioning failed with status 429\n"
        exact = hint + b"x" * (MAX_LOG - len(hint))
        self.assertEqual(classify_log(io.BytesIO(exact)),
                         {"category":"provisioning_http_status","status":429})
        self.assertEqual(classify_log(io.BytesIO(exact + b"x")),
                         {"category":"unbounded_diagnostic_input","status":None})
        self.assertEqual(classify_log(io.BytesIO(exact + b"\nfailed to parse quick tunnel id")),
                         {"category":"unbounded_diagnostic_input","status":None})

if __name__=="__main__":unittest.main()
