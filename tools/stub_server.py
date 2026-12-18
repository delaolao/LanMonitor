"""仅用于 Agent 联调的本地桩服务端。

环境变量：
  STUB_ROOT  数据目录（默认 tools/stub-data），可放 requests.json 定义待处理请求
  STUB_TOKEN 访问令牌（默认 test-token）
  STUB_PORT  监听端口（默认 18080）
"""

import json
import os
import time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from urllib.parse import urlparse, parse_qs

ROOT = os.environ.get("STUB_ROOT") or os.path.join(os.path.dirname(os.path.abspath(__file__)), "stub-data")
TOKEN = os.environ.get("STUB_TOKEN", "test-token")
PORT = int(os.environ.get("STUB_PORT", "18080"))

CHUNK_DIR = os.path.join(ROOT, "chunks")
RESULT_DIR = os.path.join(ROOT, "results")
REPORT_DIR = os.path.join(ROOT, "reports")
REQ_FILE = os.path.join(ROOT, "requests.json")

for d in (CHUNK_DIR, RESULT_DIR, REPORT_DIR):
    os.makedirs(d, exist_ok=True)


def load_requests():
    if not os.path.exists(REQ_FILE):
        return []
    with open(REQ_FILE, encoding="utf-8") as f:
        return json.load(f)


def result_path(rid):
    return os.path.join(RESULT_DIR, rid + ".json")


class Handler(BaseHTTPRequestHandler):
    def log_message(self, fmt, *args):
        print("[http] " + (fmt % args), flush=True)

    def _json(self, code, obj):
        data = json.dumps(obj, ensure_ascii=False).encode("utf-8")
        self.send_response(code)
        self.send_header("Content-Type", "application/json; charset=utf-8")
        self.send_header("Content-Length", str(len(data)))
        self.end_headers()
        self.wfile.write(data)

    def _auth(self):
        if self.headers.get("Authorization") != "Bearer " + TOKEN:
            self._json(401, {"error": "unauthorized"})
            return False
        return True

    def _body(self):
        n = int(self.headers.get("Content-Length", "0") or "0")
        return self.rfile.read(n) if n > 0 else b""

    def do_GET(self):
        if not self._auth():
            return
        u = urlparse(self.path)
        if u.path == "/api/v1/requests":
            pending = []
            for r in load_requests():
                if not os.path.exists(result_path(r["id"])):
                    pending.append(
                        {"id": r["id"], "path": r["path"], "mode": r.get("mode", "download")}
                    )
            self._json(200, {"requests": pending})
        else:
            self._json(404, {"error": "not found"})

    def do_POST(self):
        if not self._auth():
            return
        u = urlparse(self.path)
        q = parse_qs(u.query)
        body = self._body()

        if u.path == "/api/v1/report":
            try:
                obj = json.loads(body)
            except Exception as e:
                self._json(400, {"error": str(e)})
                return
            name = "report-%s-%d.json" % (time.strftime("%Y%m%d-%H%M%S"), int(time.time() * 1000) % 100000)
            with open(os.path.join(REPORT_DIR, name), "wb") as f:
                f.write(body)
            print(
                "[report] agent=%s files=%d web=%d apps=%d batch=%s"
                % (
                    obj.get("agent_id"),
                    len(obj.get("files", [])),
                    len(obj.get("web", [])),
                    len(obj.get("apps", [])),
                    obj.get("batch_id"),
                ),
                flush=True,
            )
            self._json(200, {"ok": True})
            return

        if u.path == "/api/v1/file-chunk":
            rid = q.get("request_id", [""])[0]
            seq = q.get("seq", ["0"])[0]
            total = q.get("total", ["0"])[0]
            d = os.path.join(CHUNK_DIR, rid)
            os.makedirs(d, exist_ok=True)
            with open(os.path.join(d, seq + ".bin"), "wb") as f:
                f.write(body)
            print("[chunk] %s seq=%s/%s bytes=%d" % (rid, seq, total, len(body)), flush=True)
            self._json(200, {"ok": True})
            return

        if u.path.startswith("/api/v1/requests/") and u.path.endswith("/result"):
            rid = u.path.split("/")[-2]
            try:
                obj = json.loads(body)
            except Exception:
                obj = {"raw": body.decode("utf-8", errors="replace")}
            with open(result_path(rid), "w", encoding="utf-8") as f:
                json.dump(obj, f, ensure_ascii=False)
            print("[result] %s %s" % (rid, json.dumps(obj, ensure_ascii=False)), flush=True)
            self._json(200, {"ok": True})
            return

        self._json(404, {"error": "not found"})


if __name__ == "__main__":
    srv = ThreadingHTTPServer(("127.0.0.1", PORT), Handler)
    print("[stub] listening on 127.0.0.1:%d, root=%s" % (PORT, ROOT), flush=True)
    srv.serve_forever()
