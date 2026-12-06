# Copyright (c) 2026 xregistry-dotnet contributors.
# SPDX-License-Identifier: MIT

import argparse
import asyncio
import logging

import aioice.ice
from aiortc import RTCConfiguration, RTCPeerConnection, RTCRtpSender, VideoStreamTrack


async def check_video(mime_type: str) -> None:
    configuration = RTCConfiguration(iceServers=[])
    sender = RTCPeerConnection(configuration)
    receiver = RTCPeerConnection(configuration)
    frame = asyncio.get_running_loop().create_future()

    @receiver.on("track")
    async def receive(track):
        try:
            frame.set_result(await track.recv())
        except Exception as error:
            if not frame.done():
                frame.set_exception(error)

    try:
        transceiver = sender.addTransceiver(VideoStreamTrack(), direction="sendonly")
        transceiver.setCodecPreferences([
            codec for codec in RTCRtpSender.getCapabilities("video").codecs if codec.mimeType == mime_type
        ])
        await sender.setLocalDescription(await sender.createOffer())
        await receiver.setRemoteDescription(sender.localDescription)
        await receiver.setLocalDescription(await receiver.createAnswer())
        await sender.setRemoteDescription(receiver.localDescription)
        try:
            received = await asyncio.wait_for(frame, 10)
        except TimeoutError as error:
            raise RuntimeError(
                f"{mime_type} delivered no frame; sender={sender.connectionState}, "
                f"receiver={receiver.connectionState}."
            ) from error
        if (received.width, received.height) != (640, 480):
            raise RuntimeError(f"{mime_type} delivered a frame with unexpected dimensions.")
        print(f"{mime_type}: received a 640x480 frame over loopback.")
    finally:
        await asyncio.gather(sender.close(), receiver.close())


async def main(codecs: list[str]) -> None:
    aioice.ice.get_host_addresses = lambda use_ipv4, use_ipv6: ["127.0.0.1"] if use_ipv4 else []
    for mime_type in codecs:
        await asyncio.wait_for(check_video(mime_type), 20)


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("codecs", nargs="+", choices=("video/VP8", "video/H264"))
    logging.basicConfig(level=logging.WARNING)
    asyncio.run(main(parser.parse_args().codecs))
