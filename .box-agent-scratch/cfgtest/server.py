import base64
import os
import socket
import sys
import threading
from http.server import ThreadingHTTPServer, BaseHTTPRequestHandler

PORT = int(sys.argv[1])
SIZE = int(sys.argv[2]) if len(sys.argv) > 2 else 16 * 1024 * 1024
DATA = base64.b64encode(os.urandom(SIZE // 4 * 3))[:SIZE]
STATS = {"bytes": 0, "requests": 0}
LOCK = threading.Lock()


class Handler(BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"

    def log_message(self, *a):
        pass

    def do_GET(self):
        if self.path == "/stats":
            body = ('{"bytes": %d, "requests": %d}' % (STATS["bytes"], STATS["requests"])).encode()
            self.send_response(200)
            self.send_header("Content-Length", str(len(body)))
            self.end_headers()
            self.wfile.write(body)
            return
        with LOCK:
            STATS["requests"] += 1
        rng = self.headers.get("Range")
        if rng:
            a, b = rng.split("=")[1].split("-")
            start = int(a)
            end = int(b) if b else len(DATA) - 1
            chunk = DATA[start:end + 1]
            self.send_response(206)
            self.send_header("Content-Range", "bytes %d-%d/%d" % (start, end, len(DATA)))
        else:
            chunk = DATA
            self.send_response(200)
        self.send_header("Content-Length", str(len(chunk)))
        self.send_header("Accept-Ranges", "bytes")
        self.end_headers()
        step = 64 * 1024
        for i in range(0, len(chunk), step):
            try:
                self.wfile.write(chunk[i:i + step])
                self.wfile.flush()
            except (BrokenPipeError, ConnectionResetError, socket.error):
                return
            with LOCK:
                STATS["bytes"] += len(chunk[i:i + step])


ThreadingHTTPServer(("127.0.0.1", PORT), Handler).serve_forever()
