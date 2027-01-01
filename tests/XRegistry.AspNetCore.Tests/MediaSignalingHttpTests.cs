// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using TUnit.Assertions;
using TUnit.Core;
using XRegistry.Client;
using XRegistry.Models;

namespace XRegistry.AspNetCore.Tests;

public sealed class MediaSignalingHttpTests
{
    [Test]
    [Arguments("RTP/SAVP")]
    [Arguments("RTP/SAVPF")]
    public async Task NativePeerProtectsMediaAndControlOnlyAfterOutOfBandAdmission(string profile)
    {
        var packages = Environment.GetEnvironmentVariable("XREGISTRY_TEST_AIORTC");
        if (string.IsNullOrEmpty(packages))
        {
            throw new TUnit.Core.Exceptions.SkipTestException("Set XREGISTRY_TEST_AIORTC to the directory containing pylibsrtp.");
        }
        const string script = """
            import base64, json, secrets, socket, sys
            from pylibsrtp import Policy, Session

            with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as sender, socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as receiver:
                for peer in (sender, receiver):
                    peer.bind(("127.0.0.1", 0))
                    peer.settimeout(5)
                print(receiver.getsockname()[1], flush=True)
                request = json.loads(sys.stdin.readline())
                sender.connect(("127.0.0.1", request["port"]))
                receiver.connect(sender.getsockname())
                def provision():
                    key = secrets.token_bytes(30)
                    def session(direction):
                        return Session(Policy(key=key, ssrc_type=direction,
                                              srtp_profile=Policy.SRTP_PROFILE_AES128_CM_SHA1_80))
                    return session(Policy.SSRC_ANY_OUTBOUND), session(Policy.SSRC_ANY_INBOUND)

                send_media, receive_media = provision()
                send_control, receive_control = provision()
                rtp = base64.b64decode(request["media"])
                rtcp = base64.b64decode(request["control"])
                sender.send(send_media.protect(rtp))
                protected_media = receiver.recv(2048)
                receiver.send(send_control.protect_rtcp(rtcp))
                protected_control = sender.recv(2048)
                print(json.dumps(dict(media=base64.b64encode(receive_media.unprotect(protected_media)).decode(),
                                      control=base64.b64encode(receive_control.unprotect_rtcp(protected_control)).decode(),
                                      mediaSize=len(protected_media), controlSize=len(protected_control))))
            """;
        var start = new ProcessStartInfo("python")
        {
            UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true,
            RedirectStandardError = true, ArgumentList = { "-c", script }
        };
        start.Environment["PYTHONPATH"] = packages;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var peer = Process.Start(start) ?? throw new InvalidOperationException("The native RTP peer did not start.");
        var errors = peer.StandardError.ReadToEndAsync(deadline.Token);
        try
        {
            var line = await peer.StandardOutput.ReadLineAsync(deadline.Token) ?? throw new InvalidOperationException(await errors);
            var port = ushort.Parse(line, System.Globalization.CultureInfo.InvariantCulture);
            var producer = EndpointDefinition.MaterializeMedia(RegistryJson.Parse("""
                {"protocol":"RTP/2","usage":["producer"],"protocoloptions":{
                  "videocodec":"none","audiocodec":"PCMU","sessiondescription":"https://example.test/receiver.sdp"}}
                """));
            var description = "v=0\r\no=- 1 1 IN IP4 127.0.0.1\r\ns=Studio\r\nc=IN IP4 127.0.0.1\r\nt=0 0\r\n" +
                FormattableString.Invariant($"m=audio {port} {profile} 0\r\na=recvonly\r\na=rtcp-mux\r\na=rtcp-mux-only\r\n");
            var selected = producer.AuthorizeProtectedRtpSession(description, mappings =>
                mappings.Single() is { PayloadType: 0, Encoding: "PCMU", RequiresRtcpMultiplexing: true } audio &&
                audio.Profile == profile && audio.Port == port && audio.Connections.Single().Host == "127.0.0.1", deadline.Token).Single();
            var media = Convert.FromHexString("80000001000000A01122334480808080");
            var control = MediaRtcp.CreateReceiverReport(0x44332211, "receiver");
            var input = FormattableString.Invariant(
                $$$"""{"port":{{{selected.Port}}},"media":"{{{Convert.ToBase64String(media)}}}","control":"{{{Convert.ToBase64String(control)}}}"}""");
            await peer.StandardInput.WriteLineAsync(input.AsMemory(), deadline.Token);
            peer.StandardInput.Close();
            var reply = await peer.StandardOutput.ReadLineAsync(deadline.Token);
            await peer.WaitForExitAsync(deadline.Token);
            await Assert.That(peer.ExitCode).IsZero().Because(await errors);
            using var result = JsonDocument.Parse(reply!);
            await Assert.That(result.RootElement.GetProperty("mediaSize").GetInt32()).IsEqualTo(media.Length + 10);
            await Assert.That(result.RootElement.GetProperty("controlSize").GetInt32()).IsEqualTo(control.Length + 14);
            await Assert.That(result.RootElement.GetProperty("media").GetBytesFromBase64().SequenceEqual(media)).IsTrue();
            await Assert.That(result.RootElement.GetProperty("control").GetBytesFromBase64().SequenceEqual(control)).IsTrue();
        }
        finally
        {
            if (!peer.HasExited) { peer.Kill(); }
            await peer.WaitForExitAsync();
        }
    }

