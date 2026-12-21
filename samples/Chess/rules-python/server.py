"""The chess rules service: POST /decide for the GrainWire rules room, GET /health for checks.

    python server.py [--host 127.0.0.1] [--port 5310]

It holds no state, so any number of copies can run behind a load balancer and any one can be restarted.

With the environment variable RULES_SECRET set, every request must carry a valid signature made with that secret
(the bridge's RulesOptions.SigningSecret); others are answered 401. Without it, the service answers anyone who can
reach it. See docs/rules-protocol.md for the signature.
"""

from __future__ import annotations

import argparse
import hashlib
import hmac
import json
import logging
import os
import sys
import time
import traceback
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

from chess_rules import decide

log = logging.getLogger("chess-rules")

# How far the signed timestamp may be from this machine's clock, either way, before a request is refused as old.
MAX_AGE_SECONDS = 300


def signature_is_valid(secret: str, timestamp: str | None, signature: str | None, body: bytes, now: float) -> bool:
    """Whether a request was signed with the secret, at a time within MAX_AGE_SECONDS of now.

    The signature is HMAC-SHA256, keyed with the secret's UTF-8 bytes, over the timestamp, a dot and the body exactly
    as received. It is sent as "v1=" and 64 lowercase hex digits.
    """
    if not timestamp or not signature or not timestamp.isascii() or not timestamp.isdigit():
        return False
    if abs(now - int(timestamp)) > MAX_AGE_SECONDS:
        return False
    expected = "v1=" + hmac.new(secret.encode(), timestamp.encode() + b"." + body, hashlib.sha256).hexdigest()
    return hmac.compare_digest(expected.encode(), signature.encode())


class Handler(BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"

    # Each keep-alive connection holds a worker thread while it waits for its next request. A connection idle this
    # long is closed and its thread released. The bridge drops idle connections sooner (15 s) and caps how many it
    # opens (Rules:MaxConcurrentCalls), so it never sends on a connection this side is closing.
    timeout = 30

    # The shared secret, or None to accept unsigned requests. Set by main() from RULES_SECRET.
    secret: str | None = None

    def do_POST(self) -> None:
        if self.path != "/decide":
            self.reply(404, {"error": "not found"})
            return
        if "Content-Length" not in self.headers:
            # http.server cannot read chunked bodies; the bridge always sends a Content-Length.
            self.reply(411, {"error": "a Content-Length is required"})
            return
        body = self.rfile.read(int(self.headers["Content-Length"]))
        if self.secret is not None and not signature_is_valid(
                self.secret,
                self.headers.get("GrainWire-Timestamp"),
                self.headers.get("GrainWire-Signature"),
                body,
                time.time()):
            log.warning("refused a request with a missing, wrong or old signature from %s", self.client_address[0])
            self.reply(401, {"error": "the signature is missing, wrong or too old"})
            return
        try:
            decision = decide(json.loads(body))
        except Exception as error:  # noqa: BLE001 - any failure is an error for the room, which undoes the operation
            log.error("decide failed: %s\n%s", error, traceback.format_exc())
            self.reply(500, {"error": str(error)})
            return
        self.reply(200, decision)

    def do_GET(self) -> None:
        if self.path == "/health":
            self.reply(200, {"status": "ok"})
        else:
            self.reply(404, {"error": "not found"})

    def reply(self, status: int, body: dict) -> None:
        data = json.dumps(body).encode()
        self.send_response(status)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(data)))
        self.end_headers()
        self.wfile.write(data)

    def log_message(self, format: str, *args) -> None:  # noqa: A002 - the base class's name
        log.debug(format, *args)


class Server(ThreadingHTTPServer):
    daemon_threads = True

    def handle_error(self, request, client_address) -> None:
        # The bridge keeps connections open between calls; when it stops, they are reset. That is not an error.
        if not isinstance(sys.exc_info()[1], ConnectionError):
            super().handle_error(request, client_address)


def main() -> None:
    parser = argparse.ArgumentParser(description="Chess rules for the GrainWire rules room sample.")
    parser.add_argument("--host", default="127.0.0.1")
    parser.add_argument("--port", type=int, default=5310)
    args = parser.parse_args()

    logging.basicConfig(level=logging.INFO, format="%(asctime)s %(levelname)s %(message)s")
    Handler.secret = os.environ.get("RULES_SECRET") or None
    server = Server((args.host, args.port), Handler)
    log.info("Chess rules listening on http://%s:%d (%s)", args.host, args.port,
             "requests must be signed" if Handler.secret else "unsigned requests accepted: set RULES_SECRET to require a signature")
    try:
        server.serve_forever()
    except KeyboardInterrupt:
        pass


if __name__ == "__main__":
    main()
