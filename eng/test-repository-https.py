#!/usr/bin/env python3
# Copyright (c) 2026 xregistry-dotnet contributors.
# SPDX-License-Identifier: MIT

"""Exercise owned Git and OCI HTTPS transports inside a fresh Linux network namespace."""

import http.server
import json
import os
from pathlib import Path
import socket
import ssl
import subprocess
import sys
import tempfile
import threading
from contextlib import ExitStack


ADDRESS = "10.47.83.1"
ROOT = Path(__file__).resolve().parents[1]
GIT = json.loads((ROOT / "tests/XRegistry.Git.Tests/Fixtures/git-fixtures.json").read_text())["formats"]["sha256"]
LAYOUT = ROOT / "tests/Conformance/Sources/workingdrafts/federation/samples/oci/layout"
INDEX = json.loads((LAYOUT / "index.json").read_bytes())["manifests"][0]
BLOB = "sha256:e562cc019db9f5cb554d77b7cdd6b0e0640c1fd7a045e36b1b164879a24ac87d"


def packet(data):
    return f"{len(data) + 4:04x}".encode() + data


class Repository(http.server.BaseHTTPRequestHandler):
    def log_message(self, *args):
        pass

    def reply(self, data, media, digest=None):
        self.send_response(200)
        self.send_header("Content-Type", media)
        self.send_header("Content-Length", str(len(data)))
        if digest:
            self.send_header("Docker-Content-Digest", digest)
        self.end_headers()
        self.wfile.write(data)

    def do_GET(self):
        self.server.requests.append(self.path)
        if self.path == "/external":
            if self.headers.get("Authorization") is not None:
                self.send_error(403)
            else:
                self.reply(b"external", "text/plain")
            return
        if self.path == "/repo.git/info/refs?service=git-upload-pack":
            if self.headers.get("Authorization") != "Bearer git-fixture":
                self.send_error(401)
                return
            lines = [b"version 2\n", b"ls-refs\n", b"fetch\n", b"object-format=sha256\n"]
            self.reply(b"".join(map(packet, lines)) + b"0000", "application/x-git-upload-pack-advertisement")
            return
        if self.headers.get("Authorization") != "Bearer oci-fixture":
            self.send_error(401)
            return
        if self.path == "/v2/team/catalog/manifests/redirect":
            self.send_response(307)
            self.send_header("Location", "/v2/other/catalog/manifests/release")
            self.end_headers()
            return
        if self.path == "/v2/team/catalog/manifests/release":
            digest, media = INDEX["digest"], INDEX["mediaType"]
        elif self.path == "/v2/team/catalog/blobs/" + BLOB:
            digest, media = BLOB, "application/octet-stream"
        else:
            self.send_error(404)
            return
        self.reply((LAYOUT / "blobs/sha256" / digest[7:]).read_bytes(), media, digest)

    def do_POST(self):
        self.server.requests.append(self.path)
        if self.path != "/repo.git/git-upload-pack" or self.headers.get("Authorization") != "Bearer git-fixture":
            self.send_error(403)
            return
        body = self.rfile.read(int(self.headers["Content-Length"]))
        if b"command=fetch\n" not in body or b"want " + GIT["objects"]["commit"]["oid"].encode() not in body:
            self.send_error(400)
            return
        pack = bytes.fromhex(GIT["packs"]["snapshot"]["hex"])
        self.reply(packet(b"packfile\n") + packet(b"\x01" + pack) + b"0000", "application/x-git-upload-pack-result")


def start(stack, directory, name):
    cert, key = directory / (name + ".pem"), directory / (name + ".key")
    subprocess.run(["openssl", "req", "-x509", "-newkey", "rsa:2048", "-nodes", "-days", "1",
                    "-subj", "/CN=" + name, "-addext", "subjectAltName=IP:" + ADDRESS,
                    "-keyout", key, "-out", cert], check=True, stderr=subprocess.DEVNULL)
    context = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
    context.load_cert_chain(cert, key)
    server = stack.enter_context(http.server.HTTPServer((ADDRESS, 0), Repository))
    server.requests = []
    server.socket = context.wrap_socket(server.socket, server_side=True)
    thread = threading.Thread(target=server.serve_forever, daemon=True)
    thread.start()
    stack.callback(thread.join)
    stack.callback(server.shutdown)
    return server


def main():
    if len(sys.argv) < 3 or sys.argv[1] != "--":
        raise SystemExit("Usage: python3 eng/test-repository-https.py -- <test command>")
    namespace = os.readlink("/proc/self/ns/net")
    if "XREGISTRY_PEER_PARENT_NET" not in os.environ:
        os.environ["XREGISTRY_PEER_PARENT_NET"] = namespace
        os.execvp("unshare", ["unshare", "-Urn", sys.executable, *sys.argv])
    if os.environ.pop("XREGISTRY_PEER_PARENT_NET") == namespace:
        raise RuntimeError("The peer must run in a new network namespace.")
    if socket.if_nameindex() != [(1, "lo")]:
        raise RuntimeError("Expected an isolated network with only the loopback interface.")
    subprocess.run(["ip", "link", "set", "lo", "up"], check=True)
    subprocess.run(["ip", "addr", "add", ADDRESS + "/32", "dev", "lo"], check=True)
    with tempfile.TemporaryDirectory() as temp, ExitStack() as stack:
        directory = Path(temp)
        trusted = start(stack, directory, "trusted")
        untrusted = start(stack, directory, "untrusted")
        (directory / "empty").mkdir()
        env = os.environ | {"SSL_CERT_FILE": str(directory / "trusted.pem"), "SSL_CERT_DIR": str(directory / "empty"),
                            "XREGISTRY_TEST_REPOSITORY_PORT": str(trusted.server_port),
                            "XREGISTRY_TEST_UNTRUSTED_PORT": str(untrusted.server_port)}
        result = subprocess.run(sys.argv[2:], env=env, check=False)
        if result.returncode:
            return result.returncode
        paths = set(trusted.requests)
        git = {"/repo.git/info/refs?service=git-upload-pack", "/repo.git/git-upload-pack"}
        oci = {"/v2/team/catalog/manifests/release", "/v2/team/catalog/manifests/redirect",
               "/v2/team/catalog/blobs/" + BLOB, "/external"}
        if untrusted.requests or paths not in (git, oci, git | oci):
            raise RuntimeError("Unexpected repository HTTPS request trace.")
        print(f"Repository HTTPS: {len(trusted.requests)} requests, no untrusted or redirected requests.")
    return 0


if __name__ == "__main__":
    sys.exit(main())