    [Test]
    [Arguments("whip", false)]
    [Arguments("whep", false)]
    [Arguments("whep-counter", false)]
    [Arguments("channel", false)]
    [Arguments("whip", true)]
    [Arguments("whep", true)]
    public async Task SignalsAnIndependentWebRtcPeerThatReceivesVideo(string mode, bool relay)
    {
        var packages = Environment.GetEnvironmentVariable("XREGISTRY_TEST_AIORTC");
        if (string.IsNullOrEmpty(packages))
        {
            throw new TUnit.Core.Exceptions.SkipTestException("Set XREGISTRY_TEST_AIORTC to the directory containing aiortc and aiohttp.");
        }
        var start = new ProcessStartInfo("python")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardInput = true,
            RedirectStandardError = true
        };
        start.Environment["PYTHONPATH"] = packages;
        const string turnUsername = "xregistry-fixture";
        string? turnUrl = null;
        string? turnPassword = null;
        if (relay)
        {
            var portValue = Environment.GetEnvironmentVariable("XREGISTRY_TEST_TURN_PORT");
            if (string.IsNullOrEmpty(portValue))
            {
                throw new TUnit.Core.Exceptions.SkipTestException("Set XREGISTRY_TEST_TURN_PORT for the loopback TURN fixture.");
            }
            if (!ushort.TryParse(portValue, System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var turnPort) || turnPort == 0)
            {
                throw new InvalidOperationException("The TURN fixture requires a valid loopback port.");
            }
            turnPassword = Environment.GetEnvironmentVariable("XREGISTRY_TEST_TURN_PASSWORD");
            if (turnPassword is not { Length: 32 } || !turnPassword.All(char.IsAsciiHexDigit))
            {
                throw new InvalidOperationException("The TURN fixture requires a temporary 32-digit hexadecimal password.");
            }
            turnUrl = FormattableString.Invariant($"turn:127.0.0.1:{turnPort}?transport=udp");
            start.Environment["XREGISTRY_FIXTURE_TURN_URL"] = turnUrl;
            start.Environment["XREGISTRY_FIXTURE_TURN_USER"] = turnUsername;
            start.Environment["XREGISTRY_FIXTURE_TURN_PASSWORD"] = turnPassword;
        }
        else
        {
            start.Environment.Remove("XREGISTRY_FIXTURE_TURN_URL");
        }
        start.ArgumentList.Add("-u");
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add(WebRtcPeerSource);
        start.ArgumentList.Add(mode);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var peer = Process.Start(start) ?? throw new InvalidOperationException("The WebRTC peer did not start.");
        var stderr = peer.StandardError.ReadToEndAsync(deadline.Token);
        var staging = Directory.CreateTempSubdirectory("xregistry-native-webrtc-");
        try
        {
            using var ready = JsonDocument.Parse(await ReadPeerLineAsync());
            var port = ready.RootElement.GetProperty("port").GetInt32();
            var offerSdp = ready.RootElement.GetProperty("offer").GetBytesFromBase64();
            using var key = RSA.Create(2048);
            var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            var names = new SubjectAlternativeNameBuilder();
            names.AddDnsName("localhost");
            request.CertificateExtensions.Add(names.Build());
            using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddMinutes(10));
            await using var proxy = await HttpsDeploymentEndpointTests.TlsProxy.StartAsync(staging.FullName,
                new Uri($"http://127.0.0.1:{port}"), certificate, key);
            var whip = mode is "whip" or "channel";
            var uri = new Uri(proxy.Address, "/signaling");
            var usage = whip ? "producer" : "consumer";
            var signaling = whip ? "WHIP/RFC9725" : "WHEP/draft-ietf-wish-whep-03";
            var codec = whip ? ",\"audiocodec\":\"none\"" : "";
            var endpoint = EndpointDefinition.MaterializeMedia(RegistryJson.Parse($$$"""
                {"channel":"studio","protocol":"WebRTC","usage":["{{{usage}}}"],"protocoloptions":{
                 "signaling":"{{{signaling}}}","endpoints":[{"uri":"{{{uri.AbsoluteUri}}}"}]
                 {{{codec}}}
                 }}
                """));
            using var client = new HttpClient(new HttpClientHandler
            {
                AllowAutoRedirect = false,
                ServerCertificateCustomValidationCallback = (_, supplied, _, errors) =>
                    supplied is not null && (errors & ~SslPolicyErrors.RemoteCertificateChainErrors) == 0 &&
                    supplied.RawData.AsSpan().SequenceEqual(certificate.RawData)
            });
            using var offer = whip ? MediaWhipSignaling.CreateOfferRequest(endpoint, 0, offerSdp) :
                MediaWhepSignaling.CreateOfferRequest(endpoint, 0, offerSdp);
            var postStartedAt = DateTimeOffset.UtcNow;
            using var response = await client.SendAsync(offer, deadline.Token);
            var responseSdp = await response.Content.ReadAsByteArrayAsync(deadline.Token);
            if (relay)
            {
                var server = WhipIceServer.Parse(response.Headers.GetValues("Link")).Single();
                await Assert.That(server.Url).IsEqualTo(turnUrl);
                await Assert.That(server.Username).IsEqualTo(turnUsername);
                await Assert.That(server.Credential == turnPassword).IsTrue();
            }
            using var delete = whip
                ? await CompleteWhipAsync(MediaWhipSignaling.ReadCreatedSession(uri, response, responseSdp))
                : await CompleteWhepAsync(MediaWhepSignaling.ReadOfferResponse(uri, response, responseSdp, postStartedAt));
            using var closePlayback = mode == "channel" ? await OpenPlaybackAsync() : null;
            using var frame = JsonDocument.Parse(await ReadPeerLineAsync());
            await Assert.That(frame.RootElement.GetProperty("width").GetInt32()).IsEqualTo(640);
            await Assert.That(frame.RootElement.GetProperty("height").GetInt32()).IsEqualTo(480);
            await Assert.That(frame.RootElement.GetProperty("dtls").GetString()).IsEqualTo("connected");
            if (closePlayback is not null)
            {
                await Assert.That(frame.RootElement.GetProperty("playbackDtls").GetString()).IsEqualTo("connected");
                var feedback = frame.RootElement.GetProperty("feedback");
                await Assert.That(feedback.GetArrayLength()).IsEqualTo(2);
                await Assert.That(feedback.EnumerateArray().All(static count => count.GetInt32() > 0)).IsTrue();
                using var closed = await client.SendAsync(closePlayback, deadline.Token);
                await Assert.That(closed.StatusCode).IsEqualTo(HttpStatusCode.OK);
            }
            if (relay)
            {
                var pairs = frame.RootElement.GetProperty("pairs").EnumerateArray().Select(static pair => pair.GetString()).ToArray();
                await Assert.That(pairs.SequenceEqual(["relay/relay", "relay/relay"])).IsTrue();
            }
            using var removed = await client.SendAsync(delete, deadline.Token);
            await Assert.That(removed.StatusCode).IsEqualTo(HttpStatusCode.OK);
            peer.StandardInput.Close();
            await peer.WaitForExitAsync(deadline.Token);
            if (peer.ExitCode != 0) { throw new InvalidOperationException($"The WebRTC peer failed: {await stderr}"); }

