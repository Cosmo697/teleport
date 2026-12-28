#!/usr/bin/env python3
"""
Minimal zero-dependency Teleport @handle directory / short-code rendezvous server.

Usage:
    python scripts/directory-server.py --host 0.0.0.0 --port 8787

Endpoints:
    POST /api/v1/handles           {"handle": "alice", "ticket": "teleport://pair/..."}
    GET  /api/v1/handles/<handle>  -> {"handle": "alice", "ticket": "teleport://pair/...", "expires_at": ...}
"""

import argparse
import json
import re
import threading
import time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

HANDLE_RE = re.compile(r"^[a-z0-9._-]{2,32}$")
DEFAULT_TTL_SEC = 7 * 24 * 3600

_lock = threading.Lock()
_store: dict[str, tuple[str, float]] = {}


def normalize_handle(raw: str) -> str | None:
    h = (raw or "").strip().lstrip("@").lower()
    return h if HANDLE_RE.match(h) else None


class DirectoryHandler(BaseHTTPRequestHandler):
    def _send_json(self, code: int, payload: dict) -> None:
        body = json.dumps(payload).encode("utf-8")
        self.send_response(code)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)

    def do_GET(self) -> None:
        prefix = "/api/v1/handles/"
        if not self.path.startswith(prefix):
            self._send_json(404, {"error": "not found"})
            return
        handle = normalize_handle(self.path[len(prefix):].split("?", 1)[0])
        if not handle:
            self._send_json(400, {"error": "invalid handle"})
            return
        now = time.time()
        with _lock:
            item = _store.get(handle)
            if not item or item[1] < now:
                _store.pop(handle, None)
                self._send_json(404, {"error": "handle not found"})
                return
            ticket, exp = item
        self._send_json(200, {"handle": handle, "ticket": ticket, "expires_at": int(exp)})

    def do_POST(self) -> None:
        if self.path.rstrip("/") != "/api/v1/handles":
            self._send_json(404, {"error": "not found"})
            return
        try:
            length = int(self.headers.get("Content-Length", "0"))
            if length <= 0 or length > 32768:
                self._send_json(400, {"error": "invalid body size"})
                return
            data = json.loads(self.rfile.read(length).decode("utf-8"))
        except Exception:
            self._send_json(400, {"error": "invalid json"})
            return

        handle = normalize_handle(data.get("handle", ""))
        ticket = (data.get("ticket") or "").strip()
        if not handle or not ticket.startswith("teleport://pair/"):
            self._send_json(400, {"error": "require valid handle and teleport://pair/ ticket"})
            return

        exp = time.time() + DEFAULT_TTL_SEC
        with _lock:
            _store[handle] = (ticket, exp)
        self._send_json(200, {"handle": handle, "registered": True, "expires_at": int(exp)})

    def log_message(self, fmt: str, *args) -> None:
        print(f"[directory] {self.address_string()} - {fmt % args}")


def main() -> None:
    parser = argparse.ArgumentParser(description="Teleport @handle directory server")
    parser.add_argument("--host", default="127.0.0.1")
    parser.add_argument("--port", type=int, default=8787)
    args = parser.parse_args()

    server = ThreadingHTTPServer((args.host, args.port), DirectoryHandler)
    print(f"Teleport Directory Server listening on http://{args.host}:{args.port}")
    try:
        server.serve_forever()
    except KeyboardInterrupt:
        print("\nShutting down.")


if __name__ == "__main__":
    main()
