"""Local mock of the GitHub release API + asset download for isolated RobinHood updater tests.

GET /repos/Yoqaizo/RobinHood/releases/latest -> release JSON for --tag with assets from --dir
GET /dl/<name> -> file bytes, strong ETag, Range + If-Range support
--interrupt-once N : the first full download of the installer drops the connection after N bytes
Every request is logged to --log (one JSON line each) so the test can check Range/If-Range use.
"""
import argparse, hashlib, json, os, threading
from http.server import ThreadingHTTPServer, BaseHTTPRequestHandler

ap = argparse.ArgumentParser()
ap.add_argument("--dir", required=True)
ap.add_argument("--port", type=int, default=8765)
ap.add_argument("--tag", required=True)
ap.add_argument("--interrupt-once", type=int, default=-1)
ap.add_argument("--log", required=True)
a = ap.parse_args()
lock = threading.Lock()
state = {"interrupt": a.interrupt_once}

def etag(path):
    h = hashlib.sha256(open(path, "rb").read()).hexdigest()[:16]
    return f'"{h}"'

class H(BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"
    def log_message(self, *args): pass
    def _log(self, extra):
        with lock, open(a.log, "a", encoding="utf-8") as f:
            f.write(json.dumps({"path": self.path, "range": self.headers.get("Range"), "ifRange": self.headers.get("If-Range"), **extra}) + "\n")
    def do_GET(self):
        base = f"http://127.0.0.1:{a.port}"
        if self.path == "/repos/Yoqaizo/RobinHood/releases/latest":
            assets = []
            for n in sorted(os.listdir(a.dir)):
                p = os.path.join(a.dir, n)
                assets.append({"name": n, "browser_download_url": f"{base}/dl/{n}", "size": os.path.getsize(p)})
            body = json.dumps({"tag_name": a.tag, "draft": False, "prerelease": False, "html_url": base, "body": "test release", "assets": assets}).encode()
            self.send_response(200); self.send_header("Content-Type", "application/json"); self.send_header("Content-Length", str(len(body))); self.end_headers()
            self.wfile.write(body); self._log({"status": 200}); return
        if self.path.startswith("/dl/"):
            p = os.path.join(a.dir, os.path.basename(self.path[4:]))
            if not os.path.isfile(p):
                self.send_response(404); self.send_header("Content-Length", "0"); self.end_headers(); self._log({"status": 404}); return
            data = open(p, "rb").read(); tag = etag(p); start = 0; status = 200
            rng, ifr = self.headers.get("Range"), self.headers.get("If-Range")
            if rng and rng.startswith("bytes=") and (ifr is None or ifr == tag):
                start = int(rng[6:].split("-")[0]); status = 206
            body = data[start:]
            self.send_response(status)
            self.send_header("Content-Type", "application/octet-stream"); self.send_header("ETag", tag)
            self.send_header("Content-Length", str(len(body)))
            if status == 206: self.send_header("Content-Range", f"bytes {start}-{len(data)-1}/{len(data)}")
            self.end_headers()
            cut = -1
            with lock:
                if state["interrupt"] >= 0 and p.endswith(".exe") and status == 200:
                    cut = state["interrupt"]; state["interrupt"] = -1
            if cut >= 0:
                self.wfile.write(body[:cut]); self.wfile.flush()
                self._log({"status": status, "sent": cut, "dropped": True})
                self.close_connection = True
                try: self.connection.shutdown(2)
                except Exception: pass
                return
            self.wfile.write(body); self._log({"status": status, "sent": len(body)}); return
        self.send_response(404); self.send_header("Content-Length", "0"); self.end_headers(); self._log({"status": 404})

ThreadingHTTPServer(("127.0.0.1", a.port), H).serve_forever()