            async ValueTask<HttpRequestMessage> CompleteWhipAsync(MediaWhipSession session)
            {
                _ = endpoint.ValidateMediaInput("srtp", ["H264"], [], static input =>
                    input is { Protocol: "WebRTC", VideoCodec: "H264", AudioCodec: null });
                var mappings = MediaWhipSignaling.ReadReceivingMappings(endpoint, session, offerSdp, deadline.Token);
                await Assert.That(mappings.Any(static mapping => mapping.CanReceive && mapping.Encoding == "H264")).IsTrue();
                await SendPeerSdpAsync(session.AnswerSdp);
                return MediaWhipSignaling.CreateTerminationRequest(session);
            }

            async Task<HttpRequestMessage> OpenPlaybackAsync()
            {
                var playback = new Uri(proxy.Address, "/play");
                var player = EndpointDefinition.MaterializeMedia(RegistryJson.Parse($$$"""
                    {"channel":"studio","protocol":"WebRTC","usage":["consumer"],"protocoloptions":{
                     "signaling":"WHEP/draft-ietf-wish-whep-03","endpoints":[{"uri":"{{{playback.AbsoluteUri}}}"}]}}
                    """));
                using var readyPlayer = JsonDocument.Parse(await ReadPeerLineAsync());
                var sdp = readyPlayer.RootElement.GetProperty("offer").GetBytesFromBase64();
                using var request = MediaWhepSignaling.CreateOfferRequest(player, 0, sdp);
                var started = DateTimeOffset.UtcNow;
                using var reply = await client.SendAsync(request, deadline.Token);
                var session = MediaWhepSignaling.ReadOfferResponse(playback, reply,
                    await reply.Content.ReadAsByteArrayAsync(deadline.Token), started);
                MediaWhepSignaling.ValidateChannelPlayback(endpoint, player, session, sdp, static mappings =>
                    mappings.Count > 0 && mappings.All(static item =>
                        item.CanSend && item.MediaKind == "video" && item.Encoding == "H264"), deadline.Token);
                await SendPeerSdpAsync(session.Sdp);
                return MediaWhepSignaling.CreateTerminationRequest(session);
            }

