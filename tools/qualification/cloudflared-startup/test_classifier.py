import unittest
from classifier import classify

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

if __name__=="__main__":unittest.main()
