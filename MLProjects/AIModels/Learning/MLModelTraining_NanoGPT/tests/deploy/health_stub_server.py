"""Stub HTTP server for the deploy-script health-check tests (deploy.ps1 and deploy.sh).

Binds 127.0.0.1 on a free port, prints the port on the first line of stdout, and
serves fixed responses by path until killed. Standard library only (Python 3.7+).
GET /__served returns a JSON object counting responses per "<path> <status>", so tests
can check which requests were really made and what each one got back.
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
    # Exact rule ("Healthy")
    "/healthy": (200, TEXT, b"Healthy", {}),
    "/healthy-padded": (200, TEXT, b"  \r\n Healthy \n\n", {}),
    "/healthy-octet": (200, OCTET, b"Healthy", {}),
    "/healthy-inner-space": (200, TEXT, b"Heal thy", {}),
    "/healthy-lower": (200, TEXT, b"healthy", {}),
    "/healthy-nul": (200, TEXT, b"He\x00althy", {}),
    "/healthy-nul-end": (200, TEXT, b"Healthy\x00", {}),
    "/accepted": (202, TEXT, b"Healthy", {}),
    "/server-error": (500, TEXT, b"Healthy", {}),
    "/redirect": (302, TEXT, b"", {"Location": "/redirect-target"}),
    "/redirect-target": (200, TEXT, b"Healthy", {}),
    "/retry-count": (200, TEXT, b"Unhealthy", {}),
    # Grafana /api/health (JSON database rule)
    "/grafana-ok": (200, JSON, b'{"commit": "abc", "database": "ok", "version": "11.0.0"}', {}),
    "/grafana-ok-multiline": (200, JSON, b'{\n  "database":\n    "ok"\n}\n', {}),
    "/grafana-octet": (200, OCTET, b'{"database": "ok"}', {}),
    "/grafana-failing": (200, JSON, b'{"database": "failing"}', {}),
    "/grafana-nested": (200, JSON, b'{"database": "error", "nested": {"database": "ok"}}', {}),
    "/grafana-nested-only": (200, JSON, b'{"detail": {"database": "ok"}}', {}),
    "/grafana-array": (200, JSON, b'[{"database": "ok"}]', {}),
    "/grafana-trailing": (200, JSON, b'{"database": "ok"} garbage', {}),
    "/grafana-two-objects": (200, JSON, b'{"database": "ok"}{"database": "ok"}', {}),
    "/grafana-key-case": (200, JSON, b'{"Database": "ok"}', {}),
    "/grafana-value-case": (200, JSON, b'{"database": "OK"}', {}),
    "/grafana-non-string": (200, JSON, b'{"database": ["ok"]}', {}),
    "/grafana-nul": (200, JSON, b'{"database": "o\\u0000k"}', {}),
    "/grafana-text": (200, TEXT, b"ok", {}),
    # Prometheus /-/ready (exact text)
    "/prom-ready": (200, TEXT, b"Prometheus Server is Ready.\n", {}),
    "/prom-not-ready": (200, TEXT, b"Prometheus Server is Not Ready.\n", {}),
    "/prom-ready-prefixed": (200, TEXT, b"Not: Prometheus Server is Ready.\n", {}),
}

SERVED = Counter()
LOCK = threading.Lock()


class Handler(BaseHTTPRequestHandler):
    def _send(self, status, ctype, body, extra):
        self.send_response(status)
        self.send_header("Content-Type", ctype)
        self.send_header("Content-Length", str(len(body)))
        for key, value in extra.items():
            self.send_header(key, value)
        self.end_headers()
        self.wfile.write(body)

    def do_GET(self):
        if self.path == "/__served":
            with LOCK:
                body = json.dumps(dict(SERVED)).encode()
            self._send(200, JSON, body, {})
            return
        status, ctype, body, extra = ROUTES.get(self.path, (404, TEXT, b"not found", {}))
        with LOCK:
            SERVED[f"{self.path} {status}"] += 1
        self._send(status, ctype, body, extra)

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
