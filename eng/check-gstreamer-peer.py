# Copyright (c) 2026 xregistry-dotnet contributors.
# SPDX-License-Identifier: MIT

import sys
from pathlib import Path

import gi

gi.require_version("Gst", "1.0")
gi.require_version("GstRtspServer", "1.0")
from gi.repository import Gst, GstRtspServer


def main() -> None:
    expected_machine = {"win-x64": 0x8664, "win-arm64": 0xAA64}[sys.argv[1]]
    with Path(sys.executable).open("rb") as executable:
        executable.seek(0x3C)
        pe_offset = int.from_bytes(executable.read(4), "little")
        executable.seek(pe_offset)
        if executable.read(4) != b"PE\0\0" or int.from_bytes(executable.read(2), "little") != expected_machine:
            raise SystemExit("The fixture Python executable has the wrong Windows architecture.")

    Gst.init(None)
    if Gst.version()[:3] != (1, 24, 2):
        raise SystemExit(f"Expected GStreamer 1.24.2; found {Gst.version_string()}.")
    for element in ("audiotestsrc", "mulawenc", "rtppcmupay", "rtpbin", "udpsink", "udpsrc"):
        if Gst.ElementFactory.find(element) is None:
            raise SystemExit(f"The RTSP peer is missing GStreamer element {element}.")
    server = GstRtspServer.RTSPServer.new()
    server.set_address("127.0.0.1")
    server.set_service("0")
    source = server.create_source(None)
    if source is None or server.get_bound_port() <= 0:
        raise SystemExit("The GStreamer RTSP peer could not bind a loopback port.")
    source.destroy()


if __name__ == "__main__":
    main()
