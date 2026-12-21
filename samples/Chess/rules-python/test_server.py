"""Tests for the signature check of server.py, against the example in docs/rules-golden/signature.json.

    python -m unittest
"""

from __future__ import annotations

import hashlib
import hmac
import http.client
import json
import threading
import time
import unittest
from pathlib import Path

from server import MAX_AGE_SECONDS, Handler, Server, signature_is_valid

GOLDEN = json.loads((Path(__file__).resolve().parents[3] / "docs" / "rules-golden" / "signature.json").read_text("utf-8"))
SECRET = GOLDEN["secret"]
TIMESTAMP = GOLDEN["timestamp"]
BODY = GOLDEN["body"].encode()
SIGNATURE = GOLDEN["signature"]
NOW = int(TIMESTAMP)


class SignatureTests(unittest.TestCase):
    def test_the_golden_example_is_accepted(self):
        self.assertTrue(signature_is_valid(SECRET, TIMESTAMP, SIGNATURE, BODY, NOW))

    def test_a_timestamp_a_little_off_either_way_is_accepted(self):
        self.assertTrue(signature_is_valid(SECRET, TIMESTAMP, SIGNATURE, BODY, NOW + MAX_AGE_SECONDS))
        self.assertTrue(signature_is_valid(SECRET, TIMESTAMP, SIGNATURE, BODY, NOW - MAX_AGE_SECONDS))

    def test_a_changed_body_is_refused(self):
        changed = BODY.replace(b'"to":"e4"', b'"to":"e5"')
        self.assertNotEqual(changed, BODY)
        self.assertFalse(signature_is_valid(SECRET, TIMESTAMP, SIGNATURE, changed, NOW))

    def test_an_old_timestamp_is_refused(self):
        self.assertFalse(signature_is_valid(SECRET, TIMESTAMP, SIGNATURE, BODY, NOW + MAX_AGE_SECONDS + 1))

    def test_a_changed_timestamp_is_refused(self):
        self.assertFalse(signature_is_valid(SECRET, str(NOW + 1), SIGNATURE, BODY, NOW))

    def test_a_missing_header_is_refused(self):
        self.assertFalse(signature_is_valid(SECRET, None, SIGNATURE, BODY, NOW))
        self.assertFalse(signature_is_valid(SECRET, TIMESTAMP, None, BODY, NOW))

    def test_another_secret_or_scheme_is_refused(self):
        self.assertFalse(signature_is_valid("another-secret-of-at-least-32-characters", TIMESTAMP, SIGNATURE, BODY, NOW))
        self.assertFalse(signature_is_valid(SECRET, TIMESTAMP, SIGNATURE.replace("v1=", "v2="), BODY, NOW))
        self.assertFalse(signature_is_valid(SECRET, TIMESTAMP, SIGNATURE[3:], BODY, NOW))

    def test_a_timestamp_that_is_not_a_whole_number_is_refused(self):
        self.assertFalse(signature_is_valid(SECRET, "-1", SIGNATURE, BODY, NOW))
        self.assertFalse(signature_is_valid(SECRET, "1766311200.5", SIGNATURE, BODY, NOW))


class SignedServerTests(unittest.TestCase):
    """The server itself, with RULES_SECRET set: a signed request is answered, an unsigned one is refused with 401."""

    def setUp(self):
        Handler.secret = SECRET
        self.server = Server(("127.0.0.1", 0), Handler)
        self.thread = threading.Thread(target=self.server.serve_forever, daemon=True)
        self.thread.start()

    def tearDown(self):
        self.server.shutdown()
        self.server.server_close()
        self.thread.join(timeout=5)
        Handler.secret = None

    def post(self, body: bytes, headers: dict[str, str]) -> tuple[int, dict]:
        connection = http.client.HTTPConnection("127.0.0.1", self.server.server_address[1], timeout=5)
        try:
            connection.request("POST", "/decide", body=body, headers={"Content-Type": "application/json", **headers})
            response = connection.getresponse()
            return response.status, json.loads(response.read())
        finally:
            connection.close()

    def test_a_request_signed_now_is_answered(self):
        body = json.dumps({
            "version": 1,
            "roomType": "chess",
            "roomId": "g1",
            "now": "2026-12-21T10:00:00+00:00",
            "input": {"kind": "create", "player": "alice", "data": {"minutes": 5}},
        }).encode()
        timestamp = str(int(time.time()))
        signature = "v1=" + hmac.new(SECRET.encode(), timestamp.encode() + b"." + body, hashlib.sha256).hexdigest()
        status, decision = self.post(body, {"GrainWire-Timestamp": timestamp, "GrainWire-Signature": signature})
        self.assertEqual(status, 200)
        self.assertEqual(decision["state"]["initialMs"], 5 * 60_000)

    def test_an_unsigned_request_is_refused(self):
        status, _ = self.post(BODY, {})
        self.assertEqual(status, 401)

    def test_the_golden_request_is_refused_today_because_it_is_old(self):
        status, _ = self.post(BODY, {"GrainWire-Timestamp": TIMESTAMP, "GrainWire-Signature": SIGNATURE})
        self.assertEqual(status, 401)


if __name__ == "__main__":
    unittest.main()
