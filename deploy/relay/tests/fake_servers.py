#!/usr/bin/env python3
"""Tiny stand-ins used by test-netns-e2e.sh (standard library only).

  fake_servers.py home  --tcp 9600,9601 --udp 9600,9601 --http 8081,8082 --geoip http://208.95.112.1/json
      AssettoServer stand-in. TCP: replies "SEEN <client ip>". UDP: echoes "SEEN <client ip>".
      HTTP: GET /INFO returns AssettoServer-like JSON whose "ip" field is what the GeoIP
      service answered at startup (like AssettoServer's IpApiGeoParamsProvider),
      plus "seen" = client ip. GET /big returns 300 KB (MTU / MSS sanity check).
  fake_servers.py echo-http --bind 93.57.10.21 --port 80
      Lobby / ip-api / generic internet stand-in: answers any GET with
      {"query": "<client ip>"} (ip-api.com format) and "OK SEEN <ip>" for lobby paths.
  fake_servers.py udp-sink --bind 198.51.100.1 --port 51820 --out FILE
      Writes "GOT <client ip>" to FILE when a datagram arrives.
  fake_servers.py client tcp|udp|http --src 203.0.113.10 --dst 198.51.100.1 --port 9600 [--path /INFO]
      Player stand-in: connects from --src, prints the answer, exit 1 on error/timeout.
"""
import argparse
import json
import socket
import socketserver
import sys
import threading
import urllib.request
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer


def ports(s):
    return [int(p) for p in s.split(",") if p]


class ReuseTCPServer(socketserver.ThreadingTCPServer):
    allow_reuse_address = True
    daemon_threads = True


def tcp_seen(port):
    class H(socketserver.BaseRequestHandler):
        def handle(self):
            self.request.sendall(("SEEN %s\n" % self.client_address[0]).encode())

    srv = ReuseTCPServer(("0.0.0.0", port), H)
    threading.Thread(target=srv.serve_forever, daemon=True).start()


def udp_seen(port):
    def loop():
        s = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        s.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
        s.bind(("0.0.0.0", port))
        while True:
            _, addr = s.recvfrom(2048)
            s.sendto(("SEEN %s\n" % addr[0]).encode(), addr)

    threading.Thread(target=loop, daemon=True).start()


def http_server(bind, port, handler_cls):
    srv = ThreadingHTTPServer((bind, port), handler_cls)
    srv.daemon_threads = True
    threading.Thread(target=srv.serve_forever, daemon=True).start()


def client(a):
    try:
        if a.proto == "http":
            s = socket.create_connection((a.dst, a.port), timeout=5, source_address=(a.src, 0))
            s.sendall(("GET %s HTTP/1.0\r\nHost: %s\r\n\r\n" % (a.path, a.dst)).encode())
            data = b""
            while True:
                chunk = s.recv(65536)
                if not chunk:
                    break
                data += chunk
            head, _, body = data.partition(b"\r\n\r\n")
            if not head.startswith(b"HTTP/1.0 200") and not head.startswith(b"HTTP/1.1 200"):
                print("bad status: %r" % head[:40], file=sys.stderr)
                return 1
            if a.path == "/big":
                print("LEN %d" % len(body))
            else:
                print(body.decode())
        elif a.proto == "tcp":
            s = socket.create_connection((a.dst, a.port), timeout=5, source_address=(a.src, 0))
            print(s.recv(256).decode().strip())
        else:
            s = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
            s.settimeout(3)
            s.bind((a.src, 0))
            s.sendto(b"hello", (a.dst, a.port))
            print(s.recvfrom(256)[0].decode().strip())
        return 0
    except Exception as e:
        print("client error: %s" % e, file=sys.stderr)
        return 1


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("mode", choices=["home", "echo-http", "udp-sink", "client"])
    ap.add_argument("proto", nargs="?", choices=["tcp", "udp", "http"])
    ap.add_argument("--src", default="")
    ap.add_argument("--dst", default="")
    ap.add_argument("--path", default="/INFO")
    ap.add_argument("--tcp", default="")
    ap.add_argument("--udp", default="")
    ap.add_argument("--http", default="")
    ap.add_argument("--geoip", default="")
    ap.add_argument("--bind", default="0.0.0.0")
    ap.add_argument("--port", type=int, default=0)
    ap.add_argument("--out", default="")
    a = ap.parse_args()

    if a.mode == "client":
        return client(a)

    if a.mode == "home":
        public_ip = ""
        if a.geoip:
            try:
                with urllib.request.urlopen(a.geoip, timeout=5) as r:
                    public_ip = json.loads(r.read().decode())["query"]
            except Exception as e:  # like AssettoServer: log and continue with an empty ip
                print("geoip failed: %s" % e, file=sys.stderr)

        class InfoHandler(BaseHTTPRequestHandler):
            def log_message(self, *args):
                pass

            def do_GET(self):
                if self.path == "/INFO":
                    # compact like System.Text.Json in AssettoServer
                    body = json.dumps({"name": "fake AssettoServer", "clients": 0, "ip": public_ip,
                                       "cport": self.server.server_address[1],
                                       "seen": self.client_address[0]}, separators=(",", ":")).encode()
                elif self.path == "/big":
                    body = b"x" * 300_000
                else:
                    self.send_error(404)
                    return
                self.send_response(200)
                self.send_header("Content-Type", "application/json")
                self.send_header("Content-Length", str(len(body)))
                self.end_headers()
                self.wfile.write(body)

        for p in ports(a.tcp):
            tcp_seen(p)
        for p in ports(a.udp):
            udp_seen(p)
        for p in ports(a.http):
            http_server("0.0.0.0", p, InfoHandler)

    elif a.mode == "echo-http":
        class EchoHandler(BaseHTTPRequestHandler):
            def log_message(self, *args):
                pass

            def do_GET(self):
                ip = self.client_address[0]
                if "lobby.ashx" in self.path:
                    body = ("OK SEEN %s" % ip).encode()
                else:
                    body = json.dumps({"query": ip, "city": "Test", "country": "Test", "countryCode": "TT"}).encode()
                self.send_response(200)
                self.send_header("Content-Length", str(len(body)))
                self.end_headers()
                self.wfile.write(body)

        http_server(a.bind, a.port, EchoHandler)

    elif a.mode == "udp-sink":
        s = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        s.bind((a.bind, a.port))

        def sink():
            while True:
                _, addr = s.recvfrom(2048)
                with open(a.out, "a") as f:
                    f.write("GOT %s\n" % addr[0])

        threading.Thread(target=sink, daemon=True).start()

    print("READY", flush=True)
    threading.Event().wait()


if __name__ == "__main__":
    sys.exit(main())
