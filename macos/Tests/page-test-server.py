"""Pages for the tests of the views that keep to this computer: one that asks its server in every way a page has, and one
that follows a link. The server is there twice, as 127.0.0.1 and as localhost, and a third port only counts who comes.

The first line it prints names the ports; /seen says what was asked. It ends when its standard input does."""
import base64, hashlib, json, os, socket, sys, threading, time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

# HTTPServer looks up the name of its address, which takes half a minute on some Macs.
socket.getfqdn = lambda *name: "localhost"

ASKS = """<!doctype html><title>waiting</title><script>
const got = new Set(), done = what => { got.add(what); document.title = [...got].sort().join(" ") };
const other = new URLSearchParams(location.search).get("other");
fetch("/data").then(answer => answer.text()).then(text => text === "data" && done("fetch"));
fetch(other + "/data").then(answer => answer.text()).then(text => text === "data" && done("other"));
const socket = new WebSocket("ws://" + location.host + "/socket");
socket.onopen = () => socket.send("hello");
socket.onmessage = event => event.data === "hello" && done("socket");
new EventSource("/events").onmessage = event => event.data === "second" && done("events");
</script>"""

FOLLOWS = """<!doctype html><title>waiting</title><a id="link">x</a><script>
const asked = new URLSearchParams(location.search), link = document.getElementById("link");
link.href = asked.get("to"); link.target = asked.get("target") || "";
setTimeout(() => { document.title = "followed " + asked.get("name"); link.click() }, 200);
</script>"""

seen, came = [], []


class Handler(BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"

    def log_message(self, *a): pass

    def answer(self, text, kind="text/plain"):
        body = text.encode()
        self.send_response(200); self.send_header("Content-Type", kind + "; charset=utf-8"); self.send_header("Content-Length", str(len(body)))
        self.send_header("Access-Control-Allow-Origin", "*"); self.send_header("Cache-Control", "no-store"); self.end_headers(); self.wfile.write(body)

    def do_GET(self):
        place = self.path.split("?")[0]
        if place == "/seen": return self.answer(json.dumps({"seen": seen, "came": len(came)}), "application/json")
        seen.append(self.server.name + place)
        if place == "/asks": self.answer(ASKS, "text/html")
        elif place == "/follows": self.answer(FOLLOWS, "text/html")
        elif place == "/socket": self.echo()
        elif place == "/events": self.events()
        else: self.answer("data")

    def echo(self):
        """Says a page's first short word back."""
        key = self.headers.get("Sec-WebSocket-Key", "") + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11"
        self.send_response(101); self.send_header("Upgrade", "websocket"); self.send_header("Connection", "Upgrade")
        self.send_header("Sec-WebSocket-Accept", base64.b64encode(hashlib.sha1(key.encode()).digest()).decode()); self.end_headers()
        self.close_connection = True
        length = self.rfile.read(2)[1] & 127
        mask = self.rfile.read(4)
        word = bytes(byte ^ mask[at % 4] for at, byte in enumerate(self.rfile.read(length)))
        self.wfile.write(bytes([0x81, length]) + word); self.wfile.flush()
        self.rfile.read(1)

    def events(self):
        self.send_response(200); self.send_header("Content-Type", "text/event-stream"); self.send_header("Cache-Control", "no-store"); self.send_header("Connection", "close"); self.end_headers()
        self.wfile.write(b"data: first\n\n"); self.wfile.flush()
        time.sleep(0.5)
        self.wfile.write(b"data: second\n\n"); self.wfile.flush()
        self.rfile.read(1)


class Six(ThreadingHTTPServer):
    address_family = socket.AF_INET6


def count(door):
    while True:
        guest, _ = door.accept()
        came.append(1)
        guest.close()


four = ThreadingHTTPServer(("127.0.0.1", 0), Handler)
four.name = "127.0.0.1"
try: named = Six(("::1", 0), Handler)
except OSError: named = ThreadingHTTPServer(("127.0.0.1", 0), Handler)
named.name = "localhost"
door = socket.create_server(("127.0.0.1", 0))
port = door.getsockname()[1]
doors = [door]
try: doors.append(socket.create_server(("::1", port), family=socket.AF_INET6))
except OSError: pass
for one in doors: threading.Thread(target=count, args=(one,), daemon=True).start()
for one in (four, named): threading.Thread(target=one.serve_forever, daemon=True).start()
print(json.dumps({"four": four.server_port, "named": named.server_port, "door": port}), flush=True)
sys.stdin.read()
os._exit(0)
