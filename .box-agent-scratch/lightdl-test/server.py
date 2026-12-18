import os
import sys
import threading
import hashlib
import json
from http.server import ThreadingHTTPServer, BaseHTTPRequestHandler

PORT = int(sys.argv[1])
DATA = os.urandom(4 * 1024 * 1024)          # 4 MB 随机文件
STATS = {"bytes_served": 0, "requests": 0}
LOCK = threading.Lock()


class Handler(BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"

    def log_message(self, *a):
        pass

    def do_HEAD(self):
        self.send_response(200)
        self.send_header("Content-Length", str(len(DATA)))
        self.send_header("Accept-Ranges", "none" if os.environ.get("NO_RANGE") else "bytes")
        self.end_headers()

    def do_GET(self):
        if self.path == "/stats":
            body = json.dumps(STATS).encode()
            self.send_response(200)
            self.send_header("Content-Length", str(len(body)))
            self.end_headers()
            self.wfile.write(body)
            return
        if self.path == "/reset":
            with LOCK:
                STATS["bytes_served"] = 0
                STATS["requests"] = 0
            body = b"ok"
            self.send_response(200)
            self.send_header("Content-Length", str(len(body)))
            self.end_headers()
            self.wfile.write(body)
            return

        rng = self.headers.get("Range")
        if os.environ.get("NO_RANGE"):
            rng = None
        with LOCK:
            STATS["requests"] += 1
        if rng:
            start_s, end_s = rng.split("=")[1].split("-")
            start = int(start_s)
            end = int(end_s) if end_s else len(DATA) - 1
            chunk = DATA[start:end + 1]
            self.send_response(206)
            self.send_header("Content-Range", f"bytes {start}-{end}/{len(DATA)}")
            self.send_header("Content-Length", str(len(chunk)))
            self.send_header("Accept-Ranges", "none" if os.environ.get("NO_RANGE") else "bytes")
            self.end_headers()
        else:
            chunk = DATA
            self.send_response(200)
            self.send_header("Content-Length", str(len(chunk)))
            self.send_header("Accept-Ranges", "none" if os.environ.get("NO_RANGE") else "bytes")
            self.end_headers()

        # 限速写出（约 2 MB/s），便于在其间暂停
        step = 64 * 1024
        for i in range(0, len(chunk), step):
            try:
                self.wfile.write(chunk[i:i + step])
                self.wfile.flush()
            except (BrokenPipeError, ConnectionResetError):
                return
            with LOCK:
                STATS["bytes_served"] += len(chunk[i:i + step])
            threading.Event().wait(0.15)


print("sha256:" + hashlib.sha256(DATA).hexdigest(), flush=True)
print("size:%d" % len(DATA), flush=True)
ThreadingHTTPServer(("127.0.0.1", PORT), Handler).serve_forever()
