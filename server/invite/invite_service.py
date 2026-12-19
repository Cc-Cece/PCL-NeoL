#!/usr/bin/env python3
"""NeoL (PCL 森域长物修改版) invite-code verification service.

Python standard library only. Verifies a 6-character invite code against a
local JSON file that stores only salted SHA-256 hashes, and returns the bound
game name plus Mumble connection parameters.

Endpoints (the /invite prefix is accepted as well, for reverse proxies that
mount the service under a path):
  GET  /health          -> {"ok": true, "service": "neol-invite", "version": 1}
  POST /verify {"code": "K7QX3M"}
                        -> 200 {"ok": true, "name": ..., "admin": bool,
                                "mumble": {"host": ..., "port": 8706}}
                        -> 401 {"ok": false, "error": "invalid_code"}   (uniform)
                        -> 429 {"ok": false, "error": "rate_limited",
                                "retry_after": <seconds>}

Security notes:
  - Codes are never stored or logged in plaintext; only sha256(salt:code).
  - All entries are compared with hmac.compare_digest on every request so
    response timing does not reveal which entry (if any) matched.
  - Failure responses are identical for wrong / malformed / disabled codes.
  - Per-IP rate limiting: 30 requests/minute, and 5 failures lock the IP
    for 15 minutes. Lock state is in-memory (a restart clears it).
  - X-Forwarded-For is honoured only when the direct peer is loopback
    (i.e. the local reverse proxy), never from arbitrary clients.
  - Bind to loopback and put HTTPS (Caddy) in front; do not expose plain
    HTTP publicly, the code would travel in cleartext.

Configuration via environment:
  INVITE_HOST        bind address   (default 127.0.0.1)
  INVITE_PORT        bind port      (default 18085)
  INVITE_CODES_FILE  codes JSON     (default /opt/neol-invite/codes.json)
  MUMBLE_HOST        returned host  (default 47.122.127.164)
  MUMBLE_PORT        returned port  (default 8706)
"""

import hashlib
import hmac
import json
import os
import threading
import time
from collections import defaultdict, deque
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

HOST = os.environ.get("INVITE_HOST", "127.0.0.1")
PORT = int(os.environ.get("INVITE_PORT", "18085"))
CODES_FILE = os.environ.get("INVITE_CODES_FILE", "/opt/neol-invite/codes.json")
MUMBLE_HOST = os.environ.get("MUMBLE_HOST", "47.122.127.164")
MUMBLE_PORT = int(os.environ.get("MUMBLE_PORT", "8706"))

MAX_BODY = 1024
REQ_LIMIT = 30            # requests per IP per minute
REQ_WINDOW = 60
FAIL_LIMIT = 5            # failures before lock
LOCK_SECONDS = 15 * 60    # lock duration


def load_codes():
    with open(CODES_FILE, "r", encoding="utf-8") as f:
        data = json.load(f)
    entries = data.get("codes", [])
    for e in entries:
        e.setdefault("admin", False)
        e.setdefault("enabled", True)
    return entries


CODES = load_codes()


def normalize(code):
    if not isinstance(code, str):
        return ""
    return code.strip().upper().replace("-", "").replace(" ", "")


def check_code(code):
    """Return the matching entry or None. Compares against every entry."""
    norm = normalize(code)
    matched = None
    for e in CODES:
        digest = hashlib.sha256(
            (e["salt"] + ":" + norm).encode("utf-8")
        ).hexdigest()
        if hmac.compare_digest(digest, e["hash"]) and e.get("enabled", True):
            matched = e
    return matched


