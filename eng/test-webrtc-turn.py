#!/usr/bin/env python3
# Copyright (c) 2026 xregistry-dotnet contributors.
# SPDX-License-Identifier: MIT

"""Run a test command with an isolated Linux loopback coturn fixture."""

import argparse
import os
from pathlib import Path
import secrets
import shutil
import socket
import subprocess
import sys
import tempfile


def wait_for_turn(peer: subprocess.Popen, port: int) -> None:
    transaction = secrets.token_bytes(12)
    request = bytes.fromhex("000100002112a442") + transaction
    address = ("127.0.0.1", port)
    with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as probe:
        probe.settimeout(0.25)
        for _ in range(40):
            if peer.poll() is not None:
                raise RuntimeError("coturn exited before answering the loopback readiness check.")
            probe.sendto(request, address)
            try:
                response, source = probe.recvfrom(1024)
            except TimeoutError:
                continue
            if source == address and response[:2] == b"\x01\x01" and response[4:20] == request[4:20]:
                return
    raise RuntimeError("coturn did not answer the loopback readiness check.")


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--port", type=int, default=34780, help="UDP listener port on 127.0.0.1.")
    parser.add_argument("command", nargs=argparse.REMAINDER)
    args = parser.parse_args()
    command = args.command[1:] if args.command[:1] == ["--"] else args.command
    if not command:
        parser.error("Provide a test command after --.")
    if not 1024 <= args.port <= 65535 or 49200 <= args.port <= 49263:
        parser.error("Choose an unprivileged listener port outside the relay range 49200-49263.")
    if sys.platform != "linux" or (executable := shutil.which("turnserver")) is None:
        parser.error("This fixture requires Linux and coturn's turnserver on PATH.")
    packages = os.environ.get("XREGISTRY_TEST_AIORTC")
    if not packages or not all((Path(packages) / module / "__init__.py").is_file() for module in ("aiortc", "aiohttp")):
        parser.error("Set XREGISTRY_TEST_AIORTC to the directory containing aiortc and aiohttp.")

    password = secrets.token_hex(16)
    try:
        with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as port_check:
            port_check.bind(("127.0.0.1", args.port))
        with tempfile.TemporaryDirectory(prefix="xregistry-turn-") as directory:
            config = Path(directory) / "turn.conf"
            config.touch(mode=0o600)
            config.write_text("\n".join((
                "listening-ip=127.0.0.1", "relay-ip=127.0.0.1", f"listening-port={args.port}",
                "min-port=49200", "max-port=49263", "no-tcp", "no-tls", "no-dtls", "no-cli",
                "no-multicast-peers", "allow-loopback-peers", "lt-cred-mech",
                "realm=xregistry.test", f"user=xregistry-fixture:{password}", f"pidfile={directory}/turn.pid",
                "",
            )), encoding="ascii")
            peer = subprocess.Popen([executable, "-c", str(config)], stdout=subprocess.DEVNULL,
                                    stderr=subprocess.DEVNULL)
            try:
                wait_for_turn(peer, args.port)
                environment = os.environ | {"XREGISTRY_TEST_TURN_PORT": str(args.port),
                                            "XREGISTRY_TEST_TURN_PASSWORD": password}
                return subprocess.run(command, env=environment, check=False).returncode
            finally:
                if peer.poll() is None:
                    peer.terminate()
                    try:
                        peer.wait(timeout=5)
                    except subprocess.TimeoutExpired:
                        peer.kill()
                        peer.wait()
    except (OSError, RuntimeError) as error:
        print(f"TURN fixture error: {error}", file=sys.stderr)
        return 1


if __name__ == "__main__":
    raise SystemExit(main())
