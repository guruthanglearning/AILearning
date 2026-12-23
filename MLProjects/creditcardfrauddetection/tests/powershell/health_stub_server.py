"""Stub HTTP server for the Pester tests of scripts/powershell/Assert-Healthy.ps1.

Binds 127.0.0.1 on a free port, prints the port on the first line of stdout, and
serves fixed responses by path until killed. Standard library only (Python 3.7+).
GET /__stats returns a JSON object of request counts per path, and GET /__served counts
per "<path> <status>", so tests can check which requests were really made (e.g. that a
redirect target was never requested) and what each one actually got back.
"""

import json
import sys
import threading
from collections import Counter
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

JSON = "application/json"
TEXT = "text/plain; charset=utf-8"
OCTET = "application/octet-stream"

# path -> (status, content type, body, extra headers)
ROUTES = {
    "/exact-ok": (200, TEXT, b"ok\n", {}),
    "/exact-upper": (200, TEXT, b"OK", {}),
    "/exact-octet": (200, OCTET, b"ok", {}),
    "/json-healthy": (200, JSON, b'{"status": "healthy", "version": "1.0"}', {}),
    "/json-octet": (200, OCTET, b'{"status": "healthy"}', {}),
    "/json-unhealthy": (200, JSON, b'{"status": "degraded"}', {}),
    "/json-key-case": (200, JSON, b'{"Status": "healthy"}', {}),
    "/json-value-case": (200, JSON, b'{"status": "Healthy"}', {}),
    "/json-non-string": (200, JSON, b'{"status": ["healthy"]}', {}),
    "/json-root-array": (200, JSON, b'[{"status": "healthy"}]', {}),
    "/json-nested": (200, JSON, b'{"detail": {"status": "healthy"}}', {}),
    "/json-invalid": (200, JSON, b'{"status": "healthy"', {}),
    "/json-empty-object": (200, JSON, b"{}", {}),
    "/server-error": (500, JSON, b'{"status": "healthy"}', {}),
    "/redirect": (302, TEXT, b"", {"Location": "/redirect-target"}),
    "/redirect-target": (200, JSON, b'{"status": "healthy"}', {}),
    "/retry-count": (200, TEXT, b"not ok", {}),
    "/multi-good": (200, JSON, b'{"status": "healthy"}', {}),
}

HITS = Counter()
SERVED = Counter()
HITS_LOCK = threading.Lock()


class Handler(BaseHTTPRequestHandler):
    def do_GET(self):
        if self.path in ("/__stats", "/__served"):
            with HITS_LOCK:
                body = json.dumps(dict(HITS if self.path == "/__stats" else SERVED)).encode()
            self.send_response(200)
            self.send_header("Content-Type", JSON)
            self.send_header("Content-Length", str(len(body)))
            self.end_headers()
            self.wfile.write(body)
            return
        with HITS_LOCK:
            HITS[self.path] += 1
        if self.path == "/host-check":
            # Healthy only when the Host header names the expected virtual host
            ok = self.headers.get("Host", "").split(":")[0] == "api.example.test"
            route = (200, JSON, b'{"status": "healthy"}' if ok else b'{"status": "wrong-host"}', {})
        else:
            route = ROUTES.get(self.path, (404, TEXT, b"not found", {}))
        status, ctype, body, extra = route
        with HITS_LOCK:
            SERVED[f"{self.path} {status}"] += 1
        self.send_response(status)
        self.send_header("Content-Type", ctype)
        self.send_header("Content-Length", str(len(body)))
        for key, value in extra.items():
            self.send_header(key, value)
        self.end_headers()
        self.wfile.write(body)

    def log_message(self, *args):
        pass


def main():
    server = ThreadingHTTPServer(("127.0.0.1", 0), Handler)
    print(server.server_address[1], flush=True)
    try:
        server.serve_forever()
    except KeyboardInterrupt:
        pass
    return 0


if __name__ == "__main__":
    sys.exit(main())
