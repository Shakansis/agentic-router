"""Serve one AR-owned instance until the parent's stdin pipe closes."""
import os
import secrets
import sys
import threading
from pathlib import Path


def watch_parent():
    sys.stdin.buffer.read(1)
    os._exit(0)


threading.Thread(target=watch_parent, daemon=True).start()
root = Path(__file__).resolve().parent
os.environ["SEARXNG_SETTINGS_PATH"] = str(root / "settings.yml")
os.environ["SEARXNG_SECRET"] = secrets.token_hex(32)
sys.path.insert(0, str(root / "src"))

from searx.webapp import app
from waitress import create_server

identity = sys.argv[1].encode("ascii")


def serve(environ, start_response):
    if environ["PATH_INFO"] == "/_ar/instance":
        start_response("200 OK", [("Content-Type", "text/plain")])
        return [identity]
    return app(environ, start_response)


server = create_server(serve, host="127.0.0.1", port=0)
print(f"AR_READY {server.effective_port}", flush=True)
server.run()