            async ValueTask<HttpRequestMessage> CompleteWhepAsync(MediaWhepOfferResponse offerResponse)
            {
                await Assert.That(offerResponse.CounterOfferExpiresAt.HasValue).IsEqualTo(mode == "whep-counter");
                var mappings = MediaWhepSignaling.ReadSendingMappings(offerResponse, deadline.Token);
                await Assert.That(mappings.Any(static mapping => mapping.CanSend && mapping.MediaKind == "video")).IsTrue();
                if (!offerResponse.CounterOfferExpiresAt.HasValue)
                {
                    MediaWhepSignaling.ValidatePlaybackMappings(offerResponse, offerSdp, deadline.Token);
                }
                await SendPeerSdpAsync(offerResponse.Sdp);
                if (offerResponse.CounterOfferExpiresAt.HasValue)
                {
                    using var answer = JsonDocument.Parse(await ReadPeerLineAsync());
                    var answerSdp = answer.RootElement.GetProperty("answer").GetBytesFromBase64();
                    MediaWhepSignaling.ValidatePlaybackMappings(offerResponse, answerSdp, deadline.Token);
                    using var patch = MediaWhepSignaling.CreateCounterOfferAnswerRequest(offerResponse,
                        answerSdp, DateTimeOffset.UtcNow);
                    using var acknowledgment = await client.SendAsync(patch, deadline.Token);
                    offerResponse = MediaWhepSignaling.CompleteCounterOffer(offerResponse, acknowledgment,
                        await acknowledgment.Content.ReadAsByteArrayAsync(deadline.Token));
                }
                return MediaWhepSignaling.CreateTerminationRequest(offerResponse);
            }
        }
        finally
        {
            if (!peer.HasExited)
            {
                peer.Kill();
                await peer.WaitForExitAsync();
            }
            staging.Delete(recursive: true);
        }

        async Task<string> ReadPeerLineAsync()
        {
            var line = await peer.StandardOutput.ReadLineAsync(deadline.Token);
            return line ?? throw new InvalidOperationException($"The WebRTC peer exited early: {await stderr}");
        }

        async Task SendPeerSdpAsync(ReadOnlyMemory<byte> sdp)
        {
            await peer.StandardInput.WriteLineAsync(Convert.ToBase64String(sdp.Span).AsMemory(), deadline.Token);
            await peer.StandardInput.FlushAsync(deadline.Token);
        }
    }

    private const string WebRtcPeerSource = """
        import asyncio
        import base64
        import json
        import os
        import sys
        from aiohttp import web
        import aioice.ice
        from aiortc import RTCConfiguration, RTCIceServer, RTCPeerConnection, RTCRtpSender, RTCSessionDescription, VideoStreamTrack

        turn_url = os.environ.get("XREGISTRY_FIXTURE_TURN_URL")
        aioice.ice.get_host_addresses = lambda use_ipv4, use_ipv6: ["127.0.0.1"] if use_ipv4 and not turn_url else []

        async def main():
            channel = sys.argv[1] == "channel"
            whip = sys.argv[1] == "whip" or channel
            counter = sys.argv[1] == "whep-counter"
            servers = []
            if turn_url:
                username = os.environ["XREGISTRY_FIXTURE_TURN_USER"]
                password = os.environ["XREGISTRY_FIXTURE_TURN_PASSWORD"]
                servers.append(RTCIceServer(urls=turn_url, username=username, credential=password))
            configuration = RTCConfiguration(iceServers=servers)
            sender = RTCPeerConnection(configuration)
            receiver = RTCPeerConnection(configuration)
            client = sender if whip else receiver
            server = receiver if whip else sender
            stream = asyncio.get_running_loop().create_future()
            video_codec = "video/H264" if channel else os.environ.get("XREGISTRY_TEST_WEBRTC_VIDEO_CODEC")
            if video_codec:
                codecs = [codec for codec in RTCRtpSender.getCapabilities("video").codecs if codec.mimeType == video_codec]
                if not codecs:
                    raise RuntimeError(f"The WebRTC fixture does not support {video_codec}.")
                sender.addTransceiver(VideoStreamTrack(), direction="sendonly").setCodecPreferences(codecs)
            else:
                sender.addTrack(VideoStreamTrack())
            if not whip and not counter:
                receiver.addTransceiver("video", direction="recvonly")
            @receiver.on("track")
            def got_track(track):
                stream.set_result(track)

            async def offer(request):
                if request.content_type != "application/sdp":
                    raise web.HTTPUnsupportedMediaType()
                description = await request.text()
                if counter:
                    await server.setLocalDescription(await server.createOffer())
                else:
                    await server.setRemoteDescription(RTCSessionDescription(description, "offer"))
                    await server.setLocalDescription(await server.createAnswer())
                headers = {"Location": "/session"}
                if turn_url:
                    headers["Link"] = f'<{turn_url}>; rel="ice-server"; username="{username}"; credential="{password}"'
                return web.Response(status=406 if counter else 201, content_type="application/sdp",
                                    headers=headers, text=server.localDescription.sdp)

            async def accept(request):
                if not counter or request.content_type != "application/sdp":
                    raise web.HTTPBadRequest()
                await server.setRemoteDescription(RTCSessionDescription(await request.text(), "answer"))
                return web.Response(status=204)

            async def delete(request):
                await server.close()
                return web.Response(status=200)

            app = web.Application(client_max_size=65536)
            app.router.add_post("/signaling", offer)
            app.router.add_patch("/session", accept)
            app.router.add_delete("/session", delete)
            if channel:
                output = RTCPeerConnection(configuration)
                viewer = RTCPeerConnection(configuration)
                viewer.addTransceiver("video", direction="recvonly").setCodecPreferences(codecs)

                async def play(request):
                    await output.setRemoteDescription(RTCSessionDescription(await request.text(), "offer"))
                    await output.setLocalDescription(await output.createAnswer())
                    return web.Response(status=201, content_type="application/sdp",
                                        headers={"Location": "/view"}, text=output.localDescription.sdp)

                async def stop_playback(request):
                    await output.close()
                    return web.Response(status=200)

                app.router.add_post("/play", play)
                app.router.add_delete("/view", stop_playback)
            runner = web.AppRunner(app)
            await runner.setup()
            try:
                await web.TCPSite(runner, "127.0.0.1", 0).start()
                if counter:
                    probe = RTCPeerConnection(configuration)
                    try:
                        probe.addTransceiver("video", direction="recvonly")
                        await probe.setLocalDescription(await probe.createOffer())
                        initial_sdp = probe.localDescription.sdp
                    finally:
                        await probe.close()
                else:
                    await client.setLocalDescription(await client.createOffer())
                    initial_sdp = client.localDescription.sdp
                print(json.dumps(dict(port=runner.addresses[0][1],
                    offer=base64.b64encode(initial_sdp.encode()).decode())), flush=True)
                description = base64.b64decode(await asyncio.to_thread(sys.stdin.readline)).decode()
                await client.setRemoteDescription(RTCSessionDescription(description, "offer" if counter else "answer"))
                if counter:
                    await client.setLocalDescription(await client.createAnswer())
                    print(json.dumps(dict(answer=base64.b64encode(client.localDescription.sdp.encode()).decode())), flush=True)
                track = await asyncio.wait_for(stream, 10)
                if channel:
                    output.addTransceiver(track, direction="sendonly").setCodecPreferences(codecs)
                    await viewer.setLocalDescription(await viewer.createOffer())
                    print(json.dumps(dict(offer=base64.b64encode(viewer.localDescription.sdp.encode()).decode())), flush=True)
                    answer = base64.b64decode(await asyncio.to_thread(sys.stdin.readline)).decode()
                    await viewer.setRemoteDescription(RTCSessionDescription(answer, "answer"))
                    track = viewer.getReceivers()[0].track
                try:
                    frame = await asyncio.wait_for(track.recv(), 10)
                except TimeoutError:
                    for role, connection in (("sender", sender), ("receiver", receiver)):
                        report = await connection.getStats()
                        print(json.dumps({
                            "role": role,
                            "ice": connection.iceConnectionState,
                            "connection": connection.connectionState,
                            "transports": [
                                {"dtls": stat.dtlsState, "sent": stat.packetsSent, "received": stat.packetsReceived}
                                for stat in report.values() if stat.type == "transport"
                            ],
                            "videoRtp": [
                                {"type": stat.type, "packets": (
                                    stat.packetsSent if stat.type == "outbound-rtp" else stat.packetsReceived)}
                                for stat in report.values()
                                if stat.type in ("outbound-rtp", "inbound-rtp") and stat.kind == "video"
                            ]
                        }), file=sys.stderr, flush=True)
                    raise
                stats = await receiver.getStats()
                dtls = next(item.dtlsState for item in stats.values() if item.type == "transport")
                pairs = []
                if turn_url:
                    for peer in (sender, receiver):
                        ice = peer.getTransceivers()[0].receiver.transport.transport
                        pair = ice._connection._nominated[1]
                        pairs.append(f"{pair.local_candidate.type}/{pair.remote_candidate.type}")
                playback = viewer.getReceivers()[0].transport.state if channel else None
                async def wait_for_report(connection):
                    while True:
                        report = await connection.getStats()
                        for item in report.values():
                            if item.type == "remote-inbound-rtp" and item.kind == "video" and item.packetsReceived > 0:
                                return item.packetsReceived
                        await asyncio.sleep(0.05)
                feedback = []
                if channel:
                    feedback = await asyncio.wait_for(asyncio.gather(wait_for_report(sender), wait_for_report(output)), 8)
                print(json.dumps(dict(width=frame.width, height=frame.height, dtls=dtls, playbackDtls=playback,
                                      feedback=feedback, pairs=pairs)), flush=True)
                await asyncio.to_thread(sys.stdin.readline)
            finally:
                if channel:
                    await viewer.close()
                    await output.close()
                await sender.close()
                await receiver.close()
                await runner.cleanup()

        asyncio.run(main())
        """;

    [Test]
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task SignalingRequestsInteroperateWithAnHttpsSessionEndpoint(bool whep, bool counterOffer)
    {
        const string localOptions = "a=ice-options:trickle ice2\r\n";
        const string remoteOptions = "a=ice-lite\r\na=ice-options:trickle ice2\r\na=ice-pacing:50\r\n";
        const string localSdp = "v=0\r\ns=Local\r\n" + localOptions +
            "a=ice-ufrag:local\r\na=ice-pwd:localPassword0123456789\r\n";
        const string localAnswer = "v=0\r\ns=Answer\r\n" + localOptions +
            "a=ice-ufrag:player\r\na=ice-pwd:playerPassword0123456789\r\n";
        const string remoteSdp = "v=0\r\ns=Remote\r\n" + remoteOptions +
            "a=ice-ufrag:remote\r\na=ice-pwd:remotePassword0123456789\r\n";
        const string restartOffer = localOptions + "a=ice-ufrag:offer\r\na=ice-pwd:offerPassword0123456789\r\n";
        const string restartAnswer = remoteOptions + "a=ice-ufrag:answer\r\na=ice-pwd:answerPassword0123456789\r\n";
        const string candidateFragment = restartOffer + "a=end-of-candidates\r\n";
        var candidates = Encoding.ASCII.GetBytes(candidateFragment);
        var iceTag = "\"initial\"";
        var awaitingCounterOffer = counterOffer;
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName("localhost");
        request.CertificateExtensions.Add(names.Build());
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddMinutes(10));
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        await using var app = builder.Build();
        app.MapPost("/media/entry", async context =>
        {
            using var input = new StreamReader(context.Request.Body, Encoding.UTF8);
            if (context.Request.Headers.Authorization != "Bearer fixture" ||
                context.Request.ContentType != "application/sdp" || await input.ReadToEndAsync() != localSdp)
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }
            context.Response.StatusCode = StatusCodes.Status307TemporaryRedirect;
            context.Response.Headers.Location = "worker/signaling";
        });
        app.MapPost("/media/worker/signaling", async context =>
        {
            using var input = new StreamReader(context.Request.Body, Encoding.UTF8);
            if (context.Request.Headers.ContainsKey("Authorization") ||
                context.Request.ContentType != "application/sdp" || await input.ReadToEndAsync() != localSdp)
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }
            context.Response.StatusCode = counterOffer ? StatusCodes.Status406NotAcceptable : StatusCodes.Status201Created;
            context.Response.Headers.Location = "../sessions/id";
            context.Response.Headers.Link = "<stun:ice.example>; rel=ice-server";
            if (!counterOffer) { context.Response.Headers.ETag = iceTag; }
            context.Response.ContentType = "application/sdp";
            await context.Response.WriteAsync(remoteSdp);
        });
        app.MapPatch("/media/sessions/id", async context =>
        {
            using var input = new StreamReader(context.Request.Body, Encoding.UTF8);
            var body = await input.ReadToEndAsync();
            if (awaitingCounterOffer)
            {
                var accepted = context.Request.ContentType == "application/sdp" && body == localAnswer &&
                    !context.Request.Headers.ContainsKey("If-Match");
                if (accepted)
                {
                    awaitingCounterOffer = false;
                    context.Response.Headers.ETag = iceTag;
                }
                context.Response.StatusCode = accepted ? StatusCodes.Status204NoContent : StatusCodes.Status400BadRequest;
            }
            else if (context.Request.ContentType != "application/trickle-ice-sdpfrag")
            {
                context.Response.StatusCode = StatusCodes.Status415UnsupportedMediaType;
            }
            else if (body == restartOffer && context.Request.Headers.IfMatch == "*")
            {
                iceTag = "\"restarted\"";
                context.Response.Headers.ETag = iceTag;
                context.Response.ContentType = "application/trickle-ice-sdpfrag";
                await context.Response.WriteAsync(restartAnswer);
            }
            else if (body == candidateFragment)
            {
                context.Response.StatusCode = context.Request.Headers.IfMatch == iceTag
                    ? StatusCodes.Status204NoContent : StatusCodes.Status412PreconditionFailed;
            }
            else
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
            }
        });
        app.MapDelete("/media/sessions/id", context =>
        {
            context.Response.StatusCode = context.Request.Headers.ContainsKey("If-Match")
                ? StatusCodes.Status400BadRequest : StatusCodes.Status200OK;
            return Task.CompletedTask;
        });

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await app.StartAsync(deadline.Token);
        var staging = Directory.CreateTempSubdirectory("xregistry-media-tls-");
        try
        {
            await using var proxy = await HttpsDeploymentEndpointTests.TlsProxy.StartAsync(staging.FullName,
                new Uri(app.Urls.Single()), certificate, key);
            await ExchangeAsync(proxy.Address);
        }
        finally
        {
            staging.Delete(recursive: true);
        }

        async Task ExchangeAsync(Uri address)
        {
            var uri = new Uri(address, "/media/entry");
            var worker = new Uri(address, "/media/worker/signaling");
            var usage = whep ? "consumer" : "producer";
            var protocol = whep ? "WHEP/draft-ietf-wish-whep-03" : "WHIP/RFC9725";
            var endpoint = EndpointDefinition.MaterializeMedia(RegistryJson.Parse($$$"""
            {"protocol":"WebRTC","usage":["{{{usage}}}"],"protocoloptions":{
              "signaling":"{{{protocol}}}","endpoints":[{"uri":"{{{uri.AbsoluteUri}}}"}]}}
            """));
            using var client = new HttpClient(new HttpClientHandler
            {
                AllowAutoRedirect = false,
                ServerCertificateCustomValidationCallback = (_, peer, _, errors) =>
                    peer is not null && (errors & ~SslPolicyErrors.RemoteCertificateChainErrors) == 0 &&
                    peer.RawData.AsSpan().SequenceEqual(certificate.RawData)
            });
            var start = DateTimeOffset.UtcNow;
            var offerSdp = Encoding.ASCII.GetBytes(localSdp);
            using var offer = whep ? MediaWhepSignaling.CreateOfferRequest(endpoint, 0, offerSdp) :
                MediaWhipSignaling.CreateOfferRequest(endpoint, 0, offerSdp);
            offer.Headers.Authorization = new("Bearer", "fixture");
            using var redirect = await client.SendAsync(offer, deadline.Token);
            using var redirected = whep
                ? MediaWhepSignaling.CreateRedirectedOfferRequest(uri, redirect, offerSdp, target => target == worker)
                : MediaWhipSignaling.CreateRedirectedOfferRequest(uri, redirect, offerSdp, target => target == worker);
            using var created = await client.SendAsync(redirected, deadline.Token);
            var sdp = await created.Content.ReadAsByteArrayAsync(deadline.Token);
            await Assert.That(WhipIceServer.Parse(created.Headers.GetValues("Link")).Single().Url).IsEqualTo("stun:ice.example");

            if (whep)
            {
                var session = MediaWhepSignaling.ReadOfferResponse(worker, created, sdp, start);
                await Assert.That(Encoding.UTF8.GetString(session.Sdp.Span)).IsEqualTo(remoteSdp);
                var currentLocalSdp = offerSdp;
                if (counterOffer)
                {
                    currentLocalSdp = Encoding.ASCII.GetBytes(localAnswer);
                    using var answer = MediaWhepSignaling.CreateCounterOfferAnswerRequest(session, currentLocalSdp, start);
                    using var accepted = await client.SendAsync(answer, deadline.Token);
                    session = MediaWhepSignaling.CompleteCounterOffer(session, accepted, await accepted.Content.ReadAsByteArrayAsync(deadline.Token));
                }
                using var restart = MediaWhepSignaling.CreateIceRestartRequest(session, Encoding.ASCII.GetBytes(restartOffer), currentLocalSdp);
                using var restarted = await client.SendAsync(restart, deadline.Token);
                var result = MediaWhepSignaling.ReadIceRestartResponse(session, restarted, await restarted.Content.ReadAsByteArrayAsync(deadline.Token));
                await Assert.That(Encoding.UTF8.GetString(result.AnswerFragment.Span)).IsEqualTo(restartAnswer);
                await VerifyCandidateTagsAsync(client, fragment => MediaWhepSignaling.CreateTrickleIceRequest(session, fragment),
                    fragment => MediaWhepSignaling.CreateTrickleIceRequest(result.Session, fragment), MediaWhepSignaling.ValidateTrickleIceResponse);
                using var delete = MediaWhepSignaling.CreateTerminationRequest(result.Session);
                using var removed = await client.SendAsync(delete, deadline.Token);
                await Assert.That(removed.StatusCode).IsEqualTo(HttpStatusCode.OK);
            }
            else
            {
                var session = MediaWhipSignaling.ReadCreatedSession(worker, created, sdp);
                await Assert.That(Encoding.UTF8.GetString(session.AnswerSdp.Span)).IsEqualTo(remoteSdp);
                using var restart = MediaWhipSignaling.CreateIceRestartRequest(session, Encoding.ASCII.GetBytes(restartOffer), offerSdp);
                using var restarted = await client.SendAsync(restart, deadline.Token);
                var result = MediaWhipSignaling.ReadIceRestartResponse(session, restarted, await restarted.Content.ReadAsByteArrayAsync(deadline.Token));
                await Assert.That(Encoding.UTF8.GetString(result.AnswerFragment.Span)).IsEqualTo(restartAnswer);
                await VerifyCandidateTagsAsync(client, fragment => MediaWhipSignaling.CreateTrickleIceRequest(session, fragment),
                    fragment => MediaWhipSignaling.CreateTrickleIceRequest(result.Session, fragment), MediaWhipSignaling.ValidateTrickleIceResponse);
                using var delete = MediaWhipSignaling.CreateTerminationRequest(result.Session);
                using var removed = await client.SendAsync(delete, deadline.Token);
                await Assert.That(removed.StatusCode).IsEqualTo(HttpStatusCode.OK);
            }
        }

        async Task VerifyCandidateTagsAsync(HttpClient client,
            Func<ReadOnlyMemory<byte>, HttpRequestMessage> createStale,
            Func<ReadOnlyMemory<byte>, HttpRequestMessage> createCurrent,
            Action<HttpResponseMessage, ReadOnlyMemory<byte>> validate)
        {
            using var stale = createStale(candidates);
            using var rejected = await client.SendAsync(stale, deadline.Token);
            await Assert.That(rejected.StatusCode).IsEqualTo(HttpStatusCode.PreconditionFailed);
            using var trickle = createCurrent(candidates);
            using var accepted = await client.SendAsync(trickle, deadline.Token);
            validate(accepted, await accepted.Content.ReadAsByteArrayAsync(deadline.Token));
        }
    }
}