class RateLimiter:
    def __init__(self):
        self.lock = threading.Lock()
        self.requests = defaultdict(deque)   # ip -> deque[timestamps]
        self.failures = defaultdict(deque)   # ip -> deque[timestamps]
        self.locked_until = {}               # ip -> timestamp

    def check(self, ip):
        """Return retry_after seconds if limited/locked, else 0."""
        now = time.time()
        with self.lock:
            until = self.locked_until.get(ip, 0)
            if until > now:
                return int(until - now) + 1
            q = self.requests[ip]
            while q and q[0] <= now - REQ_WINDOW:
                q.popleft()
            if len(q) >= REQ_LIMIT:
                return int(q[0] + REQ_WINDOW - now) + 1
            q.append(now)
            return 0

    def record_failure(self, ip):
        now = time.time()
        with self.lock:
            q = self.failures[ip]
            while q and q[0] <= now - LOCK_SECONDS:
                q.popleft()
            q.append(now)
            if len(q) >= FAIL_LIMIT:
                self.locked_until[ip] = now + LOCK_SECONDS
                q.clear()
                return True
            return False

    def record_success(self, ip):
        with self.lock:
            self.failures.pop(ip, None)


LIMITER = RateLimiter()


class Handler(BaseHTTPRequestHandler):
    server_version = "neol-invite/1"
    protocol_version = "HTTP/1.1"

    def log_message(self, fmt, *args):
        pass  # we log ourselves, without request bodies / codes

    def client_ip(self):
        peer = self.client_address[0]
        if peer in ("127.0.0.1", "::1"):
            xff = self.headers.get("X-Forwarded-For", "")
            if xff:
                return xff.split(",")[0].strip()
        return peer

    def send_json(self, status, obj, extra_headers=None):
        body = json.dumps(obj, ensure_ascii=False).encode("utf-8")
        self.send_response(status)
        self.send_header("Content-Type", "application/json; charset=utf-8")
        self.send_header("Content-Length", str(len(body)))
        self.send_header("Cache-Control", "no-store")
        if extra_headers:
            for k, v in extra_headers.items():
                self.send_header(k, v)
        self.end_headers()
        self.wfile.write(body)

    @staticmethod
    def route(path):
        path = path.split("?", 1)[0].rstrip("/") or "/"
        if path.startswith("/invite/"):
            path = path[len("/invite"):]
        return path

    def do_GET(self):
        if self.route(self.path) == "/health":
            self.send_json(200, {"ok": True, "service": "neol-invite",
                                 "version": 1})
        else:
            self.send_json(404, {"ok": False, "error": "not_found"})

    def do_POST(self):
        if self.route(self.path) != "/verify":
            self.send_json(404, {"ok": False, "error": "not_found"})
            return
        ip = self.client_ip()
        retry = LIMITER.check(ip)
        if retry:
            print(f"verify ip={ip} result=rate_limited retry_after={retry}",
                  flush=True)
            self.send_json(429, {"ok": False, "error": "rate_limited",
                                 "retry_after": retry},
                           {"Retry-After": str(retry)})
            return
        try:
            length = int(self.headers.get("Content-Length") or 0)
        except ValueError:
            length = 0
        code = ""
        if 0 < length <= MAX_BODY:
            try:
                payload = json.loads(self.rfile.read(length).decode("utf-8"))
                if isinstance(payload, dict):
                    code = payload.get("code", "")
            except (ValueError, UnicodeDecodeError):
                code = ""
        elif length > MAX_BODY:
            self.rfile.read(min(length, 65536))
        entry = check_code(code) if code else None
        if entry is None:
            locked = LIMITER.record_failure(ip)
            print(f"verify ip={ip} result=fail locked_now={locked}",
                  flush=True)
            self.send_json(401, {"ok": False, "error": "invalid_code"})
            return
        LIMITER.record_success(ip)
        print(f"verify ip={ip} result=ok name={entry['name']} "
              f"admin={bool(entry.get('admin'))}", flush=True)
        self.send_json(200, {
            "ok": True,
            "name": entry["name"],
            "admin": bool(entry.get("admin", False)),
            "mumble": {"host": MUMBLE_HOST, "port": MUMBLE_PORT},
        })


def main():
    server = ThreadingHTTPServer((HOST, PORT), Handler)
    print(f"neol-invite listening on {HOST}:{PORT}, "
          f"{len(CODES)} codes loaded, mumble={MUMBLE_HOST}:{MUMBLE_PORT}",
          flush=True)
    server.serve_forever()


if __name__ == "__main__":
    main()
