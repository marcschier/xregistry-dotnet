// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using TUnit.Assertions;
using TUnit.Core;

namespace XRegistry.Models.Tests;

public class MediaEndpointDefinitionTests
{
    private const string MidExtension = "a=extmap:1 urn:ietf:params:rtp-hdrext:sdes:mid";

    [Test]
    [Arguments("audio video", 9, "recvonly", "", null)]
    [Arguments("audio video", 9, "recvonly", "audio", null)]
    [Arguments("audio video", 9, "recvonly", "video", "BUNDLE transport")]
    [Arguments("audio video", 9, "recvonly", "video-offer", null)]
    [Arguments("audio video", 9, "recvonly", "no-tag-mux", "must confirm RTCP multiplexing")]
    [Arguments("audio video", 9, "recvonly", "offer-no-tag-mux", "must advertise RTCP multiplexing")]
    [Arguments("audio video", 9, "recvonly", "missing-tag-only", "must preserve the offer's RTCP mux-only attribute")]
    [Arguments("audio video missing", 9, "recvonly", "", "unknown media identifier")]
    [Arguments("audio", 9, "recvonly", "", "BUNDLE transport")]
    [Arguments("video audio", 9, "recvonly", "", "BUNDLE transport")]
    [Arguments("audio video", 0, "recvonly", "", "BUNDLE transport")]
    [Arguments("audio video", 9, "sendrecv", "", "recvonly")]
    public async Task WhipBundleOnlyVideoUsesTheEnabledAudioTransport(string group, int audioPort,
        string videoDirection, string muxOnlySection, string? error)
    {
        var endpoint = EndpointDefinition.MaterializeMedia(Endpoint("WebRTC", "producer",
            """{"signaling":"WHIP/RFC9725","audiocodec":"Opus","endpoints":[{"uri":"https://media.example/ingest"}]}"""));
        var offer = Sdp("audio video", 9, "sendonly", "sendonly",
            muxOnlySection switch
            {
                "audio" or "missing-tag-only" => "audio",
                "video-offer" => "video",
                "offer-no-tag-mux" => "no-tag-mux",
                _ => ""
            });
        var session = new MediaWhipSession(new("https://media.example/session"),
            Sdp(group, audioPort, "recvonly", videoDirection, muxOnlySection), null);
        if (error is not null)
        {
            if (muxOnlySection == "missing-tag-only")
            {
                var invalid = await Assert.That(() => MediaWhipSignaling.ReadReceivingMappings(endpoint, session, offer))
                    .Throws<InvalidDataException>();
                await Assert.That(invalid!.Message).Contains(error);
                return;
            }
            var failure = await Assert.That(() => MediaWhipSignaling.ReadReceivingMappings(endpoint, session, offer))
                .Throws<RegistryException>();
            await Assert.That(failure!.Diagnostic.Message).Contains(error);
            return;
        }

        var mappings = MediaWhipSignaling.ReadReceivingMappings(endpoint, session, offer);
        var video = mappings.Single(mapping => mapping.MediaKind == "video");
        await Assert.That(mappings.Single(mapping => mapping.MediaKind == "audio").RequiresRtcpMultiplexing)
            .IsEqualTo(muxOnlySection == "audio");
        await Assert.That(video.CanReceive && video.IsBundleOnly && !video.CanSend).IsTrue();
        await Assert.That(video.Port).IsEqualTo((ushort)0);
        await Assert.That(video.Connections.Count).IsEqualTo(0);
        await Assert.That(video.BundleTransportMid).IsEqualTo("audio");
        await Assert.That(video.AdvertisesRtcpMultiplexing).IsFalse();

        static byte[] Sdp(string mids, int port, string audio, string video, string muxOnly) => Encoding.UTF8.GetBytes($"""
            v=0
            o=- 1 1 IN IP4 127.0.0.1
            s=Media
            t=0 0
            a=group:BUNDLE {mids}
            {MidExtension}
            m=audio {port} UDP/TLS/RTP/SAVPF 111
            c=IN IP4 127.0.0.1
            a=mid:audio
            a={audio}{(muxOnly == "no-tag-mux" ? "" : "\r\na=rtcp-mux")}{(muxOnly == "audio" ? "\r\na=rtcp-mux-only" : "")}
            a=rtpmap:111 opus/48000/2
            m=video 0 UDP/TLS/RTP/SAVPF 103
            a=mid:video
            a=bundle-only{(muxOnly == "video" ? "\r\na=rtcp-mux\r\na=rtcp-mux-only" : "")}
            a={video}
            a=rtpmap:103 H264/90000
            """);
    }

    [Test]
    [Arguments("rejected", true)]
    [Arguments("rejected-still-bundled", false)]
    [Arguments("activated-separately", false)]
    [Arguments("selected-as-transport", false)]
    public async Task WhipAnswerCannotMoveOrPromoteOfferedBundleOnlyMedia(string selection, bool accepted)
    {
        var endpoint = EndpointDefinition.MaterializeMedia(Endpoint("WebRTC", "producer", """
            {"signaling":"WHIP/RFC9725","audiocodec":"Opus","videocodec":"none","endpoints":[{"uri":"https://media.example/ingest"}]}
            """));
        var offer = Sdp("audio video", "sendonly", 0, "a=bundle-only\r\n");
        var answerGroup = selection switch
        {
            "selected-as-transport" => "video audio",
            "rejected-still-bundled" => "audio video",
            _ => "audio"
        };
        var session = new MediaWhipSession(new("https://media.example/session"),
            Sdp(answerGroup, "recvonly", selection is "rejected" or "rejected-still-bundled" ? 0 : 5006, ""), null);
        if (accepted)
        {
            var video = MediaWhipSignaling.ReadReceivingMappings(endpoint, session, offer)
                .Single(mapping => mapping.Mid == "video");
            await Assert.That(video.CanReceive).IsFalse();
            await Assert.That(video.BundleTransportMid).IsNull();
        }
        else if (selection == "rejected-still-bundled")
        {
            var failure = await Assert.That(() => MediaWhipSignaling.ReadReceivingMappings(endpoint, session, offer))
                .Throws<RegistryException>();
            await Assert.That(failure!.Diagnostic.Message).Contains("remove rejected media");
        }
        else
        {
            var failure = await Assert.That(() => MediaWhipSignaling.ReadReceivingMappings(endpoint, session, offer))
                .Throws<InvalidDataException>();
            await Assert.That(failure!.Message).Contains(selection == "selected-as-transport"
                ? "zero-port offered section" : "offered bundle-only media");
        }

        static byte[] Sdp(string members, string direction, int videoPort, string videoAttributes) =>
            Encoding.ASCII.GetBytes("v=0\r\no=- 1 1 IN IP4 192.0.2.1\r\ns=Media\r\nc=IN IP4 192.0.2.1\r\nt=0 0\r\n" +
                $"a=group:BUNDLE {members}\r\n{MidExtension}\r\nm=audio 5004 UDP/TLS/RTP/SAVPF 111\r\na=mid:audio\r\na={direction}\r\n" +
                $"a=rtpmap:111 opus/48000/2\r\na=rtcp-mux\r\nm=video {videoPort} UDP/TLS/RTP/SAVPF 96\r\n" +
                $"a=mid:video\r\na={direction}\r\na=rtpmap:96 H264/90000\r\na=rtcp-mux\r\n{videoAttributes}");
    }

    [Test]
    [Arguments("unchanged", null)]
    [Arguments("unoffered", "did not share a BUNDLE group")]
    [Arguments("merged", "did not share a BUNDLE group")]
    [Arguments("split", "cannot split one offered BUNDLE group")]
    [Arguments("reordered", "first eligible offered media")]
    [Arguments("first-rejected", null)]
    [Arguments("offer-orders-slides-first", null)]
    public async Task WhipAnswerPreservesOfferedBundleGroupsAndTransportPriority(string scenario, string? error)
    {
        var endpoint = EndpointDefinition.MaterializeMedia(Endpoint("WebRTC", "producer", """
            {"signaling":"WHIP/RFC9725","audiocodec":"none","endpoints":[{"uri":"https://media.example/ingest"}]}
            """));
        const string offeredGroups = "a=group:BUNDLE camera slides\r\na=group:BUNDLE aux\r\n";
        const string slidesFirst = "a=group:BUNDLE slides camera\r\na=group:BUNDLE aux\r\n";
        var offer = Sdp(scenario switch { "unoffered" => "", "offer-orders-slides-first" => slidesFirst, _ => offeredGroups },
            "sendonly");
        var answer = Sdp(scenario switch
        {
            "merged" => "a=group:BUNDLE camera aux\r\n",
            "split" => "a=group:BUNDLE camera\r\na=group:BUNDLE slides\r\na=group:BUNDLE aux\r\n",
            "reordered" or "offer-orders-slides-first" => slidesFirst,
            "first-rejected" => "a=group:BUNDLE slides\r\na=group:BUNDLE aux\r\n",
            _ => offeredGroups
        }, "recvonly", rejectCamera: scenario == "first-rejected");
        var session = new MediaWhipSession(new("https://media.example/session"), answer, null);
        if (error is null)
        {
            var mappings = MediaWhipSignaling.ReadReceivingMappings(endpoint, session, offer);
            string?[] expected = scenario switch
            {
                "first-rejected" => [null, "slides", "aux"],
                "offer-orders-slides-first" => ["slides", "slides", "aux"],
                _ => ["camera", "camera", "aux"]
            };
            await Assert.That(mappings.Select(static mapping => mapping.BundleTransportMid)
                .SequenceEqual(expected)).IsTrue();
        }
        else
        {
            var failure = await Assert.That(() => MediaWhipSignaling.ReadReceivingMappings(endpoint, session, offer))
                .Throws<InvalidDataException>();
            await Assert.That(failure!.Message).Contains(error);
        }

        static byte[] Sdp(string groups, string direction, bool rejectCamera = false) => Encoding.ASCII.GetBytes(
            "v=0\r\no=- 1 1 IN IP4 192.0.2.1\r\ns=Media\r\nc=IN IP4 192.0.2.1\r\nt=0 0\r\n" + groups + MidExtension + "\r\n" +
            Track("camera", rejectCamera ? 0 : 5004, direction) + Track("slides", 5006, direction) + Track("aux", 5008, direction));

        static string Track(string id, int port, string direction) =>
            $"m=video {port} UDP/TLS/RTP/SAVPF 96\r\na=mid:{id}\r\na={direction}\r\n" +
            "a=rtcp-mux\r\na=rtpmap:96 H264/90000\r\n";
    }

    [Test]
    [Arguments("H264", "packetization-mode=1", true, true)]
    [Arguments("h264", "packetization-mode=1", true, true)]
    [Arguments("VP8", "", true, false)]
    [Arguments("H264", "packetization-mode=0", true, false)]
    [Arguments("VP8", "", false, true)]
    [Arguments("H264", "PROFILE-LEVEL-ID=42000A;packetization-mode=1", true, true)]
    [Arguments("H264", "packetization-mode=1;profile-level-id=42001f", true, false)]
    [Arguments("H264", "max-fs=3600;packetization-mode=1", true, false)]
    public async Task WhipBundledPayloadNumbersMustAgreeOnCodecAndPacketization(
        string encoding, string parameters, bool sharedGroup, bool accepted)
    {
        var endpoint = EndpointDefinition.MaterializeMedia(Endpoint("WebRTC", "producer", """
            {"signaling":"WHIP/RFC9725","audiocodec":"none","endpoints":[{"uri":"https://media.example/ingest"}]}
            """));
        var groups = sharedGroup ? "a=group:BUNDLE camera slides\r\n" : "a=group:BUNDLE camera\r\na=group:BUNDLE slides\r\n";
        byte[] Sdp(string direction) => Encoding.ASCII.GetBytes(
            "v=0\r\no=- 1 1 IN IP4 192.0.2.1\r\ns=Media\r\nc=IN IP4 192.0.2.1\r\nt=0 0\r\n" + groups + MidExtension + "\r\n" +
            $"m=video 5004 UDP/TLS/RTP/SAVPF 96\r\na=mid:camera\r\na={direction}\r\n" +
            "a=rtcp-mux\r\na=rtpmap:96 H264/90000\r\na=fmtp:96 packetization-mode=1\r\n" +
            $"m=video 5006 UDP/TLS/RTP/SAVPF 96\r\na=mid:slides\r\na={direction}\r\na=rtcp-mux\r\na=rtpmap:96 {encoding}/90000\r\n" +
            (parameters.Length != 0 ? $"a=fmtp:96 {parameters}\r\n" : ""));
        var session = new MediaWhipSession(new("https://media.example/session"), Sdp("recvonly"), null);
        var offer = Sdp("sendonly");
        if (accepted)
        {
            var mappings = MediaWhipSignaling.ReadReceivingMappings(endpoint, session, offer);
            await Assert.That(mappings.Count).IsEqualTo(2);
            await Assert.That(mappings[1].Encoding).IsEqualTo(encoding);
        }
        else
        {
            var failure = await Assert.That(() => MediaWhipSignaling.ReadReceivingMappings(endpoint, session, offer))
                .Throws<RegistryException>();
            await Assert.That(failure!.Diagnostic.Message).Contains("different codec configurations within a BUNDLE group");
        }
    }

    [Test]
    [Arguments(96, "UDP/TLS/RTP/SAVPF", "VP8/90000", "max-fr=30", "a=rtcp-fb:96 nack pli\r\na=rtcp-fb:* nack\r\n", null)]
    [Arguments(96, "UDP/TLS/RTP/SAVPF", "VP8/90000", "max-fr=30", "a=rtcp-fb:* nack\r\n", "matching RTCP feedback")]
    [Arguments(96, "UDP/TLS/RTP/SAVPF", "VP8/90000", "max-fr=15", "", "different codec configurations")]
    [Arguments(96, "UDP/TLS/RTP/SAVPF", "VP8/80000", "max-fr=30", "", "different codec configurations")]
    [Arguments(97, "UDP/TLS/RTP/SAVPF", "VP8/90000", "max-fr=15", "", null)]
    [Arguments(97, "TCP/DTLS/RTP/SAVPF", "VP8/90000", "max-fr=30", "", "same transport profile")]
    public async Task WhipBundleOnlyMediaMustUseTheSharedRtpSession(
        int payload, string profile, string encoding, string parameters, string feedback, string? error)
    {
        var endpoint = EndpointDefinition.MaterializeMedia(Endpoint("WebRTC", "producer", """
            {"signaling":"WHIP/RFC9725","videocodec":"VP8","audiocodec":"none","endpoints":[{"uri":"https://media.example/ingest"}]}
            """));
        byte[] Sdp(string direction, bool offer) => Encoding.ASCII.GetBytes(
            "v=0\r\no=- 1 1 IN IP4 192.0.2.1\r\ns=Media\r\nc=IN IP4 192.0.2.1\r\nt=0 0\r\na=group:BUNDLE camera slides\r\n" + MidExtension + "\r\n" +
            $"m=video 5004 UDP/TLS/RTP/SAVPF 96\r\na=mid:camera\r\na={direction}\r\n" +
            "a=rtcp-mux\r\na=rtpmap:96 VP8/90000\r\na=fmtp:96 max-fr=30\r\n" +
            (offer ? "a=rtcp-fb:96 nack\r\na=rtcp-fb:* nack pli\r\n" : "") +
            $"m=video {(offer ? 0 : 5004)} {(offer ? profile : "UDP/TLS/RTP/SAVPF")} {payload}\r\na=mid:slides\r\na={direction}\r\n" +
            (offer ? "a=bundle-only\r\n" : "") +
            $"a=rtpmap:{payload} {(offer ? encoding : "VP8/90000")}\r\na=fmtp:{payload} {(offer ? parameters : "max-fr=30")}\r\n" +
            (offer ? feedback : ""));
        var session = new MediaWhipSession(new("https://media.example/session"), Sdp("recvonly", false), null);
        var offer = Sdp("sendonly", true);
        if (error is null)
        {
            var mappings = MediaWhipSignaling.ReadReceivingMappings(endpoint, session, offer);
            await Assert.That(mappings.Count).IsEqualTo(2);
            await Assert.That(mappings[1].BundleTransportMid).IsEqualTo("camera");
        }
        else
        {
            var failure = await Assert.That(() => MediaWhipSignaling.ReadReceivingMappings(endpoint, session, offer))
                .Throws<RegistryException>();
            await Assert.That(failure!.Diagnostic.Message).Contains(error);
        }
    }

    [Test]
    [Arguments(MidExtension, "", "", null)]
    [Arguments("", MidExtension, MidExtension, null)]
    [Arguments("", MidExtension, "", "requires an active RTP MID")]
    [Arguments("", MidExtension, "a=extmap:2 urn:ietf:params:rtp-hdrext:sdes:mid", "must agree on the RTP MID")]
    [Arguments("", MidExtension, "a=extmap:1/inactive urn:ietf:params:rtp-hdrext:sdes:mid", "requires an active RTP MID")]
    [Arguments(MidExtension, "", MidExtension, "cannot mix session and media levels")]
    [Arguments("", MidExtension + "\r\na=extmap:3 urn:ietf:params:rtp-hdrext:ssrc-audio-level", MidExtension, null)]
    [Arguments("", MidExtension + "\r\na=extmap:3 urn:ietf:params:rtp-hdrext:ssrc-audio-level",
        MidExtension + "\r\na=extmap:3 urn:ietf:params:rtp-hdrext:toffset", "must identify the same extension")]
    [Arguments("", MidExtension + "\r\na=extmap:3 urn:ietf:params:rtp-hdrext:ssrc-audio-level",
        MidExtension + "\r\na=extmap:3 urn:ietf:params:rtp-hdrext:encrypt urn:ietf:params:rtp-hdrext:ssrc-audio-level",
        "must identify the same extension")]
    public async Task WhipBundledRtpRequiresAnActiveMidExtension(
        string sessionExtension, string firstExtension, string secondExtension, string? error)
    {
        var endpoint = EndpointDefinition.MaterializeMedia(Endpoint("WebRTC", "producer", """
            {"signaling":"WHIP/RFC9725","audiocodec":"none","endpoints":[{"uri":"https://media.example/ingest"}]}
            """));
        var offer = Sdp("sendonly", sessionExtension, firstExtension, secondExtension);
        var session = new MediaWhipSession(new("https://media.example/session"), Sdp("recvonly", MidExtension, "", ""), null);
        if (error is null)
        {
            var mappings = MediaWhipSignaling.ReadReceivingMappings(endpoint, session, offer);
            await Assert.That(mappings.Count).IsEqualTo(2);
        }
        else
        {
            var failure = await Assert.That(() => MediaWhipSignaling.ReadReceivingMappings(endpoint, session, offer))
                .Throws<RegistryException>();
            await Assert.That(failure!.Diagnostic.Message).Contains(error);
        }

        static byte[] Sdp(string direction, string session, string first, string second) => Encoding.ASCII.GetBytes(
            "v=0\r\no=- 1 1 IN IP4 192.0.2.1\r\ns=Media\r\nc=IN IP4 192.0.2.1\r\nt=0 0\r\na=group:BUNDLE first second\r\n" +
            Line(session) + Track("first", direction, first) + Track("second", direction, second));

        static string Track(string id, string direction, string extension) =>
            $"m=video 5004 UDP/TLS/RTP/SAVPF 96\r\na=mid:{id}\r\na={direction}\r\n" +
            "a=rtcp-mux\r\na=rtpmap:96 H264/90000\r\n" + Line(extension);

        static string Line(string extension) => extension.Length == 0 ? "" : extension + "\r\n";
    }

    [Test]
    [Arguments(false, "a=extmap:1/recvonly urn:ietf:params:rtp-hdrext:sdes:mid", true)]
    [Arguments(false, "a=extmap:2/recvonly urn:ietf:params:rtp-hdrext:sdes:mid", false)]
    [Arguments(false, "a=extmap:1 urn:ietf:params:rtp-hdrext:encrypt urn:ietf:params:rtp-hdrext:sdes:mid", false)]
    [Arguments(true, "a=extmap:1/inactive urn:ietf:params:rtp-hdrext:sdes:mid\r\na=extmap:2/recvonly urn:ietf:params:rtp-hdrext:encrypt urn:ietf:params:rtp-hdrext:sdes:mid", true)]
    public async Task WhipAnswerMustPreserveOfferedMidExtension(bool offerEncrypted, string answerExtension, bool accepted)
    {
        var endpoint = EndpointDefinition.MaterializeMedia(Endpoint("WebRTC", "producer", """
            {"signaling":"WHIP/RFC9725","audiocodec":"none","endpoints":[{"uri":"https://media.example/ingest"}]}
            """));
        var offer = Sdp("sendonly", "a=extmap:1/sendonly urn:ietf:params:rtp-hdrext:sdes:mid" +
            (offerEncrypted ? "\r\na=extmap:2/sendonly urn:ietf:params:rtp-hdrext:encrypt urn:ietf:params:rtp-hdrext:sdes:mid" : ""));
        var session = new MediaWhipSession(new("https://media.example/session"), Sdp("recvonly", answerExtension), null);
        if (accepted)
        {
            var mapping = MediaWhipSignaling.ReadReceivingMappings(endpoint, session, offer).Single();
            await Assert.That(mapping.BundleTransportMid).IsEqualTo("camera");
        }
        else
        {
            var failure = await Assert.That(() => MediaWhipSignaling.ReadReceivingMappings(endpoint, session, offer))
                .Throws<InvalidDataException>();
            await Assert.That(failure!.Message).Contains("preserve the offered RTP MID header extension");
        }

        static byte[] Sdp(string direction, string extension) => Encoding.ASCII.GetBytes(
            "v=0\r\no=- 1 1 IN IP4 192.0.2.1\r\ns=Media\r\nc=IN IP4 192.0.2.1\r\nt=0 0\r\na=group:BUNDLE camera\r\n" +
            $"m=video 5004 UDP/TLS/RTP/SAVPF 96\r\na=mid:camera\r\na={direction}\r\n" +
            $"a=rtcp-mux\r\na=rtpmap:96 H264/90000\r\n{extension}\r\n");
    }

    [Test]
    [Arguments(false, "a=ptime:0.125\r\na=maxptime:20\r\n", null)]
    [Arguments(false, "a=ptime:1\r\na=maxptime:20\r\n", "matching RTP timing")]
    [Arguments(false, "a=ptime:0.125\r\n", "matching RTP timing")]
    [Arguments(false, "a=ptime:0\r\na=maxptime:20\r\n", "positive SDP number")]
    [Arguments(true, "a=framerate:29.97\r\n", null)]
    [Arguments(true, "a=framerate:30\r\n", "matching RTP timing")]
    public async Task WhipBundledPayloadNumbersMustAgreeOnRtpTiming(bool video, string secondTiming, string? error)
    {
        var endpoint = EndpointDefinition.MaterializeMedia(Endpoint("WebRTC", "producer", $$"""
            {"signaling":"WHIP/RFC9725","videocodec":"{{(video ? "H264" : "none")}}","audiocodec":"{{(video ? "none" : "Opus")}}",
             "endpoints":[{"uri":"https://media.example/ingest"}]}
            """));
        var timing = video ? "a=framerate:29.97\r\n" : "a=ptime:0.125\r\na=maxptime:20\r\n";
        var offer = Sdp("sendonly", secondTiming);
        var session = new MediaWhipSession(new("https://media.example/session"), Sdp("recvonly", timing), null);
        if (error is null)
        {
            var mappings = MediaWhipSignaling.ReadReceivingMappings(endpoint, session, offer);
            await Assert.That(mappings.Count).IsEqualTo(2);
        }
        else
        {
            var failure = await Assert.That(() => MediaWhipSignaling.ReadReceivingMappings(endpoint, session, offer))
                .Throws<RegistryException>();
            await Assert.That(failure!.Diagnostic.Message).Contains(error);
        }

        byte[] Sdp(string direction, string second) => Encoding.ASCII.GetBytes(
            "v=0\r\no=- 1 1 IN IP4 192.0.2.1\r\ns=Media\r\nc=IN IP4 192.0.2.1\r\nt=0 0\r\na=group:BUNDLE first second\r\n" + MidExtension + "\r\n" +
            Track("first", direction, timing) + Track("second", direction, second));

        string Track(string id, string direction, string attributes) =>
            $"m={(video ? "video" : "audio")} 5004 UDP/TLS/RTP/SAVPF 111\r\na=mid:{id}\r\na={direction}\r\n" +
            $"a=rtcp-mux\r\na=rtpmap:111 {(video ? "H264/90000" : "opus/48000/2")}\r\n" + attributes;
    }

    [Test]
    [Arguments("H264", 1, "sendonly", "camera", true)]
    [Arguments("H264", 1, "sendrecv", "camera", true)]
    [Arguments("H264", 0, "sendonly", "camera", false)]
    [Arguments("VP8", 1, "sendonly", "camera", false)]
    [Arguments("H264", 1, "recvonly", "camera", false)]
    [Arguments("H264", 1, "inactive", "camera", false)]
    [Arguments("H264", 1, "sendonly", "Camera", false)]
    public async Task WhipChecksAnswerMappingsAgainstTheCorrespondingSendingMediaSection(string codec, int mode,
        string direction, string mediaId, bool accepted)
    {
        var producer = EndpointDefinition.MaterializeMedia(Endpoint("WebRTC", "producer", """
            {"signaling":"WHIP/RFC9725","audiocodec":"none","endpoints":[{"uri":"https://media.example/ingest"}]}
            """));
        var offer = Sdp(codec, mode, direction, mediaId);
        var session = new MediaWhipSession(new("https://media.example/session"), Sdp("H264", 1, "recvonly", "camera"), null);
        if (accepted)
        {
            await Assert.That(MediaWhipSignaling.ReadReceivingMappings(producer, session, offer).Single().Encoding)
                .IsEqualTo("H264");
        }
        else if (direction is "recvonly" or "inactive")
        {
            var failure = await Assert.That(() => MediaWhipSignaling.ReadReceivingMappings(producer, session, offer))
                .Throws<RegistryException>();
            await Assert.That(failure!.Diagnostic.Message).Contains("sendonly or sendrecv");
        }
        else
        {
            var failure = await Assert.That(() => MediaWhipSignaling.ReadReceivingMappings(producer, session, offer))
                .Throws<InvalidDataException>();
            await Assert.That(failure!.Message).Contains("not offered");
        }

        static byte[] Sdp(string name, int packetization, string direction, string mediaId) =>
            Encoding.UTF8.GetBytes(FormattableString.Invariant(
                $"v=0\r\no=- 1 1 IN IP4 192.0.2.1\r\ns=Media\r\nc=IN IP4 192.0.2.1\r\nt=0 0\r\nm=video 5004 UDP/TLS/RTP/SAVPF 103\r\na=mid:{mediaId}\r\na={direction}\r\na=rtpmap:103 {name}/90000\r\na=fmtp:103 packetization-mode={packetization}\r\n"));
    }

    [Test]
    [Arguments("a=rtcp-mux\r\n", true)]
    [Arguments("", false)]
    public async Task WhipMuxOnlyOfferRequiresTheAnswerToAcceptMultiplexing(string answerAttributes, bool valid)
    {
        var endpoint = EndpointDefinition.MaterializeMedia(Endpoint("WebRTC", "producer", """
            {"signaling":"WHIP/RFC9725","audiocodec":"none","endpoints":[{"uri":"https://media.example/ingest"}]}
            """));
        const string common = "v=0\r\no=- 1 1 IN IP4 192.0.2.1\r\ns=Media\r\nc=IN IP4 192.0.2.1\r\nt=0 0\r\n" +
            "m=video 5004 UDP/TLS/RTP/SAVPF 103\r\na=rtpmap:103 H264/90000\r\n";
        var offer = Encoding.ASCII.GetBytes(common + "a=sendonly\r\na=rtcp-mux\r\na=rtcp-mux-only\r\n");
        var session = new MediaWhipSession(new("https://media.example/session"),
            Encoding.ASCII.GetBytes(common + "a=recvonly\r\n" + answerAttributes), null);
        if (valid)
        {
            var answer = MediaWhipSignaling.ReadReceivingMappings(endpoint, session, offer).Single();
            await Assert.That(answer.AdvertisesRtcpMultiplexing).IsTrue();
            await Assert.That(answer.RequiresRtcpMultiplexing).IsFalse();
            var invalid = session with
            {
                AnswerSdp = Encoding.ASCII.GetBytes(common + "a=recvonly\r\na=rtcp-mux\r\na=rtcp-mux-only\r\n")
            };
            await Assert.That(() => MediaWhipSignaling.ReadReceivingMappings(endpoint, invalid, offer))
                .Throws<RegistryException>();
        }
        else
        {
            var error = await Assert.That(() => MediaWhipSignaling.ReadReceivingMappings(endpoint, session, offer))
                .Throws<InvalidDataException>();
            await Assert.That(error!.Message).Contains("mux-only");
        }
    }

    [Test]
    [Arguments("a=rtcp-mux\r\na=rtcp:5004 IN IP4 192.0.2.1\r\n", true)]
    [Arguments("", false)]
    [Arguments("a=rtcp-mux\r\na=rtcp:5005\r\n", false)]
    [Arguments("a=rtcp-mux\r\na=rtcp:5004 IN IP4 192.0.2.2\r\n", false)]
    public async Task RtpMuxOnlyRequiresAnAdvertisedMuxAndMatchingExplicitEndpoint(string attributes, bool valid)
    {
        var endpoint = EndpointDefinition.MaterializeMedia(ValidEndpoint("RTP/2", "consumer"));
        var sdp = "v=0\r\no=- 1 1 IN IP4 192.0.2.1\r\ns=Media\r\nc=IN IP4 192.0.2.1\r\nt=0 0\r\n" +
            "m=audio 5004 RTP/AVP 0\r\na=rtcp-mux-only\r\n" + attributes;
        if (valid)
        {
            var mapping = endpoint.ReadPublicRtpSessionDescription(sdp).Single();
            await Assert.That(mapping.RequiresRtcpMultiplexing).IsTrue();
            await Assert.That(mapping.AdvertisesRtcpMultiplexing).IsTrue();
        }
        else
        {
            var error = await Assert.That(() => endpoint.ReadPublicRtpSessionDescription(sdp)).Throws<RegistryException>();
            await Assert.That(error!.Diagnostic.Message).Contains("mux-only");
        }
    }

    [Test]
    [Arguments("UDP/TLS/RTP/SAVPF", "recvonly", "H264", null)]
    [Arguments("UDP/TLS/RTP/SAVPF", "recvonly", "VP8", "effective producer codec")]
    [Arguments("UDP/TLS/RTP/SAVPF", "sendonly", "H264", "recvonly")]
    [Arguments("UDP/TLS/RTP/SAVPF", "sendrecv", "H264", "recvonly")]
    [Arguments("UDP/TLS/RTP/SAVPF", "inactive", "H264", "recvonly")]
    [Arguments("UDP/TLS/RTP/SAVPF", null, "H264", "recvonly")]
    [Arguments("RTP/AVP", "recvonly", "H264", "DTLS-SRTP")]
    public async Task WhipAnswerChecksReceivingCodecAndProtectedRtp(string profile, string? direction, string codec, string? error)
    {
        var endpoint = EndpointDefinition.MaterializeMedia(Endpoint("WebRTC", "producer",
            """{"signaling":"WHIP/RFC9725","audiocodec":"none","endpoints":[{"uri":"https://media.example/ingest"}]}"""));
        var sdp = Encoding.UTF8.GetBytes($"v=0\r\no=- 1 1 IN IP4 192.0.2.1\r\ns=Media\r\nc=IN IP4 192.0.2.1\r\n" +
            $"t=0 0\r\nm=video 5004 {profile} 103\r\n" +
            (direction is null ? "" : $"a={direction}\r\n") + $"a=rtpmap:103 {codec}/90000\r\n");
        var session = new MediaWhipSession(new("https://media.example/session"), sdp, null);
        if (error is not null)
        {
            var failure = await Assert.That(() => MediaWhipSignaling.ReadReceivingMappings(endpoint, session))
                .Throws<RegistryException>();
            await Assert.That(failure!.Diagnostic.Message).Contains(error);
        }
        else
        {
            var mapping = MediaWhipSignaling.ReadReceivingMappings(endpoint, session).Single();
            await Assert.That(mapping.PayloadType).IsEqualTo(103);
            await Assert.That(mapping.CanReceive).IsTrue();
        }
    }

    [Test]
    [Arguments(false, "recvonly", true)]
    [Arguments(false, "sendrecv", true)]
    [Arguments(false, "sendonly", false)]
    [Arguments(false, "inactive", false)]
    [Arguments(true, "recvonly", true)]
    [Arguments(true, "sendrecv", false)]
    public async Task WhepChecksReceivingDirectionsForPlayerOffersAndAnswers(bool answersCounterOffer, string direction, bool accepted)
    {
        var sdp = Encoding.UTF8.GetBytes($"""
            v=0
            o=- 1 1 IN IP4 127.0.0.1
            s=Media
            c=IN IP4 127.0.0.1
            t=0 0
            m=audio 9 UDP/TLS/RTP/SAVPF 111
            a={direction}
            a=rtpmap:111 opus/48000/2
            """);
        if (!accepted)
        {
            var failure = await Assert.That(() => MediaWhepSignaling.ReadReceivingMappings(sdp, answersCounterOffer))
                .Throws<RegistryException>();
            await Assert.That(failure!.Diagnostic.Message).Contains("recvonly");
            return;
        }
        var mapping = MediaWhepSignaling.ReadReceivingMappings(sdp, answersCounterOffer).Single();
        await Assert.That(mapping.CanReceive).IsTrue();
        await Assert.That(mapping.CanSend).IsEqualTo(direction == "sendrecv");
    }

    [Test]
    [Arguments(false, "sendonly", true)]
    [Arguments(false, "sendrecv", false)]
    [Arguments(true, "sendrecv", true)]
    [Arguments(true, "recvonly", false)]
    public async Task WhepChecksSendingDirectionsForAnswersAndCounterOffers(bool counter, string direction, bool accepted)
    {
        var sdp = Encoding.UTF8.GetBytes($"""
            v=0
            o=- 1 1 IN IP4 127.0.0.1
            s=Media
            c=IN IP4 127.0.0.1
            t=0 0
            m=audio 9 UDP/TLS/RTP/SAVPF 111
            a={direction}
            a=rtpmap:111 opus/48000/2
            """);
        var uri = new Uri("https://media.example/play");
        using var response = new HttpResponseMessage(counter ? HttpStatusCode.NotAcceptable : HttpStatusCode.Created);
        response.Content.Headers.ContentType = new("application/sdp");
        response.Headers.Location = new Uri("/session", UriKind.Relative);
        var session = MediaWhepSignaling.ReadOfferResponse(uri, response, sdp, DateTimeOffset.UnixEpoch);
        if (!accepted)
        {
            var failure = await Assert.That(() => MediaWhepSignaling.ReadSendingMappings(session)).Throws<RegistryException>();
            await Assert.That(failure!.Diagnostic.Message).Contains("sendonly");
            return;
        }
        if (counter)
        {
            using var acknowledgment = new HttpResponseMessage(HttpStatusCode.NoContent);
            session = MediaWhepSignaling.CompleteCounterOffer(session, acknowledgment, default);
        }
        var mapping = MediaWhepSignaling.ReadSendingMappings(session).Single();
        await Assert.That(mapping.CanSend).IsTrue();
        await Assert.That(mapping.CanReceive).IsEqualTo(direction == "sendrecv");
        var player = Encoding.UTF8.GetString(sdp).Replace($"a={direction}", "a=recvonly", StringComparison.Ordinal);
        MediaWhepSignaling.ValidatePlaybackMappings(session, Encoding.UTF8.GetBytes(player));
        var differentSection = Encoding.UTF8.GetBytes(player.Replace("a=recvonly", "a=mid:other\na=recvonly", StringComparison.Ordinal));
        var failureToMatch = await Assert.That(() => MediaWhepSignaling.ValidatePlaybackMappings(session, differentSection))
            .Throws<InvalidDataException>();
        await Assert.That(failureToMatch!.Message).Contains("not offered for that media section");
    }

    [Test]
    [Arguments("Sun, 06 Nov 1994 08:49:37 GMT", 1994)]
    [Arguments("Sunday, 06-Nov-94 08:49:37 GMT", 1994)]
    [Arguments("Sun Nov  6 08:49:37 1994", 1994)]
    [Arguments("Friday, 27-Nov-26 15:00:00 GMT", 2026)]
    [Arguments("Monday, 06-Nov-94 08:49:37 GMT", 0)]
    [Arguments("1994-11-06T08:49:37Z", 0)]
    public async Task WhepCounterOfferReadsHttpDateFormatsWithoutAcceptingArbitraryDateStrings(string text, int year)
    {
        var start = new DateTimeOffset(2026, 11, 27, 15, 0, 0, TimeSpan.Zero);
        using var response = new HttpResponseMessage(HttpStatusCode.NotAcceptable);
        response.Headers.Location = new Uri("/session", UriKind.Relative);
        response.Content.Headers.ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.Parse(
            $"application/sdp; valid-until=\"{text}\"");
        MediaWhepOfferResponse Read() => MediaWhepSignaling.ReadOfferResponse(
            new("https://media.example/play"), response, "v=0"u8.ToArray(), start);
        if (year == 0)
        {
            await Assert.That(() => Read()).Throws<InvalidDataException>();
        }
        else
        {
            var deadline = year == 1994 ? new DateTimeOffset(1994, 11, 6, 8, 49, 37, TimeSpan.Zero) : start;
            await Assert.That(Read().CounterOfferExpiresAt).IsEqualTo(deadline);
        }
    }

    [Test]
    public async Task WhepIceUpdatesRequireAnEstablishedSessionAndUseTheRestartTag()
    {
        var uri = new Uri("https://media.example/session");
        var fragment = "a=ice-ufrag:updated\r\na=ice-pwd:abcdefghijklmnopqrstuv\r\n"u8.ToArray();
        var offer = new MediaWhepOfferResponse(uri, "v=0\r\n"u8.ToArray(),
            new DateTimeOffset(2026, 11, 27, 15, 0, 0, TimeSpan.Zero), null);
        await Assert.That(() => MediaWhepSignaling.CreateIceRestartRequest(offer, fragment)).Throws<ArgumentException>();
        using var acknowledgment = new HttpResponseMessage(HttpStatusCode.NoContent);
        var session = MediaWhepSignaling.CompleteCounterOffer(offer, acknowledgment, default);
        await Assert.That(session.CounterOfferExpiresAt).IsNull();
        using var restart = MediaWhepSignaling.CreateIceRestartRequest(session, fragment);
        await Assert.That(restart.Headers.IfMatch.Single().Tag).IsEqualTo("*");

        using var response = new HttpResponseMessage(HttpStatusCode.OK);
        response.Content.Headers.ContentType = new("application/trickle-ice-sdpfrag");
        response.Headers.ETag = new("\"ice-2\"");
        var (updated, answer) = MediaWhepSignaling.ReadIceRestartResponse(session, response, fragment);
        using var trickle = MediaWhepSignaling.CreateTrickleIceRequest(updated, answer);
        await Assert.That(trickle.RequestUri).IsEqualTo(uri);
        await Assert.That(trickle.Headers.IfMatch.Single().Tag).IsEqualTo("\"ice-2\"");
        MediaWhepSignaling.ValidateTrickleIceResponse(acknowledgment, default);
        using var delete = MediaWhepSignaling.CreateTerminationRequest(updated);
        await Assert.That(delete.Method).IsEqualTo(HttpMethod.Delete);
        await Assert.That(delete.RequestUri).IsEqualTo(uri);
        await Assert.That(delete.Headers.IfMatch).IsEmpty();
    }

    [Test]
    public async Task WhepConsumerPostsAnOfferAndChecksCounterOfferExpiry()
    {
        var endpoint = EndpointDefinition.MaterializeMedia(Endpoint("WebRTC", "consumer", """
            {"signaling":"WHEP/draft-ietf-wish-whep-03","endpoints":[{"uri":"https://media.example/play"}]}
            """));
        using var offer = MediaWhepSignaling.CreateOfferRequest(endpoint, 0, "v=0\r\n"u8.ToArray());
        await Assert.That(offer.Method).IsEqualTo(HttpMethod.Post);
        await Assert.That(offer.Content!.Headers.ContentType!.MediaType).IsEqualTo("application/sdp");
        var now = new DateTimeOffset(2026, 11, 27, 15, 0, 0, TimeSpan.Zero);
        var deadline = now.AddSeconds(15);
        using var rejected = new HttpResponseMessage(HttpStatusCode.NotAcceptable);
        rejected.Headers.Location = new Uri("/sessions/42", UriKind.Relative);
        rejected.Content.Headers.ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.Parse(
            "application/sdp; valid-until=\"" + deadline.ToString("r", System.Globalization.CultureInfo.InvariantCulture) + "\"");
        var selection = MediaWhepSignaling.ReadOfferResponse(offer.RequestUri!, rejected, "v=0\r\n"u8.ToArray(), now);
        await Assert.That(selection.CounterOfferExpiresAt).IsEqualTo(deadline);
        using var answer = MediaWhepSignaling.CreateCounterOfferAnswerRequest(selection, "v=0\r\n"u8.ToArray(), now);
        await Assert.That(answer.Method).IsEqualTo(HttpMethod.Patch);
        await Assert.That(answer.RequestUri!.AbsoluteUri).IsEqualTo("https://media.example/sessions/42");
        await Assert.That(answer.Headers.IfMatch.Count).IsEqualTo(0);
        await Assert.That(answer.Content!.Headers.ContentType!.MediaType).IsEqualTo("application/sdp");
        await Assert.That(() => MediaWhepSignaling.CreateCounterOfferAnswerRequest(selection, "v=0\r\n"u8.ToArray(), deadline))
            .Throws<InvalidOperationException>();
        using var ack = new HttpResponseMessage(HttpStatusCode.NoContent);
        MediaWhepSignaling.ValidateCounterOfferAnswerResponse(ack, default);
    }

    [Test]
    [Arguments(HttpStatusCode.Created, false, 0)]
    [Arguments(HttpStatusCode.NotAcceptable, false, 30)]
    [Arguments(HttpStatusCode.NotAcceptable, true, 35)]
    public async Task WhepDistinguishesAnAnswerFromTheCounterOfferDefaultWindow(HttpStatusCode status, bool hasDate, int offset)
    {
        var start = new DateTimeOffset(2026, 11, 27, 15, 0, 0, TimeSpan.Zero);
        using var response = new HttpResponseMessage(status);
        response.Headers.Location = new Uri("/session", UriKind.Relative);
        response.Content.Headers.ContentType = new("application/sdp");
        if (hasDate) { response.Headers.Date = start.AddSeconds(5); }
        var result = MediaWhepSignaling.ReadOfferResponse(new("https://media.example/play"), response, "v=0"u8.ToArray(), start);
        if (offset == 0)
        {
            await Assert.That(result.CounterOfferExpiresAt).IsNull();
            await Assert.That(() => MediaWhepSignaling.CreateCounterOfferAnswerRequest(result, "v=0"u8.ToArray(), start))
                .Throws<ArgumentException>();
        }
        else
        {
            await Assert.That(result.CounterOfferExpiresAt).IsEqualTo(start.AddSeconds(offset));
        }
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, true)]
    public async Task WhepRejectsAmbiguousDateOnlyWhenItDeterminesTheCounterOfferDeadline(
        bool explicitDeadline, bool duplicateDate)
    {
        var start = new DateTimeOffset(2026, 11, 27, 15, 0, 0, TimeSpan.Zero);
        var deadline = start.AddSeconds(20);
        using var response = new HttpResponseMessage(HttpStatusCode.NotAcceptable);
        response.Headers.Location = new Uri("/session", UriKind.Relative);
        response.Content.Headers.ContentType = new("application/sdp");
        if (explicitDeadline)
        {
            response.Content.Headers.ContentType.Parameters.Add(new("valid-until", $"\"{deadline:R}\""));
        }
        string[] dates = duplicateDate ? [start.ToString("R"), start.AddSeconds(5).ToString("R")] : ["not-an-http-date"];
        response.Headers.TryAddWithoutValidation("Date", dates);
        var uri = new Uri("https://media.example/play");
        var sdp = "v=0\r\n"u8.ToArray();
        if (explicitDeadline)
        {
            var result = MediaWhepSignaling.ReadOfferResponse(uri, response, sdp, start);
            await Assert.That(result.CounterOfferExpiresAt).IsEqualTo(deadline);
        }
        else
        {
            var failure = await Assert.That(() => MediaWhepSignaling.ReadOfferResponse(uri, response, sdp, start))
                .Throws<InvalidDataException>();
            await Assert.That(failure!.Message).Contains("one well-formed Date header");
        }
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(false, true)]
    public async Task WhipTrickleAcknowledgmentRejectsABodyOrReplacementTag(bool includesBody, bool includesTag)
    {
        using var response = new HttpResponseMessage(HttpStatusCode.NoContent);
        if (includesTag) { response.Headers.TryAddWithoutValidation("ETag", "invalid but still present"); }
        var body = includesBody ? "unexpected"u8.ToArray() : [];
        if (includesBody || includesTag)
        {
            await Assert.That(() => MediaWhipSignaling.ValidateTrickleIceResponse(response, body))
                .Throws<InvalidDataException>();
        }
        else
        {
            MediaWhipSignaling.ValidateTrickleIceResponse(response, body);
        }
        response.StatusCode = HttpStatusCode.PreconditionFailed;
        var failure = await Assert.That(() => MediaWhipSignaling.ValidateTrickleIceResponse(response, default))
            .Throws<HttpRequestException>();
        await Assert.That(failure!.StatusCode).IsEqualTo(HttpStatusCode.PreconditionFailed);
    }

    [Test]
    [Arguments(301)]
    [Arguments(302)]
    [Arguments(303)]
    public async Task RedirectedMediaOfferRequiresAPostPreservingStatus(int statusCode)
    {
        var uri = new Uri("https://media.example/entry");
        using var response = new HttpResponseMessage((HttpStatusCode)statusCode);
        response.Headers.Location = new Uri("/worker", UriKind.Relative);
        var error = await Assert.That(() => MediaWhipSignaling.CreateRedirectedOfferRequest(uri,
            response, "v=0\r\n"u8.ToArray(), _ => throw new InvalidOperationException("No valid redirect to authorize.")))
            .Throws<HttpRequestException>();
        await Assert.That(error!.StatusCode).IsEqualTo((HttpStatusCode)statusCode);
    }

    [Test]
    [Arguments(null, null)]
    [Arguments("http://media.example/worker", null)]
    [Arguments("https://user@media.example/worker", null)]
    [Arguments("/worker#part", null)]
    [Arguments("/entry", null)]
    [Arguments("/worker", "/other")]
    public async Task RedirectedMediaOfferRejectsAnInvalidLocationBeforeAuthorization(string? location, string? duplicate)
    {
        var uri = new Uri("https://media.example/entry");
        using var response = new HttpResponseMessage(HttpStatusCode.TemporaryRedirect);
        if (location is not null) { response.Headers.TryAddWithoutValidation("Location", location); }
        if (duplicate is not null) { response.Headers.TryAddWithoutValidation("Location", duplicate); }
        await Assert.That(() => MediaWhepSignaling.CreateRedirectedOfferRequest(uri, response, "v=0\r\n"u8.ToArray(),
            _ => throw new InvalidOperationException("No valid redirect to authorize."))).Throws<InvalidDataException>();
    }

    [Test]
    public async Task RedirectedMediaOfferAuthorizesTheResolvedDestinationBeforePreparingARequest()
    {
        var uri = new Uri("https://media.example/entry");
        var target = new Uri("https://worker.example/offers");
        var bytes = "v=0\r\n"u8.ToArray();
        using var response = new HttpResponseMessage(HttpStatusCode.PermanentRedirect);
        response.Headers.Location = target;
        Uri? deniedTarget = null;
        await Assert.That(() => MediaWhipSignaling.CreateRedirectedOfferRequest(uri, response, bytes, supplied =>
        {
            deniedTarget = supplied;
            return false;
        })).Throws<UnauthorizedAccessException>();
        await Assert.That(deniedTarget).IsEqualTo(target);

        using var request = MediaWhipSignaling.CreateRedirectedOfferRequest(uri, response, bytes, supplied => supplied == target);
        await Assert.That(request.RequestUri).IsEqualTo(target);
        await Assert.That(request.Method).IsEqualTo(HttpMethod.Post);
        await Assert.That(request.Content!.Headers.ContentType!.MediaType).IsEqualTo("application/sdp");
        await Assert.That((await request.Content.ReadAsByteArrayAsync()).SequenceEqual(bytes)).IsTrue();
    }

    [Test]
    public async Task WhipIceRequestsUseDifferentPreconditionsAndTeardownUsesNone()
    {
        var uri = new Uri("https://media.example/sessions/42");
        var original = new MediaWhipSession(uri, "v=0\r\n"u8.ToArray(), new("\"ice-1\""));
        const string restartFragment = "a=ice-ufrag:local\r\na=ice-pwd:abcdefghijklmnopqrstuv\r\n";
        var fragment = Encoding.ASCII.GetBytes(restartFragment);
        using var trickle = MediaWhipSignaling.CreateTrickleIceRequest(original, fragment);
        using var restart = MediaWhipSignaling.CreateIceRestartRequest(original, fragment);
        using var delete = MediaWhipSignaling.CreateTerminationRequest(original);
        fragment[0] = 0;
        await Assert.That(trickle.Method).IsEqualTo(HttpMethod.Patch);
        await Assert.That(restart.Method).IsEqualTo(HttpMethod.Patch);
        await Assert.That(trickle.Headers.IfMatch.Single().Tag).IsEqualTo("\"ice-1\"");
        await Assert.That(restart.Headers.IfMatch.Single().Tag).IsEqualTo("*");
        await Assert.That(trickle.Content!.Headers.ContentType!.MediaType).IsEqualTo("application/trickle-ice-sdpfrag");
        await Assert.That(await restart.Content!.ReadAsStringAsync()).IsEqualTo(restartFragment);
        await Assert.That(delete.Method).IsEqualTo(HttpMethod.Delete);
        await Assert.That(delete.RequestUri).IsEqualTo(uri);
        await Assert.That(delete.Headers.IfMatch.Count).IsEqualTo(0);
        await Assert.That(delete.Content).IsNull();
        await Assert.That(() => MediaWhipSignaling.CreateTrickleIceRequest(original with { EntityTag = null }, fragment))
            .Throws<ArgumentException>();
    }

    [Test]
    [Arguments("\"ice-2\"", true)]
    [Arguments("\"ice-1\"", false)]
    [Arguments("W/\"ice-2\"", false)]
    [Arguments(null, false)]
    public async Task WhipRestartRequiresANewStrongTagAndRetainsTheOriginalSessionUri(string? tag, bool accepted)
    {
        var original = new MediaWhipSession(new("https://media.example/sessions/42"), "v=0\r\n"u8.ToArray(), new("\"ice-1\""));
        const string restartFragment = "a=ice-ufrag:remote\r\na=ice-pwd:abcdefghijklmnopqrstuv\r\n";
        var fragment = Encoding.ASCII.GetBytes(restartFragment);
        using var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(fragment) };
        response.Content.Headers.ContentType = new("application/trickle-ice-sdpfrag");
        response.Headers.ETag = tag is null ? null : System.Net.Http.Headers.EntityTagHeaderValue.Parse(tag);
        if (!accepted)
        {
            await Assert.That(() => MediaWhipSignaling.ReadIceRestartResponse(original, response, fragment))
                .Throws<InvalidDataException>();
            return;
        }

        var (updated, answer) = MediaWhipSignaling.ReadIceRestartResponse(original, response, fragment);
        fragment[0] = 0;
        using var trickle = MediaWhipSignaling.CreateTrickleIceRequest(updated, answer);
        await Assert.That(trickle.RequestUri).IsEqualTo(original.SessionUri);
        await Assert.That(trickle.Headers.IfMatch.Single().Tag).IsEqualTo("\"ice-2\"");
        await Assert.That(updated.AnswerSdp).IsEqualTo(original.AnswerSdp);
        await Assert.That(answer.Span.SequenceEqual(Encoding.ASCII.GetBytes(restartFragment))).IsTrue();
    }

    [Test]
    [Arguments("m=video 9 UDP/TLS/RTP/SAVPF 103\r\na=mid:video\r\na=candidate:1 1 udp 2130706431 192.0.2.1 5004 typ host\r\na=end-of-candidates\r\n", true)]
    [Arguments("m=video 9 UDP/TLS/RTP/SAVPF 103\r\na=mid:video\r\na=candidate:a+/ 1 TCP 1518280447 peer.local 9 typ host tcptype active generation 0\r\n", true)]
    [Arguments("m=video 9 UDP/TLS/RTP/SAVPF 103\r\na=mid:video\r\na=candidate:1 1 udp 16777215 2001:db8::1 5004 typ relay raddr :: rport 9 network-id 2\r\n", true)]
    [Arguments("m=video 9 UDP/TLS/RTP/SAVPF 103\r\na=mid:video\r\na=candidate:1 1 udp 16777215 192.0.2.1 5004 typ srflx raddr 0.0.0.0\r\n", false)]
    [Arguments("m=video 9 UDP/TLS/RTP/SAVPF 103\r\na=mid:video\r\na=candidate:1 1 udp 16777215 192.0.2.1 5004 typ host raddr 0.0.0.0 rport 9\r\n", false)]
    [Arguments("m=video 9 UDP/TLS/RTP/SAVPF 103\r\na=mid:video\r\na=candidate:1 1 TCP 1518280447 peer.local 9 typ host generation 0\r\n", false)]
    [Arguments("m=video 9 UDP/TLS/RTP/SAVPF 103\r\na=mid:video\r\na=candidate:1 1 udp 16777215 192.0.2.1 5004 typ host network-id\r\n", false)]
    [Arguments("a=group:BUNDLE video audio\r\nm=video 9 UDP/TLS/RTP/SAVPF 103\r\na=mid:video\r\na=end-of-candidates\r\n", true)]
    [Arguments("a=group:BUNDLE audio video\r\nm=video 9 UDP/TLS/RTP/SAVPF 103\r\na=mid:video\r\n", false)]
    [Arguments("m=video 9 UDP/TLS/RTP/SAVPF 103\r\na=mid:video\r\nm=audio 9 UDP/TLS/RTP/SAVPF 111\r\na=mid:audio\r\n", false)]
    [Arguments("m=video 9 UDP/TLS/RTP/SAVPF 103\r\na=mid:video\r\na=candidate:1 257 udp 2130706431 192.0.2.1 5004 typ host\r\n", false)]
    [Arguments("m=video 9 UDP/TLS/RTP/SAVPF 103\r\na=mid:video\r\na=candidate:1 1 udp 2147483648 192.0.2.1 5004 typ host\r\n", false)]
    [Arguments("m=video 9 UDP/TLS/RTP/SAVPF 103\r\na=mid:video\r\na=candidate:1 1 udp 2130706431 192.0.2.1 5004 host\r\n", false)]
    [Arguments("a=end-of-candidates\r\n", true)]
    [Arguments("a=candidate:1 1 udp 2130706431 192.0.2.1 5004 typ host\r\n", false)]
    [Arguments("m=video 9 UDP/TLS/RTP/SAVPF 103\r\na=end-of-candidates\r\na=mid:video\r\n", false)]
    [Arguments("m=video 9 UDP/TLS/RTP/SAVPF 103\r\na=mid:video\r\nm=video 9 UDP/TLS/RTP/SAVPF 103\r\na=mid:video\r\n", false)]
    public async Task WhipIceUpdatesCheckCandidateFieldsAndMediaAssociation(string fields, bool accepted)
    {
        var session = new MediaWhipSession(new("https://media.example/session"), default, new("\"ice-1\""));
        var bytes = Encoding.ASCII.GetBytes("a=ice-ufrag:test\r\na=ice-pwd:abcdefghijklmnopqrstuv\r\n" + fields);
        using var response = new HttpResponseMessage(HttpStatusCode.OK);
        response.Content.Headers.ContentType = new("application/trickle-ice-sdpfrag");
        response.Headers.ETag = new("\"ice-2\"");
        if (!accepted)
        {
            await Assert.That(() => MediaWhipSignaling.CreateTrickleIceRequest(session, bytes)).Throws<InvalidDataException>();
            await Assert.That(() => MediaWhipSignaling.CreateIceRestartRequest(session, bytes)).Throws<InvalidDataException>();
            await Assert.That(() => MediaWhipSignaling.ReadIceRestartResponse(session, response, bytes)).Throws<InvalidDataException>();
            return;
        }
        using var trickle = MediaWhipSignaling.CreateTrickleIceRequest(session, bytes);
        using var restart = MediaWhipSignaling.CreateIceRestartRequest(session, bytes);
        var (_, answer) = MediaWhipSignaling.ReadIceRestartResponse(session, response, bytes);
        await Assert.That((await trickle.Content!.ReadAsByteArrayAsync()).SequenceEqual(bytes)).IsTrue();
        await Assert.That((await restart.Content!.ReadAsByteArrayAsync()).SequenceEqual(bytes)).IsTrue();
        await Assert.That(answer.Span.SequenceEqual(bytes)).IsTrue();
    }

    [Test]
    [Arguments("a=ice-lite\r\na=ice-options:ice2 trickle\r\na=ice-pacing:50\r\n", "a=ice-options:media\r\n", true)]
    [Arguments("a=ice-options:ice2 trickle\r\na=ice-pacing:50\r\n", "a=ice-options:media\r\n", false)]
    [Arguments("a=ice-lite\r\na=ice-options:ice2 trickle\r\na=ice-pacing:60\r\n", "a=ice-options:media\r\n", false)]
    [Arguments("a=ice-lite\r\na=ice-options:trickle\r\na=ice-pacing:50\r\n", "a=ice-options:media\r\n", false)]
    [Arguments("a=ice-lite\r\na=ice-options:ice2 trickle\r\na=ice-pacing:50\r\n", "", false)]
    public async Task WhipAndWhepRestartsPreserveSessionAndSelectedMediaIceOptions(
        string sessionFields, string mediaFields, bool accepted)
    {
        const string track = "m=video 9 UDP/TLS/RTP/SAVPF 103\r\na=mid:video\r\n";
        var retained = Encoding.ASCII.GetBytes("v=0\r\na=ice-lite\r\na=ice-options:trickle ice2\r\na=ice-pacing:50\r\n" +
            track + "a=ice-options:media\r\nm=audio 0 UDP/TLS/RTP/SAVPF 111\r\na=mid:audio\r\na=ice-options:other\r\n");
        var session = new MediaWhipSession(new("https://media.example/session"), retained, new("\"ice-1\""));
        var whepSession = new MediaWhepOfferResponse(session.SessionUri, session.AnswerSdp, null, session.EntityTag);
        var fragment = Encoding.ASCII.GetBytes(sessionFields + track + mediaFields +
            "a=ice-ufrag:test\r\na=ice-pwd:abcdefghijklmnopqrstuv\r\n");
        using var response = new HttpResponseMessage(HttpStatusCode.OK);
        response.Content.Headers.ContentType = new("application/trickle-ice-sdpfrag");
        response.Headers.ETag = new("\"ice-2\"");
        if (accepted)
        {
            using var whip = MediaWhipSignaling.CreateIceRestartRequest(session, fragment, retained);
            using var whep = MediaWhepSignaling.CreateIceRestartRequest(whepSession, fragment, retained);
            await Assert.That((await whip.Content!.ReadAsByteArrayAsync()).SequenceEqual(fragment)).IsTrue();
            await Assert.That((await whep.Content!.ReadAsByteArrayAsync()).SequenceEqual(fragment)).IsTrue();
            var (updated, answer) = MediaWhipSignaling.ReadIceRestartResponse(session, response, fragment);
            await Assert.That(updated.EntityTag?.Tag).IsEqualTo("\"ice-2\"");
            await Assert.That(answer.Span.SequenceEqual(fragment)).IsTrue();
        }
        else
        {
            await Assert.That(() => MediaWhipSignaling.CreateIceRestartRequest(session, fragment, retained))
                .Throws<InvalidDataException>();
            await Assert.That(() => MediaWhepSignaling.CreateIceRestartRequest(whepSession, fragment, retained))
                .Throws<InvalidDataException>();
            var failure = await Assert.That(() => MediaWhipSignaling.ReadIceRestartResponse(session, response, fragment))
                .Throws<InvalidDataException>();
            await Assert.That(failure!.Message).Contains("preserve the previous SDP");
        }
    }

    [Test]
    [Arguments(false, null, null)]
    [Arguments(true, null, "preserve the previous SDP")]
    [Arguments(false, "unknown", "name a media section in the previous SDP")]
    [Arguments(false, "audio", "name the BUNDLE transport")]
    [Arguments(false, "video", null)]
    public async Task WhipRestartMatchesTheRetainedMediaContext(bool scopedOptions, string? mid, string? error)
    {
        const string track = "m=video 9 UDP/TLS/RTP/SAVPF 103\r\na=mid:video\r\n";
        const string sibling = "m=audio 0 UDP/TLS/RTP/SAVPF 111\r\na=mid:audio\r\n";
        var retained = Encoding.ASCII.GetBytes("v=0\r\na=group:BUNDLE video audio\r\n" + track +
            (scopedOptions ? "a=ice-options:trickle\r\n" : "") + sibling + "a=bundle-only\r\n");
        var session = new MediaWhipSession(new("https://media.example/session"), retained, new("\"ice-1\""));
        var media = mid switch
        {
            null => "",
            "audio" => sibling,
            _ => track.Replace("mid:video", "mid:" + mid, StringComparison.Ordinal)
        };
        var fragment = Encoding.ASCII.GetBytes(media + "a=ice-ufrag:test\r\na=ice-pwd:abcdefghijklmnopqrstuv\r\n");
        using var response = new HttpResponseMessage(HttpStatusCode.OK);
        response.Content.Headers.ContentType = new("application/trickle-ice-sdpfrag");
        response.Headers.ETag = new("\"ice-2\"");
        if (error is null)
        {
            var (updated, _) = MediaWhipSignaling.ReadIceRestartResponse(session, response, fragment);
            await Assert.That(updated.EntityTag?.Tag).IsEqualTo("\"ice-2\"");
        }
        else
        {
            var failure = await Assert.That(() => MediaWhipSignaling.ReadIceRestartResponse(session, response, fragment))
                .Throws<InvalidDataException>();
            await Assert.That(failure!.Message).Contains(error);
        }
    }

    [Test]
    [Arguments("second", 'c', false)]
    [Arguments("third", 'b', false)]
    [Arguments("third", 'c', true)]
    public async Task WhipAndWhepRestartsCompareBothCredentialsAgainstTheCurrentGeneration(
        string nextUsername, char nextPassword, bool accepted)
    {
        var uri = new Uri("https://media.example/session");
        var originalSdp = Credentials("first", 'a');
        var firstRestart = Credentials("second", 'b');
        var next = Credentials(nextUsername, nextPassword);
        var whip = new MediaWhipSession(uri, originalSdp, new("\"one\""));
        var whep = new MediaWhepOfferResponse(uri, originalSdp, null, new("\"one\""));
        await Assert.That(() => MediaWhipSignaling.CreateIceRestartRequest(whip, originalSdp, originalSdp))
            .Throws<InvalidDataException>();
        using var firstResponse = Response("\"two\"");
        var (updatedWhip, _) = MediaWhipSignaling.ReadIceRestartResponse(whip, firstResponse, firstRestart);
        var (updatedWhep, _) = MediaWhepSignaling.ReadIceRestartResponse(whep, firstResponse, firstRestart);
        using var nextResponse = Response("\"three\"");
        if (accepted)
        {
            await Assert.That(MediaWhipSignaling.ReadIceRestartResponse(updatedWhip, nextResponse, next).Session.EntityTag?.Tag)
                .IsEqualTo("\"three\"");
            await Assert.That(MediaWhepSignaling.ReadIceRestartResponse(updatedWhep, nextResponse, next).Session.EntityTag?.Tag)
                .IsEqualTo("\"three\"");
        }
        else
        {
            await Assert.That(() => MediaWhipSignaling.ReadIceRestartResponse(updatedWhip, nextResponse, next))
                .Throws<InvalidDataException>();
            await Assert.That(() => MediaWhepSignaling.ReadIceRestartResponse(updatedWhep, nextResponse, next))
                .Throws<InvalidDataException>();
        }

        static byte[] Credentials(string username, char password) =>
            Encoding.ASCII.GetBytes($"a=ice-ufrag:{username}\r\na=ice-pwd:{new string(password, 22)}\r\n");

        static HttpResponseMessage Response(string tag)
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK);
            response.Content.Headers.ContentType = new("application/trickle-ice-sdpfrag");
            response.Headers.ETag = new(tag);
            return response;
        }
    }

    [Test]
    [Arguments(32, true, true)]
    [Arguments(33, false, true)]
    [Arguments(256, false, true)]
    [Arguments(257, false, false)]
    public async Task WhipIceUpdatesDistinguishOutboundAndInboundUsernameLimits(int length, bool canSend, bool canRead)
    {
        var session = new MediaWhipSession(new("https://media.example/session"), default, new("\"ice-1\""));
        var bytes = Encoding.ASCII.GetBytes($"a=ice-ufrag:{new string('a', length)}\r\na=ice-pwd:abcdefghijklmnopqrstuv\r\n");
        using var response = new HttpResponseMessage(HttpStatusCode.OK);
        response.Content.Headers.ContentType = new("application/trickle-ice-sdpfrag");
        response.Headers.ETag = new("\"ice-2\"");
        if (canSend)
        {
            using var trickle = MediaWhipSignaling.CreateTrickleIceRequest(session, bytes);
            using var restart = MediaWhipSignaling.CreateIceRestartRequest(session, bytes);
            await Assert.That((await trickle.Content!.ReadAsByteArrayAsync()).SequenceEqual(bytes)).IsTrue();
            await Assert.That((await restart.Content!.ReadAsByteArrayAsync()).SequenceEqual(bytes)).IsTrue();
        }
        else
        {
            await Assert.That(() => MediaWhipSignaling.CreateTrickleIceRequest(session, bytes)).Throws<InvalidDataException>();
            await Assert.That(() => MediaWhipSignaling.CreateIceRestartRequest(session, bytes)).Throws<InvalidDataException>();
        }
        if (canRead)
        {
            var (_, answer) = MediaWhipSignaling.ReadIceRestartResponse(session, response, bytes);
            await Assert.That(answer.Span.SequenceEqual(bytes)).IsTrue();
        }
        else
        {
            await Assert.That(() => MediaWhipSignaling.ReadIceRestartResponse(session, response, bytes)).Throws<InvalidDataException>();
        }
    }

    [Test]
    [Arguments("a=ice-ufrag:test\n", false)]
    [Arguments("a=ice-ufrag:abc\n" + "a=ice-pwd:abcdefghijklmnopqrstuv\n", false)]
    [Arguments("a=ice-ufrag:test\n" + "m=video 9 UDP/TLS/RTP/SAVPF 103\n" + "a=ice-pwd:abcdefghijklmnopqrstuv\n", false)]
    [Arguments("a=ice-ufrag:test\n" + "a=ice-ufrag:also\n" + "a=ice-pwd:abcdefghijklmnopqrstuv\n", false)]
    [Arguments("m=video 9 UDP/TLS/RTP/SAVPF 103\na=mid:video\n" + "a=ice-ufrag:ab+/\n" + "a=ice-pwd:abcdefghijklmnopqrstuv\n", true)]
    [Arguments("a=ice-ufrag:test\n" + "a=ice-pwd:abcdefghijklmnopqrstuv\n" + "m=video 9 UDP/TLS/RTP/SAVPF 103\na=mid:video\n", true)]
    [Arguments("a=ice-ufrag:test\n" + "a=ice-pwd:abcdefghijklmnopqrstuv\n" + "m=video 9 UDP/TLS/RTP/SAVPF 103\n", false)]
    public async Task WhipRestartChecksCredentialPairBeforeSendingOrAcceptingIt(string fragment, bool accepted)
    {
        var session = new MediaWhipSession(new("https://media.example/session"), default, new("\"ice-1\""));
        var bytes = Encoding.ASCII.GetBytes(fragment);
        using var response = new HttpResponseMessage(HttpStatusCode.OK);
        response.Content.Headers.ContentType = new("application/trickle-ice-sdpfrag");
        response.Headers.ETag = new("\"ice-2\"");
        if (!accepted)
        {
            await Assert.That(() => MediaWhipSignaling.CreateIceRestartRequest(session, bytes)).Throws<InvalidDataException>();
            await Assert.That(() => MediaWhipSignaling.ReadIceRestartResponse(session, response, bytes)).Throws<InvalidDataException>();
            return;
        }
        using var request = MediaWhipSignaling.CreateIceRestartRequest(session, bytes);
        await Assert.That(await request.Content!.ReadAsStringAsync()).IsEqualTo(fragment);
        var (_, answer) = MediaWhipSignaling.ReadIceRestartResponse(session, response, bytes);
        await Assert.That(answer.Span.SequenceEqual(bytes)).IsTrue();
    }

    [Test]
    public async Task WhipSignalingLimitsBodiesBeforeOwningTheirBytes()
    {
        const int limit = 65_536;
        var endpoint = EndpointDefinition.MaterializeMedia(Endpoint("WebRTC", "producer",
            """{"signaling":"WHIP/RFC9725","endpoints":[{"uri":"https://media.example/ingest"}]}"""));
        var oversized = new byte[limit + 1];
        var boundary = oversized.AsMemory(0, limit);
        var uri = new Uri("https://media.example/ingest");
        var session = new MediaWhipSession(new("https://media.example/session"), boundary, new("\"ice-1\""));
        using var creation = new HttpResponseMessage(HttpStatusCode.Created);
        creation.Content.Headers.ContentType = new("application/sdp");
        creation.Headers.Location = session.SessionUri;
        using var restart = new HttpResponseMessage(HttpStatusCode.OK);
        restart.Content.Headers.ContentType = new("application/trickle-ice-sdpfrag");
        restart.Headers.ETag = new("\"ice-2\"");

        using var valid = MediaWhipSignaling.CreateOfferRequest(endpoint, 0, boundary);
        await Assert.That((await valid.Content!.ReadAsByteArrayAsync()).Length).IsEqualTo(limit);
        await Assert.That(MediaWhipSignaling.ReadCreatedSession(uri, creation, boundary).AnswerSdp.Length).IsEqualTo(limit);
        await Assert.That(() => MediaWhipSignaling.CreateOfferRequest(endpoint, 0, oversized)).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => MediaWhipSignaling.CreateIceRestartRequest(session, oversized)).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => MediaWhipSignaling.ReadCreatedSession(uri, creation, oversized)).Throws<InvalidDataException>();
        await Assert.That(() => MediaWhipSignaling.ReadIceRestartResponse(session, restart, oversized)).Throws<InvalidDataException>();
    }

    [Test]
    public async Task MediaSessionDiagnosticsDoNotDiscloseSessionLocations()
    {
        var location = new Uri("https://signal.example/private-session");
        var whip = new MediaWhipSession(location, "v=0\r\n"u8.ToArray(), null);
        var whep = new MediaWhepOfferResponse(location, whip.AnswerSdp, null, null);
        await Assert.That(whip.ToString()).DoesNotContain("private-session");
        await Assert.That(whep.ToString()).DoesNotContain("private-session");
        using var whipDelete = MediaWhipSignaling.CreateTerminationRequest(whip);
        using var whepDelete = MediaWhepSignaling.CreateTerminationRequest(whep);
        await Assert.That(whipDelete.RequestUri).IsEqualTo(location);
        await Assert.That(whepDelete.RequestUri).IsEqualTo(location);
    }

    [Test]
    public async Task WhipOfferUsesTheSelectedHttpsAddressAndOwnsTheSdpBytes()
    {
        var endpoint = EndpointDefinition.MaterializeMedia(Endpoint("WebRTC", "producer",
            """{"signaling":"WHIP/RFC9725","endpoints":[{"uri":"https://one.example/ingest"},{"uri":"https://two.example/ingest"}]}"""));
        var offer = "v=0\r\n"u8.ToArray();
        using var request = MediaWhipSignaling.CreateOfferRequest(endpoint, 1, offer);
        offer[0] = 0;
        await Assert.That(request.Method).IsEqualTo(HttpMethod.Post);
        await Assert.That(request.RequestUri!.AbsoluteUri).IsEqualTo("https://two.example/ingest");
        await Assert.That(request.Content!.Headers.ContentType!.MediaType).IsEqualTo("application/sdp");
        await Assert.That(await request.Content.ReadAsStringAsync()).IsEqualTo("v=0\r\n");
    }

    [Test]
    [Arguments(HttpStatusCode.Created, "application/sdp", "../sessions/42", null)]
    [Arguments(HttpStatusCode.OK, "application/sdp", "../sessions/42", "status")]
    [Arguments(HttpStatusCode.Created, "text/plain", "../sessions/42", "answer")]
    [Arguments(HttpStatusCode.Created, "application/sdp", "", "Location")]
    [Arguments(HttpStatusCode.Created, "application/sdp", "http://media.example/session", "Location")]
    [Arguments(HttpStatusCode.Created, "application/sdp", "https://@media.example/session", "Location")]
    [Arguments(HttpStatusCode.Created, "application/sdp", "//192.0.2/session", "Location")]
    [Arguments(HttpStatusCode.Created, "application/sdp", "https://[fe80::1%25sample]/session", "Location")]
    [Arguments(HttpStatusCode.Created, "application/sdp", "../sessions/42#", "Location")]
    [Arguments(HttpStatusCode.Created, "application/sdp", "../sessions/42|../sessions/43", "Location")]
    public async Task WhipCreationReadsOnlyAValidSessionLocationAndSdpAnswer(HttpStatusCode status, string mediaType,
        string location, string? error)
    {
        var answer = "v=0\r\n"u8.ToArray();
        using var response = new HttpResponseMessage(status) { Content = new ByteArrayContent(answer) };
        response.Content.Headers.ContentType = new(mediaType);
        if (location.Length != 0) { response.Headers.TryAddWithoutValidation("Location", location.Split('|')); }
        response.Headers.ETag = new("\"ice-1\"");
        var effective = new Uri("https://media.example/redirected/ingest");
        MediaWhipSession Read() => MediaWhipSignaling.ReadCreatedSession(effective, response, answer);
        if (error == "status")
        {
            var failure = await Assert.That(() => Read()).Throws<HttpRequestException>();
            await Assert.That(failure!.StatusCode).IsEqualTo(status);
        }
        else if (error is not null)
        {
            var failure = await Assert.That(() => Read()).Throws<InvalidDataException>();
            await Assert.That(failure!.Message).Contains(error);
        }
        else
        {
            var session = Read();
            answer[0] = 0;
            await Assert.That(session.SessionUri.AbsoluteUri).IsEqualTo("https://media.example/sessions/42");
            await Assert.That(session.EntityTag!.Tag).IsEqualTo("\"ice-1\"");
            await Assert.That(session.AnswerSdp.Span.SequenceEqual("v=0\r\n"u8)).IsTrue();
        }
    }

    [Test]
    [Arguments("; profile=\"a;b\"", null, null, true)]
    [Arguments("; profile=one; PROFILE=two", null, null, false)]
    [Arguments("; profile", null, null, false)]
    [Arguments("", "bytes 0-19/20", null, false)]
    [Arguments("", null, "gzip", false)]
    [Arguments("", null, "identity", true)]
    public async Task WhipReadsOnlyCompleteUnambiguousSdpRepresentations(
        string mediaParameters, string? contentRange, string? contentEncoding, bool accepted)
    {
        var uri = new Uri("https://media.example/ingest");
        var body = "a=ice-ufrag:test\r\na=ice-pwd:abcdefghijklmnopqrstuv\r\n"u8.ToArray();
        using var created = Response(HttpStatusCode.Created, "application/sdp");
        created.Headers.Location = new Uri("/session", UriKind.Relative);
        using var restart = Response(HttpStatusCode.OK, "application/trickle-ice-sdpfrag");
        restart.Headers.ETag = new("\"two\"");
        var session = new MediaWhipSession(uri, default, new("\"one\""));
        if (accepted)
        {
            await Assert.That(MediaWhipSignaling.ReadCreatedSession(uri, created, body).SessionUri.AbsolutePath).IsEqualTo("/session");
            await Assert.That(MediaWhipSignaling.ReadIceRestartResponse(session, restart, body).Session.EntityTag?.Tag)
                .IsEqualTo("\"two\"");
        }
        else
        {
            await Assert.That(() => MediaWhipSignaling.ReadCreatedSession(uri, created, body)).Throws<InvalidDataException>();
            await Assert.That(() => MediaWhipSignaling.ReadIceRestartResponse(session, restart, body)).Throws<InvalidDataException>();
        }

        HttpResponseMessage Response(HttpStatusCode status, string type)
        {
            var response = new HttpResponseMessage(status);
            response.Content.Headers.TryAddWithoutValidation("Content-Type", type + mediaParameters);
            if (contentRange is not null) { response.Content.Headers.TryAddWithoutValidation("Content-Range", contentRange); }
            if (contentEncoding is not null) { response.Content.Headers.TryAddWithoutValidation("Content-Encoding", contentEncoding); }
            return response;
        }
    }

    [Test]
    [Arguments("HTTP")]
    public async Task HttpMediaSelectorsAcceptConsumerHttpAndHttpsAddresses(string protocol)
    {
        foreach (var address in new[] { "http://media.example.test/live", "https://media.example.test/live" })
        {
            var input = Endpoint(protocol, "consumer",
                $$$"""{"method":"GET","endpoints":[{"uri":"{{{address}}}"}]}""");
            await Assert.That(() => RegistryDomainRules.ValidateMediaEndpointMetadata(input.RootElement)).ThrowsNothing();
            var result = EndpointDefinition.MaterializeMedia(input);
            await Assert.That(result.Protocol).IsEqualTo(protocol);
            await Assert.That(result.Authored.RootElement.GetProperty("protocol").GetString()).IsEqualTo(protocol);
            await Assert.That(result.Resolved.RootElement.GetProperty("protocol").GetString()).IsEqualTo(protocol);
            await Assert.That(result.GetProtocolOption("endpoints")[0].GetProperty("uri").GetString()).IsEqualTo(address);
            await Assert.That(result.GetProtocolOption("method").GetString()).IsEqualTo("GET");
            await Assert.That(result.GetProtocolOption("streamformat").ValueKind).IsEqualTo(JsonValueKind.Undefined);
            await Assert.That(result.GetProtocolOption("videocodec").ValueKind).IsEqualTo(JsonValueKind.Undefined);
            await Assert.That(result.GetProtocolOption("audiocodec").ValueKind).IsEqualTo(JsonValueKind.Undefined);
            await Assert.That(result.Messages).IsEmpty();
            await Assert.That(result.DeferredChecks.Any(check => check.Code == "protocol_contract")).IsFalse();
            await Assert.That(result.DeferredChecks.Any(check =>
                check.Code == "media_session_setup" && check.Path == "/protocol")).IsTrue();
        }
    }

    [Test]
    [Arguments("HTTP")]
    public async Task HttpMediaSelectorsRejectProducerUsageWithoutRestrictingMessageEndpoints(string protocol)
    {
        var input = Endpoint(protocol, "producer", """{"endpoints":[{"uri":"https://media.example.test/live"}]}""");
        await Rejects(input, "/usage");
        await RejectsCanonicalMediaMetadata(input, "/usage");
        // HTTP producer usage remains valid for a Message Endpoint; Media is an explicit opt-in.
        var messaging = EndpointDefinition.Materialize(input);
        await Assert.That(messaging.Protocol).IsEqualTo(protocol);
        await Assert.That(messaging.Resolved.RootElement.GetProperty("usage")[0].GetString()).IsEqualTo("producer");
        await Assert.That(messaging.GetProtocolOption("endpoints")[0].GetProperty("uri").GetString())
            .IsEqualTo("https://media.example.test/live");
    }

    [Test]
    [Arguments("HTTP")]
    public async Task HttpMediaSelectorsRejectNonHttpAddressSchemes(string protocol)
    {
        foreach (var address in new[] { "ftp://media.example.test/live", "srt://media.example.test:9000" })
        {
            await Rejects(Endpoint(protocol, "consumer",
                $$$"""{"endpoints":[{"uri":"{{{address}}}"}]}"""),
                "/protocoloptions/endpoints/0/uri", "invalid_endpoint_address");
        }
    }

    [Test]
    [Arguments("HTTP/1.1")]
    [Arguments("HTTP/2")]
    [Arguments("hTtP/2")]
    [Arguments("HTTP/3")]
    public async Task VersionedCustomSelectorsAreNotImplicitlyMediaHttp(string protocol)
    {
        var input = Endpoint(protocol, "consumer", """{"endpoints":[{"uri":"https://media.example.test/live"}]}""");
        await Rejects(input, "/protocol");
        await RejectsCanonicalMediaMetadata(input, "/protocol");
    }

    [Test]
    [Arguments("sRt", "SRT")]
    [Arguments("webrtc", "WebRTC")]
    [Arguments("rtsp/1.0", "RTSP/1.0")]
    [Arguments("rTsP/2.0", "RTSP/2.0")]
    [Arguments("rtp/2", "RTP/2")]
    [Arguments("mpegts-udp", "MPEGTS-UDP")]
    [Arguments("rtmp/1.0", "RTMP/1.0")]
    [Arguments("hls", "HLS")]
    [Arguments("DaSh", "DASH")]
    [Arguments("rist-simple/2020", "RIST-Simple/2020")]
    [Arguments("rIsT-mAiN/2024", "RIST-Main/2024")]
    public async Task MediaProtocolSelectorsAreCaseInsensitiveWithoutRewritingMetadata(string authored, string canonical)
    {
        var source = JsonNode.Parse(ValidEndpoint(canonical, "consumer").RootElement.GetRawText())!.AsObject();
        source["protocol"] = authored;
        var input = RegistryJson.Parse(source.ToJsonString());
        var model = BuiltInRegistryModels.Compile(RegistryModelKind.Media);
        var validated = RegistryMetadataValidator.Validate(input, model.Groups["endpoints"].Attributes,
            new() { Mode = RegistryMetadataMode.ClientInput, Model = model });
        await Assert.That(validated.Metadata.RootElement.GetProperty("protocol").GetString()).IsEqualTo(authored);
        await Assert.That(() => RegistryDomainRules.ValidateEndpointMetadata(input.RootElement)).ThrowsNothing();
        await Assert.That(() => RegistryDomainRules.ValidateMediaEndpointMetadata(input.RootElement)).ThrowsNothing();

        foreach (var result in new[] { EndpointDefinition.Materialize(input), EndpointDefinition.MaterializeMedia(input) })
        {
            await Assert.That(result.Protocol).IsEqualTo(canonical);
            await Assert.That(result.Authored.RootElement.GetProperty("protocol").GetString()).IsEqualTo(authored);
            await Assert.That(result.Resolved.RootElement.GetProperty("protocol").GetString()).IsEqualTo(authored);
            await Assert.That(result.DeferredChecks.Any(check => check.Code == "protocol_contract")).IsFalse();
            await Assert.That(result.DeferredChecks.Any(check => check.Code == "media_session_setup")).IsTrue();
        }
    }

    [Test]
    [Arguments("srt", "SRT", "mpegts", "H264", "AAC")]
    [Arguments("webrtc", "WebRTC", "srtp", "H264", "Opus")]
    [Arguments("rist-simple/2020", "RIST-Simple/2020", "rtp-mpegts", "H264", "AAC")]
    public async Task MediaProtocolCaseVariantsUseCanonicalProducerDefaults(
        string authored, string canonical, string streamFormat, string videoCodec, string audioCodec)
    {
        var source = JsonNode.Parse(ValidEndpoint(canonical, "producer").RootElement.GetRawText())!.AsObject();
        source["protocol"] = authored;
        var result = EndpointDefinition.MaterializeMedia(RegistryJson.Parse(source.ToJsonString()));
        await Assert.That(result.Protocol).IsEqualTo(canonical);
        await Assert.That(result.Authored.RootElement.GetProperty("protocol").GetString()).IsEqualTo(authored);
        await Assert.That(result.GetProtocolOption("streamformat").GetString()).IsEqualTo(streamFormat);
        await Assert.That(result.GetProtocolOption("videocodec").GetString()).IsEqualTo(videoCodec);
        await Assert.That(result.GetProtocolOption("audiocodec").GetString()).IsEqualTo(audioCodec);
    }

    [Test]
    [Arguments("hls", "producer", "{}", "/usage")]
    [Arguments("dash", "producer", "{}", "/usage")]
    [Arguments("srt", "producer", """{"videocodec":"AAC"}""", "/protocoloptions/videocodec")]
    [Arguments("srt", "producer", """{"streamformat":"flv"}""", "/protocoloptions/streamformat")]
    [Arguments("srt", "consumer", """{"videocodec":"H264"}""", "/protocoloptions/videocodec")]
    public async Task MediaProtocolCaseVariantsCannotBypassDirectionOrCodecRules(
        string protocol, string usage, string options, string path)
    {
        var input = Endpoint(protocol, usage, options);
        await Rejects(input, path);
        await RejectsCanonicalMediaMetadata(input, path);
        var authored = await Assert.That(() => RegistryDomainRules.ValidateEndpointMetadata(input.RootElement))
            .Throws<RegistryException>() ?? throw new InvalidOperationException("The invalid authored Endpoint was accepted.");
        await Assert.That(authored.Diagnostic.Code).IsEqualTo("invalid_attribute");
        await Assert.That(authored.Diagnostic.Path).IsEqualTo(path);
        var materialized = await Assert.That(() => EndpointDefinition.Materialize(input)).Throws<RegistryException>()
            ?? throw new InvalidOperationException("The invalid Endpoint was materialized.");
        await Assert.That(materialized.Diagnostic.Code).IsEqualTo("invalid_attribute");
        await Assert.That(materialized.Diagnostic.Path).IsEqualTo(path);
    }

    [Test]
    [Arguments("hls", "/usage")]
    [Arguments("dash", "/usage")]
    [Arguments("webrtc", "/protocoloptions/signaling")]
    [Arguments("rtmp/1.0", "/protocoloptions/application")]
    [Arguments("rtp/2", "/protocoloptions/sessiondescription")]
    public async Task MissingProtocolOptionsDoNotBypassMediaSelectorRules(string protocol, string path)
    {
        var input = RegistryJson.Parse($$"""{"usage":["producer"],"protocol":"{{protocol}}"}""");
        await Rejects(input, path);
        await RejectsCanonicalMediaMetadata(input, path);
        var authored = await Assert.That(() => RegistryDomainRules.ValidateEndpointMetadata(input.RootElement))
            .Throws<RegistryException>() ?? throw new InvalidOperationException("The invalid authored Endpoint was accepted.");
        await Assert.That(authored.Diagnostic.Code).IsEqualTo("invalid_attribute");
        await Assert.That(authored.Diagnostic.Path).IsEqualTo(path);
        var materialized = await Assert.That(() => EndpointDefinition.Materialize(input)).Throws<RegistryException>()
            ?? throw new InvalidOperationException("The invalid Endpoint was materialized.");
        await Assert.That(materialized.Diagnostic.Code).IsEqualTo("invalid_attribute");
        await Assert.That(materialized.Diagnostic.Path).IsEqualTo(path);
    }

    [Test]
    public async Task MissingProtocolOptionsRetainMediaProducerDefaultsAndAuthoredMetadata()
    {
        var input = RegistryJson.Parse("""{"usage":["producer"],"protocol":"srt"}""");
        await Assert.That(() => RegistryDomainRules.ValidateEndpointMetadata(input.RootElement)).ThrowsNothing();
        await Assert.That(() => RegistryDomainRules.ValidateMediaEndpointMetadata(input.RootElement)).ThrowsNothing();
        foreach (var result in new[] { EndpointDefinition.Materialize(input), EndpointDefinition.MaterializeMedia(input) })
        {
            await Assert.That(result.Protocol).IsEqualTo("SRT");
            await Assert.That(result.Authored.RootElement.TryGetProperty("protocoloptions", out _)).IsFalse();
            await Assert.That(result.Resolved.RootElement.TryGetProperty("protocoloptions", out _)).IsFalse();
            await Assert.That(result.GetProtocolOption("streamformat").GetString()).IsEqualTo("mpegts");
            await Assert.That(result.GetProtocolOption("videocodec").GetString()).IsEqualTo("H264");
            await Assert.That(result.GetProtocolOption("audiocodec").GetString()).IsEqualTo("AAC");
        }
    }

    [Test]
    [Arguments("srt", "http://media.example.test:9000")]
    [Arguments("hls", "srt://media.example.test:9000")]
    [Arguments("rtsp/2.0", "udp://media.example.test:5004")]
    public async Task MediaProtocolCaseVariantsEnforceNativeAddressSchemes(string protocol, string address)
    {
        var input = Endpoint(protocol, "consumer",
            $$$"""{"endpoints":[{"uri":"{{{address}}}"}]}""");
        await RejectsCanonicalMediaMetadata(input, "/protocoloptions/endpoints/0/uri");
        var authored = await Assert.That(() => RegistryDomainRules.ValidateEndpointMetadata(input.RootElement))
            .Throws<RegistryException>();
        await Assert.That(authored!.Diagnostic.Path).IsEqualTo("/protocoloptions/endpoints/0/uri");
        foreach (var materialize in new Func<EndpointDefinition>[]
        {
            () => EndpointDefinition.Materialize(input),
            () => EndpointDefinition.MaterializeMedia(input)
        })
        {
            var failure = await Assert.That(materialize).Throws<RegistryException>()
                ?? throw new InvalidOperationException("The mismatched media address was accepted.");
            await Assert.That(failure.Diagnostic.Code).IsEqualTo("invalid_endpoint_address");
            await Assert.That(failure.Diagnostic.Path).IsEqualTo("/protocoloptions/endpoints/0/uri");
        }
    }

    [Test]
    [Arguments("SRT", "srt://example.test")]
    [Arguments("RTP/2", "udp://example.test:0")]
    [Arguments("MPEGTS-UDP", "udp://example.test:65536")]
    [Arguments("HLS", "https://example.test/live#fragment")]
    [Arguments("DASH", "https://example.test/manifest.mpd?%61ccess_token=private-value")]
    [Arguments("HLS", "https://example.test/{tenant}/live.m3u8?token=private-value")]
    [Arguments("RTSP/1.0", "rtsp://user:private-value@example.test/camera")]
    [Arguments("HTTP", "file:///media.mp4")]
    public async Task LiteralMediaAddressesAreCheckedBeforePublication(string protocol, string address)
    {
        var input = Endpoint(protocol, "consumer", $$$"""{"endpoints":[{"uri":"{{{address}}}"}]}""");
        await RejectsCanonicalMediaMetadata(input, "/protocoloptions/endpoints/0/uri");
        if (protocol == "HTTP")
        {
            await Assert.That(() => EndpointDefinition.ValidateAuthored(input)).ThrowsNothing();
        }
    }

    [Test]
    public async Task TemplatedMediaAddressIsCheckedWhenBoundWithoutRewritingTheDeclaration()
    {
        var input = Endpoint("SRT", "consumer", """{"endpoints":[{"uri":"srt://example.test:{port}"}]}""");
        await Assert.That(() => EndpointDefinition.ValidateMediaAuthored(input)).ThrowsNothing();
        var endpoint = EndpointDefinition.MaterializeMedia(input, RegistryJson.Parse("""{"port":"9000"}"""));
        await Assert.That(endpoint.GetProtocolOption("endpoints")[0].GetProperty("uri").GetString())
            .IsEqualTo("srt://example.test:9000");
        var failure = await Assert.That(() => EndpointDefinition.MaterializeMedia(input,
            RegistryJson.Parse("""{"port":"65536"}"""))).Throws<RegistryException>();
        await Assert.That(failure!.Diagnostic.Path).IsEqualTo("/protocoloptions/endpoints/0/uri");
        await Assert.That(input.RootElement.GetProperty("protocoloptions").GetProperty("endpoints")[0]
            .GetProperty("uri").GetString()).IsEqualTo("srt://example.test:{port}");
    }

    [Test]
    [Arguments("SRT", """{"passphrase":"private-value"}""", "passphrase")]
    [Arguments("RTMP/1.0", """{"application":"a","streamname":"b","publishkey":"private-value"}""", "publishkey")]
    [Arguments("RTP/2", """{"srtpkey":"private-value"}""", "srtpkey")]
    [Arguments("WebRTC", """{"signaling":"WHEP/draft-ietf-wish-whep-03","ice-pwd":"private-value"}""", "ice-pwd")]
    [Arguments("RTP/2", """{"sessiondescription":"https://example.test/program?%74oken=private-value"}""", "sessiondescription")]
    [Arguments("RTP/2", """{"sessiondescription":"https://example.test/{program}?%74oken=private-value"}""", "sessiondescription")]
    [Arguments("WebRTC", """{"signaling":"external","signalingreference":"https://example.test/rtc?api_key=private-value"}""", "signalingreference")]
    public async Task PublicMediaOptionsRejectRecognizedCredentialsWithoutEchoingValues(
        string protocol, string options, string field)
    {
        var input = Endpoint(protocol, "consumer", options);
        var path = "/protocoloptions/" + field;
        await RejectsCanonicalMediaMetadata(input, path);
        var failure = await Assert.That(() => EndpointDefinition.MaterializeMedia(input)).Throws<RegistryException>();
        await Assert.That(failure!.Diagnostic.Path).IsEqualTo(path);
        await Assert.That(failure.Message).DoesNotContain("private-value");
    }

    [Test]
    [Arguments("sdp")]
    [Arguments("sdpOffer")]
    [Arguments("sdpanswer")]
    [Arguments("iceCandidates")]
    [Arguments("fingerprint")]
    [Arguments("ssrc")]
    [Arguments("sessionurl")]
    public async Task WebRtcSessionStateIsNotStaticEndpointConfiguration(string field)
    {
        var options = new JsonObject { ["signaling"] = "WHIP/RFC9725", [field] = "runtime" };
        var input = Endpoint("WebRTC", "producer", options.ToJsonString());
        await RejectsCanonicalMediaMetadata(input, "/protocoloptions/" + field);
        await Rejects(input, "/protocoloptions/" + field);
        options.Remove(field);
        options["vendor-description"] = new JsonObject { ["name"] = field };
        var valid = EndpointDefinition.MaterializeMedia(Endpoint("WebRTC", "producer", options.ToJsonString()));
        await Assert.That(valid.GetProtocolOption("vendor-description").GetProperty("name").GetString()).IsEqualTo(field);
    }

    [Test]
    [Arguments("srt/2")]
    [Arguments("WebRTC/2")]
    [Arguments("RIST-simple/2021")]
    public async Task UnassignedMediaProtocolVersionsRemainExtensions(string protocol)
    {
        var input = Endpoint(protocol, "consumer", "{}");
        var generic = EndpointDefinition.Materialize(input);
        await Assert.That(generic.Protocol).IsEqualTo(protocol);
        await Assert.That(generic.DeferredChecks.Any(check => check.Code == "protocol_contract")).IsTrue();
        await Rejects(input, "/protocol");
        await RejectsCanonicalMediaMetadata(input, "/protocol");
    }

    [Test]
    [Arguments("SRT", "producer", "mpegts", "H264", "AAC")]
    [Arguments("WebRTC", "producer", "srtp", "H264", "Opus")]
    [Arguments("RTSP/1.0", "producer", "rtp", "H264", "AAC")]
    [Arguments("RTP/2", "producer", "rtp", "H264", "AAC")]
    [Arguments("MPEGTS-UDP", "producer", "mpegts", "H264", "AAC")]
    [Arguments("RTMP/1.0", "producer", "flv", "H264", "AAC")]
    [Arguments("RIST-Simple/2020", "producer", "rtp-mpegts", "H264", "AAC")]
    [Arguments("RIST-Main/2024", "producer", "rtp-mpegts", "H264", "AAC")]
    public async Task ProducerDefaultsMatchTheMediaDraft(string protocol, string usage, string streamFormat,
        string videoCodec, string audioCodec)
    {
        var result = EndpointDefinition.MaterializeMedia(ValidEndpoint(protocol, usage));

        await Assert.That(result.GetProtocolOption("streamformat").GetString()).IsEqualTo(streamFormat);
        await Assert.That(result.GetProtocolOption("videocodec").GetString()).IsEqualTo(videoCodec);
        await Assert.That(result.GetProtocolOption("audiocodec").GetString()).IsEqualTo(audioCodec);
    }

    [Test]
    [Arguments("SRT", "consumer")]
    [Arguments("WebRTC", "consumer")]
    [Arguments("RTSP/1.0", "consumer")]
    [Arguments("RTSP/2.0", "consumer")]
    [Arguments("RTP/2", "consumer")]
    [Arguments("MPEGTS-UDP", "consumer")]
    [Arguments("RTMP/1.0", "consumer")]
    [Arguments("HLS", "consumer")]
    [Arguments("DASH", "consumer")]
    [Arguments("RIST-Simple/2020", "consumer")]
    [Arguments("RIST-Main/2024", "consumer")]
    public async Task ConsumerSelectorsMaterializeWithoutProducerDefaults(string protocol, string usage)
    {
        var result = EndpointDefinition.MaterializeMedia(ValidEndpoint(protocol, usage));

        await Assert.That(result.GetProtocolOption("streamformat").ValueKind).IsEqualTo(JsonValueKind.Undefined);
        await Assert.That(result.Messages).IsEmpty();
    }

    [Test]
    [Arguments("RTSP/2.0", "producer", "{}", "/usage")]
    [Arguments("HLS", "producer", "{}", "/usage")]
    [Arguments("DASH", "producer", "{}", "/usage")]
    [Arguments("WebRTC", "consumer", """{"signaling":"WHIP/RFC9725"}""", "/usage")]
    [Arguments("WebRTC", "producer", """{"signaling":"WHEP/draft-ietf-wish-whep-03"}""", "/usage")]
    public async Task ProtocolDirectionRestrictionsRejectInvalidRoles(string protocol, string usage,
        string options, string path)
    {
        var input = Endpoint(protocol, usage, options);
        await Rejects(input, path);
    }

    [Test]
    [Arguments("RTMP/1.0", "producer", """{"streamname":"camera"}""", "/protocoloptions/application")]
    [Arguments("RTP/2", "producer", "{}", "/protocoloptions/sessiondescription")]
    [Arguments("WebRTC", "producer", """{"signaling":"external"}""", "/protocoloptions/signalingreference")]
    [Arguments("WebRTC", "producer", "{}", "/protocoloptions/signaling")]
    [Arguments("SRT", "consumer", """{"videocodec":"H264"}""", "/protocoloptions/videocodec")]
    [Arguments("SRT", "producer", """{"videocodec":"none","audiocodec":"none"}""", "/protocoloptions/audiocodec")]
    [Arguments("SRT", "producer", """{"streamformat":"flv"}""", "/protocoloptions/streamformat")]
    [Arguments("RTP/2", "producer", """{"sessiondescription":"http://media.example.test/session.sdp"}""",
        "/protocoloptions/sessiondescription")]
    [Arguments("WebRTC", "producer",
        """{"signaling":"external","signalingreference":"http://media.example.test/signaling"}""",
        "/protocoloptions/signalingreference")]
    [Arguments("RTMP/1.0", "consumer", """{"application":12,"streamname":"camera"}""",
        "/protocoloptions/application")]
    public async Task RequiredAndProducerInputRulesFailAtTheOption(string protocol, string usage,
        string options, string path)
    {
        await Rejects(Endpoint(protocol, usage, options), path);
    }

    [Test]
    [Arguments("videocodec", "AAC", "/protocoloptions/videocodec")]
    [Arguments("videocodec", "Opus", "/protocoloptions/videocodec")]
    [Arguments("videocodec", "PCMA", "/protocoloptions/videocodec")]
    [Arguments("videocodec", "PCMU", "/protocoloptions/videocodec")]
    [Arguments("audiocodec", "H264", "/protocoloptions/audiocodec")]
    [Arguments("audiocodec", "H265", "/protocoloptions/audiocodec")]
    [Arguments("audiocodec", "VP8", "/protocoloptions/audiocodec")]
    [Arguments("audiocodec", "VP9", "/protocoloptions/audiocodec")]
    [Arguments("audiocodec", "AV1", "/protocoloptions/audiocodec")]
    public async Task KnownCodecsCannotBeDeclaredForTheOtherMediaKind(string option, string codec, string path)
    {
        var options = option == "videocodec"
            ? $$"""{"videocodec":"{{codec}}"}"""
            : $$"""{"audiocodec":"{{codec}}"}""";

        await Rejects(Endpoint("SRT", "producer", options), path);
    }

    [Test]
    [Arguments("mpegts", "H264", "AAC", true)]
    [Arguments("mpegts", "H264,H264", "AAC", false)]
    [Arguments("mpegts", "H264", "AAC,AAC", false)]
    [Arguments("mpegts", "", "AAC", false)]
    [Arguments("mpegts", "H264", "", false)]
    [Arguments("mpegts", "h264", "AAC", false)]
    [Arguments("mpegts", "H264", "aac", false)]
    [Arguments("flv", "H264", "AAC", false)]
    public async Task ProducerAdmissionChecksCarriageAndEveryElementaryStreamBeforeSetup(
        string format, string video, string audio, bool valid)
    {
        var endpoint = EndpointDefinition.MaterializeMedia(ValidEndpoint("SRT", "producer"));
        var calls = 0;
        MediaProducerInput Check() => endpoint.ValidateMediaInput(format, video.Split(',', StringSplitOptions.RemoveEmptyEntries),
            audio.Split(',', StringSplitOptions.RemoveEmptyEntries), input =>
            {
                calls++;
                return input is { Protocol: "SRT", StreamFormat: "mpegts", VideoCodec: "H264", AudioCodec: "AAC" };
            });
        if (valid)
        {
            await Assert.That(Check()).IsEqualTo(new MediaProducerInput("SRT", "mpegts", "H264", "AAC"));
        }
        else
        {
            var failure = await Assert.That(Check).Throws<RegistryException>();
            await Assert.That(failure!.Diagnostic.Code).IsEqualTo("invalid_attribute");
        }
        await Assert.That(calls).IsEqualTo(valid ? 1 : 0);
    }

    [Test]
    public async Task ReceiverRequiresAnExplicitExtensionMappingAndRejectsDisabledTracks()
    {
        var producer = EndpointDefinition.MaterializeMedia(Endpoint("MPEGTS-UDP", "producer",
            """{"videocodec":"none","audiocodec":"MP2"}"""));
        var rejected = await Assert.That(() => producer.ValidateMediaInput("mpegts", [], ["MP2"],
            static input => input.AudioCodec == "AAC")).Throws<RegistryException>();
        await Assert.That(rejected!.Diagnostic.Code).IsEqualTo("unsupported_operation");
        var input = producer.ValidateMediaInput("mpegts", [], ["MP2"], static input =>
            input is { Protocol: "MPEGTS-UDP", StreamFormat: "mpegts", VideoCodec: null, AudioCodec: "MP2" });
        await Assert.That(input.AudioCodec).IsEqualTo("MP2");
        await Assert.That(() => producer.ValidateMediaInput("mpegts", ["none"], ["MP2"], static _ => true))
            .Throws<RegistryException>();
        await Assert.That(() => producer.ValidateMediaInput("mpegts", ["H264"], ["MP2"], static _ => true))
            .Throws<RegistryException>();
        var consumer = EndpointDefinition.MaterializeMedia(ValidEndpoint("MPEGTS-UDP", "consumer"));
        await Assert.That(() => consumer.ValidateMediaInput("mpegts", [], ["MP2"], static _ => true))
            .Throws<RegistryException>();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task SharedChannelAdmissionUsesTheAnswerAndRejectsUnavailableConversion(bool counter)
    {
        var player = EndpointDefinition.MaterializeMedia(RegistryJson.Parse("""
            {"channel":"studio","usage":["consumer"],"protocol":"WebRTC",
             "protocoloptions":{"signaling":"WHEP/draft-ietf-wish-whep-03"}}
            """));
        var producer = EndpointDefinition.MaterializeMedia(RegistryJson.Parse("""
            {"channel":"studio","usage":["producer"],"protocol":"SRT","protocoloptions":{"videocodec":"none"}}
            """));
        var input = producer.ValidateMediaInput("mpegts", [], ["AAC"], static value => value.AudioCodec == "AAC");
        static byte[] Sdp(string direction, bool offer) => Encoding.ASCII.GetBytes(
            "v=0\r\no=- 1 1 IN IP4 127.0.0.1\r\ns=Studio\r\nc=IN IP4 127.0.0.1\r\nt=0 0\r\n" +
            "m=audio 9 UDP/TLS/RTP/SAVPF 111" + (offer ? " 0" : "") +
            "\r\na=" + direction + "\r\na=rtpmap:111 opus/48000/2\r\n");
        var response = new MediaWhepOfferResponse(new Uri("https://media.example/session"),
            Sdp("sendonly", counter), counter ? DateTimeOffset.UnixEpoch.AddMinutes(1) : null, null);
        var playerSdp = Sdp("recvonly", !counter);
        var attempts = 0;
        void Admit(EndpointDefinition source, bool convert) =>
            MediaWhepSignaling.ValidateChannelPlayback(source, player, response, playerSdp, mappings =>
            {
                attempts++;
                return mappings.Single().Encoding == "opus" && (input.AudioCodec == "Opus" || convert);
            });
        var unrelated = EndpointDefinition.MaterializeMedia(RegistryJson.Parse("""
            {"channel":"Studio","usage":["producer"],"protocol":"SRT","protocoloptions":{"videocodec":"none"}}
            """));
        var mismatch = await Assert.That(() => Admit(unrelated, true)).Throws<RegistryException>();
        await Assert.That(mismatch!.Diagnostic.Path).IsEqualTo("/channel");
        await Assert.That(attempts).IsZero();
        var denied = await Assert.That(() => Admit(producer, false)).Throws<RegistryException>();
        await Assert.That(denied!.Diagnostic.Code).IsEqualTo("unsupported_operation");
        Admit(producer, true);
        await Assert.That(attempts).IsEqualTo(2);
    }

    [Test]
    public async Task ASharedChannelDoesNotPromiseAudioTranscoding()
    {
        var receiver = EndpointDefinition.MaterializeMedia(RegistryJson.Parse("""
            {"channel":"studio","usage":["consumer"],"protocol":"WebRTC",
             "protocoloptions":{"signaling":"WHEP/draft-ietf-wish-whep-03"}}
            """));
        var sessions = 0;
        void Connect(string? codec)
        {
            var declaration = JsonNode.Parse("""
                {"channel":"studio","usage":["producer"],"protocol":"SRT","protocoloptions":{"videocodec":"none"}}
                """)!;
            if (codec is not null) { declaration["protocoloptions"]!["audiocodec"] = codec; }
            var ingest = EndpointDefinition.MaterializeMedia(RegistryJson.Parse(declaration.ToJsonString()));
            _ = ingest.ValidateMediaInput("mpegts", [], [codec ?? "AAC"], input =>
                ingest.Resolved.RootElement.GetProperty("channel").ValueEquals(receiver.Resolved.RootElement.GetProperty("channel").GetString()) &&
                input is { Protocol: "SRT", AudioCodec: "Opus" } && receiver.Protocol == "WebRTC");
            sessions++;
        }
        var rejected = await Assert.That(() => Connect(null)).Throws<RegistryException>();
        await Assert.That(rejected!.Diagnostic.Code).IsEqualTo("unsupported_operation");
        await Assert.That(sessions).IsZero();
        Connect("Opus");
        await Assert.That(sessions).IsEqualTo(1);
    }

    [Test]
    [Arguments("239.10.20.30", "consumer")]
    [Arguments("127.0.0.1", "producer")]
    public async Task UdpAddressSelectionRequiresAnExplicitDecisionBeforeSetup(string host, string role)
    {
        var decisions = 0;
        var address = $"udp://{host}:5004";
        var endpoint = EndpointDefinition.MaterializeMedia(Endpoint("MPEGTS-UDP", role,
            $$$"""{"endpoints":[{"uri":"{{{address}}}"}]}"""));
        await Assert.That(endpoint.GetProtocolOption("endpoints")[0].GetProperty("uri").GetString()).IsEqualTo(address);
        await Assert.That(decisions).IsZero();
        await Assert.That(() => endpoint.GetMpegTsUdpDestination(0, uri =>
        {
            decisions++;
            return uri.Port == 5005;
        })).Throws<UnauthorizedAccessException>();
        await Assert.That(decisions).IsEqualTo(1);
        var authorized = endpoint.GetMpegTsUdpDestination(0, uri => uri.Host == host && uri.Port == 5004);
        await Assert.That(authorized.OriginalString).IsEqualTo(address);
    }

    [Test]
    [Arguments("videocodec", "h264")]
    [Arguments("audiocodec", "UnknownAudio")]
    public async Task UnmappedRtpCodecsCannotSilentlyDropARequiredTrack(string field, string codec)
    {
        var input = ProducerOptions("RTP/2");
        input["protocoloptions"]![field] = codec;
        var endpoint = EndpointDefinition.MaterializeMedia(RegistryJson.Parse(input.ToJsonString()));
        var failure = await Assert.That(() => endpoint.ReadPublicRtpSessionDescription(
            "v=0\r\no=- 1 1 IN IP4 192.0.2.1\r\ns=Media\r\nc=IN IP4 192.0.2.1\r\nt=0 0\r\n" +
            "m=video 5004 RTP/AVP 96\r\na=rtpmap:96 H264/90000\r\nm=audio 5006 RTP/AVP 97\r\na=rtpmap:97 MPEG4-GENERIC/48000/2\r\n"))
            .Throws<RegistryException>();
        await Assert.That(failure!.Diagnostic.Code).IsEqualTo("unsupported_operation");
    }

    private sealed class MappedSession(Action close) : IAsyncDisposable
    {
        public ValueTask DisposeAsync()
        {
            close();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class StudioMapping(string protocol, string usage, string? reference) : IMediaSessionMapping<MappedSession>
    {
        public string Protocol => protocol;
        public string Usage => usage;
        public string? SignalingReference => reference;
        internal List<string> Events { get; } = [];

        public ValueTask<MappedSession> OpenAsync(EndpointDefinition endpoint, Uri entry, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (entry.Scheme != "wss" || entry.AbsolutePath != "/studio" ||
                endpoint.GetProtocolOption("room").GetString() != "live")
            {
                throw new InvalidOperationException("The studio mapping requires its secure room route.");
            }
            Events.Add("join:" + Usage);
            return ValueTask.FromResult(new MappedSession(() => Events.Add("leave")));
        }
    }

    [Test]
    [Arguments("WebRTC", "producer")]
    [Arguments("WebRTC", "consumer")]
    [Arguments("Studio/1", "consumer")]
    public async Task ExplicitMediaMappingRequiresExactRevisionRoleAndAuthorizedEntry(string protocol, string usage)
    {
        var external = protocol == "WebRTC";
        var reference = external ? "https://provider.example/spec/1" : null;
        var endpoint = EndpointDefinition.Materialize(Endpoint(protocol, usage, external
            ? """{"signaling":"external","signalingreference":"https://provider.example/spec/1","room":"live","endpoints":[{"uri":"wss://provider.example/studio"}]}"""
            : """{"room":"live","endpoints":[{"uri":"wss://provider.example/studio"}]}"""));
        var checks = 0;
        ValueTask<MappedSession> Connect(StudioMapping connector, bool authorized) =>
            endpoint.OpenMappedMediaSessionAsync(0, connector, entry =>
            {
                checks++;
                return authorized && entry.AbsoluteUri == "wss://provider.example/studio";
            });
        var wrong = new StudioMapping(external ? protocol : "Studio/2", usage,
            external ? "https://provider.example/spec/2" : null);
        var reversed = new StudioMapping(protocol, usage == "producer" ? "consumer" : "producer", reference);
        foreach (var unsupported in new[] { wrong, reversed })
        {
            var error = await Assert.That(async () => await Connect(unsupported, true)).Throws<RegistryException>();
            await Assert.That(error!.Diagnostic.Code).IsEqualTo("unsupported_operation");
            await Assert.That(unsupported.Events).IsEmpty();
        }
        await Assert.That(checks).IsZero();
        var mapping = new StudioMapping(protocol, usage, reference);
        await Assert.That(async () => await Connect(mapping, false)).Throws<UnauthorizedAccessException>();
        await Assert.That(mapping.Events).IsEmpty();
        await using (await Connect(mapping, true))
        {
            await Assert.That(mapping.Events.Single()).IsEqualTo("join:" + usage);
        }
        await Assert.That(mapping.Events.SequenceEqual(["join:" + usage, "leave"], StringComparer.Ordinal)).IsTrue();
        await Assert.That(checks).IsEqualTo(2);
    }

    [Test]
    [Arguments("""{"usage":["subscriber"],"protocol":"Studio/1"}""", "/usage")]
    [Arguments("""{"usage":["consumer"],"protocol":"Studio/1","messagescount":1}""", "/messagescount")]
    [Arguments("""{"usage":["consumer"],"protocol":"Studio/1","protocoloptions":{"endpoints":[{"socket":"studio"}]}}""", "/protocoloptions/endpoints")]
    [Arguments("""{"usage":["consumer"],"protocol":"Studio/1","protocoloptions":{"room":{"password":"fixture"}}}""", "/protocoloptions/room/password")]
    public async Task ExtensionMediaAdmissionRejectsInvalidConfigurationsBeforeDispatch(string metadata, string path)
    {
        var endpoint = EndpointDefinition.Materialize(RegistryJson.Parse(metadata));
        var mapping = new StudioMapping("Studio/1", "consumer", null);
        var failure = await Assert.That(async () => await endpoint.OpenMappedMediaSessionAsync(0, mapping,
            _ => throw new InvalidOperationException("Invalid metadata reached authorization."))).Throws<RegistryException>();
        await Assert.That(failure!.Diagnostic.Path).IsEqualTo(path);
        await Assert.That(mapping.Events).IsEmpty();
    }

    [Test]
    [Arguments("WebRTC", """{"signaling":"WHIP/RFC9725"}""")]
    [Arguments("SRT", "{}")]
    [Arguments("HTTP", "{}")]
    public async Task ExternalMappingCannotReplaceBuiltInProtocols(string protocol, string options)
    {
        var endpoint = EndpointDefinition.Materialize(Endpoint(protocol, "producer", options));
        var mapping = new StudioMapping(protocol, "producer", null);
        var failure = await Assert.That(async () => await endpoint.OpenMappedMediaSessionAsync(0, mapping,
            _ => throw new InvalidOperationException("An unsupported mapping reached authorization."))).Throws<RegistryException>();
        await Assert.That(failure!.Diagnostic.Code).IsEqualTo("unsupported_operation");
        await Assert.That(mapping.Events).IsEmpty();
    }

    [Test]
    [Arguments("producer")]
    [Arguments("consumer")]
    public async Task ExternalHttpsSignalingDoesNotSelectWhipOrWhep(string role)
    {
        var endpoint = EndpointDefinition.MaterializeMedia(Endpoint("WebRTC", role, """
            {"signaling":"external","signalingreference":"https://provider.example/spec/1",
             "endpoints":[{"uri":"https://provider.example/session"}]}
            """));
        var offers = 0;
        void Start()
        {
            using var offer = role == "producer"
                ? MediaWhipSignaling.CreateOfferRequest(endpoint, 0, "v=0\r\n"u8.ToArray())
                : MediaWhepSignaling.CreateOfferRequest(endpoint, 0, "v=0\r\n"u8.ToArray());
            offers++;
        }
        var failure = await Assert.That(Start).Throws<RegistryException>();
        await Assert.That(failure!.Diagnostic.Path).IsEqualTo("/protocoloptions/signaling");
        await Assert.That(offers).IsZero();
        await Assert.That(endpoint.DeferredChecks.Any(check => check.Code == "media_description" &&
            check.Path == "/protocoloptions/signalingreference")).IsTrue();
    }

    [Test]
    [Arguments("audio", false)]
    [Arguments("video", false)]
    [Arguments("both", true)]
    public async Task WhipProducerDoesNotStartUntilTheAnswerAcceptsBothRequiredKinds(string accepted, bool canStart)
    {
        var endpoint = EndpointDefinition.MaterializeMedia(ValidEndpoint("WebRTC", "producer"));
        var offer = Sdp("sendonly", true, true);
        var session = new MediaWhipSession(new("https://media.example/session"),
            Sdp("recvonly", accepted != "audio", accepted != "video"), null);
        var starts = 0;
        void Start()
        {
            _ = endpoint.ValidateMediaInput("srtp", ["H264"], ["Opus"], static input =>
                input is { Protocol: "WebRTC", VideoCodec: "H264", AudioCodec: "Opus" });
            _ = MediaWhipSignaling.ReadReceivingMappings(endpoint, session, offer);
            starts++;
        }
        if (canStart) { Start(); }
        else
        {
            var failure = await Assert.That(Start).Throws<RegistryException>();
            await Assert.That(failure!.Diagnostic.Message).Contains("effective producer codec");
        }
        await Assert.That(starts).IsEqualTo(canStart ? 1 : 0);

        static byte[] Sdp(string direction, bool video, bool audio) => Encoding.ASCII.GetBytes(
            "v=0\r\no=- 1 1 IN IP4 192.0.2.1\r\ns=Media\r\nc=IN IP4 192.0.2.1\r\nt=0 0\r\n" +
            $"m=video {(video ? 5004 : 0)} UDP/TLS/RTP/SAVPF 96\r\na={direction}\r\na=rtcp-mux\r\na=rtpmap:96 H264/90000\r\n" +
            $"m=audio {(audio ? 5006 : 0)} UDP/TLS/RTP/SAVPF 111\r\na={direction}\r\na=rtcp-mux\r\na=rtpmap:111 opus/48000/2\r\n");
    }

    [Test]
    public async Task CodecIdentifiersRemainCaseSensitiveAndOpenEnded()
    {
        var result = EndpointDefinition.MaterializeMedia(Endpoint("SRT", "producer",
            """{"videocodec":"h264","audiocodec":"aac"}"""));

        await Assert.That(result.GetProtocolOption("videocodec").GetString()).IsEqualTo("h264");
        await Assert.That(result.GetProtocolOption("audiocodec").GetString()).IsEqualTo("aac");
    }

    [Test]
    [Arguments("SRT", "mpegts")]
    [Arguments("WebRTC", "srtp")]
    [Arguments("RTSP/1.0", "rtp")]
    [Arguments("RTSP/1.0", "rtp-mpegts")]
    [Arguments("RTP/2", "rtp")]
    [Arguments("RTP/2", "rtp-mpegts")]
    [Arguments("MPEGTS-UDP", "mpegts")]
    [Arguments("RIST-Simple/2020", "rtp-mpegts")]
    [Arguments("RIST-Main/2024", "rtp-mpegts")]
    public async Task DeclaredStreamFormatsAcceptIndependentKnownCodecDeclarations(string protocol, string streamFormat)
    {
        var input = ProducerOptions(protocol);
        input["protocoloptions"]!["streamformat"] = streamFormat;
        input["protocoloptions"]!["videocodec"] = "AV1";
        input["protocoloptions"]!["audiocodec"] = "PCMU";

        var result = EndpointDefinition.MaterializeMedia(RegistryJson.Parse(input.ToJsonString()));

        await Assert.That(result.GetProtocolOption("streamformat").GetString()).IsEqualTo(streamFormat);
        await Assert.That(result.GetProtocolOption("videocodec").GetString()).IsEqualTo("AV1");
        await Assert.That(result.GetProtocolOption("audiocodec").GetString()).IsEqualTo("PCMU");
    }

    [Test]
    [Arguments("videocodec", "AV1")]
    [Arguments("videocodec", "H265")]
    [Arguments("videocodec", "VP8")]
    [Arguments("videocodec", "VP9")]
    [Arguments("audiocodec", "Opus")]
    public async Task HistoricalRtmpCannotAssumeEnhancedFlvCarriage(string field, string codec)
    {
        var input = ProducerOptions("RTMP/1.0");
        input["protocoloptions"]![field] = codec;
        await Rejects(RegistryJson.Parse(input.ToJsonString()), "/protocoloptions/" + field);
        input["protocoloptions"]!["streamformat"] = "flv";
        await Rejects(RegistryJson.Parse(input.ToJsonString()), "/protocoloptions/" + field);
        input["protocoloptions"]![field] = "VendorCodec";
        var materialized = EndpointDefinition.MaterializeMedia(RegistryJson.Parse(input.ToJsonString()));
        await Assert.That(materialized.GetProtocolOption(field).GetString()).IsEqualTo("VendorCodec");
    }

    [Test]
    [Arguments("SRT")]
    [Arguments("WebRTC")]
    [Arguments("RTSP/1.0")]
    [Arguments("RTP/2")]
    [Arguments("MPEGTS-UDP")]
    [Arguments("RTMP/1.0")]
    [Arguments("RIST-Simple/2020")]
    [Arguments("RIST-Main/2024")]
    public async Task StreamFormatEnumsRejectUnknownCaseVariantsAndNonStringValues(string protocol)
    {
        var input = ProducerOptions(protocol);
        var declared = EndpointDefinition.MaterializeMedia(ValidEndpoint(protocol, "producer"))
            .GetProtocolOption("streamformat").GetString()!;
        foreach (var invalid in new[] { "\"not-declared\"", "\"" + declared.ToUpperInvariant() + "\"", "42", "null", "\"\"" })
        {
            input["protocoloptions"]!["streamformat"] = JsonNode.Parse(invalid);
            await Rejects(RegistryJson.Parse(input.ToJsonString()), "/protocoloptions/streamformat");
        }
    }

    [Test]
    [Arguments("aac", "h264")]
    [Arguments("Aac", "H264/1")]
    [Arguments("VendorVideo/8", "VendorAudio/9")]
    public async Task UnrecognizedCodecNamesRemainExactForBothMediaKinds(string videoCodec, string audioCodec)
    {
        var input = ProducerOptions("SRT");
        input["protocoloptions"]!["videocodec"] = videoCodec;
        input["protocoloptions"]!["audiocodec"] = audioCodec;

        var result = EndpointDefinition.MaterializeMedia(RegistryJson.Parse(input.ToJsonString()));

        await Assert.That(result.GetProtocolOption("videocodec").GetString()).IsEqualTo(videoCodec);
        await Assert.That(result.GetProtocolOption("audiocodec").GetString()).IsEqualTo(audioCodec);
    }

    [Test]
    public async Task MediaAddressSchemeMustMatchTheSelectedProtocol()
    {
        var input = Endpoint("SRT", "producer", """{"endpoints":[{"uri":"https://media.example.test:9000"}]}""");

        await Rejects(input, "/protocoloptions/endpoints/0/uri", "invalid_endpoint_address");
    }

    [Test]
    public async Task OpenCodecIdentifiersArePreservedAndConsumerDefaultsAreNotInjected()
    {
        var producer = EndpointDefinition.MaterializeMedia(Endpoint("SRT", "producer",
            """{"videocodec":"VendorCodec/8","audiocodec":"none"}"""));
        var consumer = EndpointDefinition.MaterializeMedia(ValidEndpoint("SRT", "consumer"));

        await Assert.That(producer.GetProtocolOption("videocodec").GetString()).IsEqualTo("VendorCodec/8");
        await Assert.That(producer.GetProtocolOption("audiocodec").GetString()).IsEqualTo("none");
        await Assert.That(consumer.GetProtocolOption("videocodec").ValueKind).IsEqualTo(JsonValueKind.Undefined);
    }

    [Test]
    [Arguments("""{"envelope":"CloudEvents/1.0"}""", "/envelope")]
    [Arguments("""{"envelopeoptions":{"mode":"binary"}}""", "/envelopeoptions")]
    [Arguments("""{"messagegroups":["/messagegroups/orders"]}""", "/messagegroups")]
    [Arguments("""{"messages":{"m":{"messageid":"m"}}}""", "/messages")]
    [Arguments("""{"messagescount":1}""", "/messagescount")]
    [Arguments("""{"messagesurl":"https://example.test/messages"}""", "/messagesurl")]
    public async Task MediaEndpointsRejectEnvelopeAndMessageAssociations(string members, string path)
    {
        var input = RegistryJson.Parse(
            "{\"usage\":[\"consumer\"],\"protocol\":\"HLS\",\"protocoloptions\":{\"endpoints\":[{\"uri\":\"https://media.example.test/master.m3u8\"}]},"
            + members[1..^1] + "}");

        await Rejects(input, path);
    }

    [Test]
    public async Task EmptyInheritedMessageCollectionsRemainValid()
    {
        var input = RegistryJson.Parse("""
            {"usage":["consumer"],"protocol":"HLS",
             "protocoloptions":{"endpoints":[{"uri":"https://media.example.test/master.m3u8"}]},
             "messages":{},"messagesurl":"https://registry.example/endpoints/media/messages",
             "messagescount":0,"messagegroups":[]}
            """);

        var result = EndpointDefinition.MaterializeMedia(input);

        await Assert.That(result.Messages).IsEmpty();
    }

    [Test]
    public async Task SharedHttpSelectorUsesExplicitMediaValidationWithoutChangingMessageEndpoints()
    {
        var media = EndpointDefinition.MaterializeMedia(Endpoint("HTTP", "consumer",
            """{"method":"GET","endpoints":[{"uri":"https://media.example.test/live"}]}"""));
        var messaging = EndpointDefinition.Materialize(RegistryJson.Parse("""
            {"usage":["producer"],"protocol":"HTTP",
             "messages":{"created":{"messageid":"created"}},
             "protocoloptions":{"endpoints":[{"uri":"https://api.example.test/events"}]}
            }
            """));

        await Assert.That(media.Protocol).IsEqualTo("HTTP");
        await Assert.That(media.Messages).IsEmpty();
        await Assert.That(messaging.Messages).Count().IsEqualTo(1);
    }

    [Test]
    public async Task EndpointMetadataValidationAppliesMediaDirectionRules()
    {
        var invalid = Endpoint("HLS", "producer", """{"endpoints":[{"uri":"https://media.example.test/master.m3u8"}]}""");
        var failure = await Assert.That(() => RegistryDomainRules.ValidateEndpointMetadata(invalid.RootElement))
            .Throws<RegistryException>() ?? throw new InvalidOperationException("The built-in Endpoint validation path accepted HLS producer usage.");

        await Assert.That(failure.Diagnostic.Path).IsEqualTo("/usage");
        await Assert.That(() => RegistryDomainRules.ValidateEndpointMetadata(ValidEndpoint("SRT", "producer").RootElement))
            .ThrowsNothing();
    }

    private static JsonObject ProducerOptions(string protocol) =>
        JsonNode.Parse(ValidEndpoint(protocol, "producer").RootElement.GetRawText())!.AsObject();

    [Test]
    public async Task CanonicalMediaVectorInventoryRetainsEveryPinnedCodecAndProtocol()
    {
        using var vectors = CanonicalMediaVectors();
        await Assert.That(string.Join(",", vectors.RootElement.GetProperty("codecs").EnumerateArray()
            .Select(static item => item.GetProperty("id").GetString())))
            .IsEqualTo("default-video-codec,default-audio-codec,known-audio-codec-in-video-field,known-video-codec-in-audio-field,codec-identifier-case-is-not-normalized,unknown-codec-identifier");
        await Assert.That(string.Join(",", vectors.RootElement.GetProperty("streamformats").EnumerateObject()
            .Select(static item => item.Name)))
            .IsEqualTo("SRT,WebRTC,RTSP/1.0,RTSP/2.0,RTP/2,MPEGTS-UDP,RTMP/1.0,HLS,DASH,RIST-Simple/2020,RIST-Main/2024");
    }

    [Test]
    [Arguments("default-video-codec")]
    [Arguments("default-audio-codec")]
    [Arguments("known-audio-codec-in-video-field")]
    [Arguments("known-video-codec-in-audio-field")]
    [Arguments("codec-identifier-case-is-not-normalized")]
    [Arguments("unknown-codec-identifier")]
    public async Task CanonicalMediaCodecVectorsExerciseMaterializationAndMetadataValidation(string id)
    {
        using var vectors = CanonicalMediaVectors();
        var vector = vectors.RootElement.GetProperty("codecs").EnumerateArray()
            .Single(item => item.GetProperty("id").GetString() == id);
        var option = vector.GetProperty("field").GetString()!;
        var value = vector.GetProperty("value").GetString()!;
        var input = ProducerOptions("SRT");
        input["protocoloptions"]![option] = value;
        var metadata = RegistryJson.Parse(input.ToJsonString());
        var outcome = vector.GetProperty("result").GetString();
        await Assert.That(outcome is "accept" or "reject").IsTrue();
        if (outcome == "accept")
        {
            var result = EndpointDefinition.MaterializeMedia(metadata);
            await Assert.That(result.GetProtocolOption(option).GetString()).IsEqualTo(value);
            await Assert.That(() => RegistryDomainRules.ValidateMediaEndpointMetadata(metadata.RootElement)).ThrowsNothing();
        }
        else
        {
            await Rejects(metadata, "/protocoloptions/" + option);
            await RejectsCanonicalMediaMetadata(metadata, "/protocoloptions/" + option);
        }
    }

    [Test]
    [Arguments("SRT")]
    [Arguments("WebRTC")]
    [Arguments("RTSP/1.0")]
    [Arguments("RTP/2")]
    [Arguments("MPEGTS-UDP")]
    [Arguments("RTMP/1.0")]
    [Arguments("RIST-Simple/2020")]
    [Arguments("RIST-Main/2024")]
    public async Task CanonicalMediaStreamFormatVectorsExerciseEveryDeclaredRuntimeAlternative(string protocol)
    {
        using var vectors = CanonicalMediaVectors();
        var vector = vectors.RootElement.GetProperty("streamformats").GetProperty(protocol);
        foreach (var accepted in vector.GetProperty("accepted").EnumerateArray())
        {
            var input = ProducerOptions(protocol);
            input["protocoloptions"]!["streamformat"] = accepted.GetString();
            var metadata = RegistryJson.Parse(input.ToJsonString());
            var result = EndpointDefinition.MaterializeMedia(metadata);
            await Assert.That(result.GetProtocolOption("streamformat").GetString()).IsEqualTo(accepted.GetString());
            await Assert.That(() => RegistryDomainRules.ValidateMediaEndpointMetadata(metadata.RootElement)).ThrowsNothing();
        }
        foreach (var rejected in vector.GetProperty("rejected").EnumerateArray())
        {
            var input = ProducerOptions(protocol);
            input["protocoloptions"]!["streamformat"] = rejected.GetString();
            var metadata = RegistryJson.Parse(input.ToJsonString());
            await Rejects(metadata, "/protocoloptions/streamformat");
            await RejectsCanonicalMediaMetadata(metadata, "/protocoloptions/streamformat");
        }
    }

    [Test]
    [Arguments("SRT")]
    [Arguments("WebRTC")]
    [Arguments("RTSP/1.0")]
    [Arguments("RTSP/2.0")]
    [Arguments("RTP/2")]
    [Arguments("MPEGTS-UDP")]
    [Arguments("RTMP/1.0")]
    [Arguments("HLS")]
    [Arguments("DASH")]
    [Arguments("RIST-Simple/2020")]
    [Arguments("RIST-Main/2024")]
    public async Task CanonicalMediaModelEnumsMatchVectorsWithoutInventingProducerSupport(string protocol)
    {
        using var vectors = CanonicalMediaVectors();
        using var model = ReadCanonicalMediaSource("MediaValidationModel",
            "F8A0FA6CBD975F4C38EE211D291D5B64416BCCC4D9A7242EAF4F9DA34367CFA8", 13799);
        var options = model.RootElement.GetProperty("groups").GetProperty("endpoints")
            .GetProperty("attributes").GetProperty("protocol").GetProperty("ifvalues")
            .GetProperty(protocol).GetProperty("siblingattributes").GetProperty("protocoloptions");
        var hasDeclaration = options.TryGetProperty("attributes", out var attributes) &&
            attributes.TryGetProperty("streamformat", out _);
        var vector = vectors.RootElement.GetProperty("streamformats").GetProperty(protocol);
        var declared = vector.GetProperty("declared");
        await Assert.That(hasDeclaration).IsEqualTo(declared.ValueKind == JsonValueKind.Array);
        if (hasDeclaration)
        {
            var streamFormat = attributes.GetProperty("streamformat");
            await Assert.That(streamFormat.GetProperty("type").GetString()).IsEqualTo("string");
            await Assert.That(streamFormat.GetProperty("strict").GetBoolean()).IsTrue();
            var names = streamFormat.GetProperty("enum").EnumerateArray().Select(static item => item.GetString()).ToArray();
            await Assert.That(string.Join(",", names))
                .IsEqualTo(string.Join(",", declared.EnumerateArray().Select(static item => item.GetString())));
            foreach (var accepted in vector.GetProperty("accepted").EnumerateArray())
            {
                await Assert.That(names.Contains(accepted.GetString(), StringComparer.Ordinal)).IsTrue();
            }
            foreach (var rejected in vector.GetProperty("rejected").EnumerateArray())
            {
                await Assert.That(names.Contains(rejected.GetString(), StringComparer.Ordinal)).IsFalse();
            }
        }
        else
        {
            await Assert.That(declared.ValueKind).IsEqualTo(JsonValueKind.Null);
            await Assert.That(vector.GetProperty("rejected").GetArrayLength()).IsEqualTo(0);
            var consumer = ValidEndpoint(protocol, "consumer");
            var result = EndpointDefinition.MaterializeMedia(consumer);
            await Assert.That(result.GetProtocolOption("streamformat").ValueKind).IsEqualTo(JsonValueKind.Undefined);
            await Assert.That(() => RegistryDomainRules.ValidateMediaEndpointMetadata(consumer.RootElement)).ThrowsNothing();
            foreach (var accepted in vector.GetProperty("accepted").EnumerateArray())
            {
                var input = JsonNode.Parse(consumer.RootElement.GetRawText())!.AsObject();
                input["protocoloptions"]!["streamformat"] = accepted.GetString();
                var metadata = RegistryJson.Parse(input.ToJsonString());
                await Rejects(metadata, "/protocoloptions/streamformat");
                await RejectsCanonicalMediaMetadata(metadata, "/protocoloptions/streamformat");
            }
        }
    }

    [Test]
    [Arguments("SRT", "streamid,streamformat,videocodec,audiocodec")]
    [Arguments("WebRTC", "signaling,signalingreference,streamformat,videocodec,audiocodec")]
    [Arguments("RTSP/1.0", "streamformat,videocodec,audiocodec")]
    [Arguments("RTP/2", "sessiondescription,streamformat,videocodec,audiocodec")]
    [Arguments("MPEGTS-UDP", "streamformat,videocodec,audiocodec")]
    [Arguments("RTMP/1.0", "application,streamname,streamformat,videocodec,audiocodec")]
    [Arguments("RIST-Simple/2020", "streamformat,videocodec,audiocodec")]
    [Arguments("RIST-Main/2024", "streamformat,videocodec,audiocodec")]
    public async Task CanonicalMediaOptionTypesRejectEveryNonStringJsonKind(string protocol, string fields)
    {
        using var model = ReadCanonicalMediaSource("MediaValidationModel",
            "F8A0FA6CBD975F4C38EE211D291D5B64416BCCC4D9A7242EAF4F9DA34367CFA8", 13799);
        var attributes = model.RootElement.GetProperty("groups").GetProperty("endpoints")
            .GetProperty("attributes").GetProperty("protocol").GetProperty("ifvalues")
            .GetProperty(protocol).GetProperty("siblingattributes").GetProperty("protocoloptions")
            .GetProperty("attributes");
        var declarations = attributes.EnumerateObject().Where(static property => property.Name != "$include").ToArray();
        await Assert.That(string.Join(",", declarations.Select(static property => property.Name))).IsEqualTo(fields);
        foreach (var declaration in declarations)
        {
            var name = declaration.Name;
            await Assert.That(declaration.Value.GetProperty("type").GetString() is "string" or "uri").IsTrue();
            var input = ProducerOptions(protocol);
            var options = input["protocoloptions"]!.AsObject();
            var value = declaration.Value.TryGetProperty("enum", out var values)
                ? values[0].GetString()!
                : name switch
                {
                    "signalingreference" or "sessiondescription" => "https://media.example.test/description",
                    "videocodec" => "VendorVideo/8",
                    "audiocodec" => "VendorAudio/9",
                    _ => "public-route"
                };
            if (name == "signalingreference")
            {
                options["signaling"] = "external";
            }
            options[name] = value;
            var metadata = RegistryJson.Parse(input.ToJsonString());
            await Assert.That(EndpointDefinition.MaterializeMedia(metadata).GetProtocolOption(name).GetString())
                .IsEqualTo(value);
            await Assert.That(() => RegistryDomainRules.ValidateMediaEndpointMetadata(metadata.RootElement)).ThrowsNothing();
            foreach (var invalid in new[] { "null", "true", "false", "42", "[]", "{}" })
            {
                options[name] = JsonNode.Parse(invalid);
                metadata = RegistryJson.Parse(input.ToJsonString());
                await Rejects(metadata, "/protocoloptions/" + name);
                await RejectsCanonicalMediaMetadata(metadata, "/protocoloptions/" + name);
            }
            if (declaration.Value.TryGetProperty("required", out var required) && required.GetBoolean())
            {
                options.Remove(name);
                metadata = RegistryJson.Parse(input.ToJsonString());
                await Rejects(metadata, "/protocoloptions/" + name);
                await RejectsCanonicalMediaMetadata(metadata, "/protocoloptions/" + name);
                options[name] = "";
                metadata = RegistryJson.Parse(input.ToJsonString());
                await Rejects(metadata, "/protocoloptions/" + name);
                await RejectsCanonicalMediaMetadata(metadata, "/protocoloptions/" + name);
            }
        }
    }

    [Test]
    [Arguments("producer")]
    [Arguments("consumer")]
    public async Task CanonicalMediaSignalingEnumEnforcesExactSpellingAndDirection(string usage)
    {
        using var model = ReadCanonicalMediaSource("MediaValidationModel",
            "F8A0FA6CBD975F4C38EE211D291D5B64416BCCC4D9A7242EAF4F9DA34367CFA8", 13799);
        var signaling = model.RootElement.GetProperty("groups").GetProperty("endpoints")
            .GetProperty("attributes").GetProperty("protocol").GetProperty("ifvalues")
            .GetProperty("WebRTC").GetProperty("siblingattributes").GetProperty("protocoloptions")
            .GetProperty("attributes").GetProperty("signaling");
        await Assert.That(signaling.GetProperty("strict").GetBoolean()).IsTrue();
        await Assert.That(string.Join(",", signaling.GetProperty("enum").EnumerateArray()
            .Select(static value => value.GetString()))).IsEqualTo("WHIP/RFC9725,WHEP/draft-ietf-wish-whep-03,external");
        foreach (var value in signaling.GetProperty("enum").EnumerateArray())
        {
            var selector = value.GetString()!;
            var options = new JsonObject { ["signaling"] = selector };
            if (selector == "external")
            {
                options["signalingreference"] = "https://media.example.test/signaling";
            }
            var metadata = Endpoint("WebRTC", usage, options.ToJsonString());
            if (selector == "WHIP/RFC9725" && usage == "consumer" ||
                selector == "WHEP/draft-ietf-wish-whep-03" && usage == "producer")
            {
                await Rejects(metadata, "/usage");
                await RejectsCanonicalMediaMetadata(metadata, "/usage");
            }
            else
            {
                await Assert.That(EndpointDefinition.MaterializeMedia(metadata).GetProtocolOption("signaling").GetString())
                    .IsEqualTo(selector);
                await Assert.That(() => RegistryDomainRules.ValidateMediaEndpointMetadata(metadata.RootElement)).ThrowsNothing();
                if (selector != "external")
                {
                    options["signalingreference"] = "https://media.example.test/signaling";
                    metadata = Endpoint("WebRTC", usage, options.ToJsonString());
                    await Rejects(metadata, "/protocoloptions/signalingreference");
                    await RejectsCanonicalMediaMetadata(metadata, "/protocoloptions/signalingreference");
                }
            }
        }
        foreach (var invalid in new[] { "", "EXTERNAL", "whip/RFC9725", "whep/draft-ietf-wish-whep-03", "unknown" })
        {
            var metadata = Endpoint("WebRTC", usage, new JsonObject { ["signaling"] = invalid }.ToJsonString());
            await Rejects(metadata, "/protocoloptions/signaling");
            await RejectsCanonicalMediaMetadata(metadata, "/protocoloptions/signaling");
        }
    }

    [Test]
    [Arguments("WebRTC", "producer", "signalingreference")]
    [Arguments("WebRTC", "consumer", "signalingreference")]
    [Arguments("RTP/2", "producer", "sessiondescription")]
    [Arguments("RTP/2", "consumer", "sessiondescription")]
    public async Task MediaDescriptionReferencesRequireAbsoluteHttpsWithoutCredentials(string protocol, string usage, string name)
    {
        var input = JsonNode.Parse(ValidEndpoint(protocol, usage).RootElement.GetRawText())!.AsObject();
        if (protocol == "WebRTC")
        {
            input["protocoloptions"]!["signaling"] = "external";
        }
        foreach (var valid in new[]
        {
            "https://media.example.test/description", "https://media.example.test:8443/description?revision=2",
            "https://media.example.test/has%20space?revision=%2F"
        })
        {
            input["protocoloptions"]![name] = valid;
            var metadata = RegistryJson.Parse(input.ToJsonString());
            await Assert.That(EndpointDefinition.MaterializeMedia(metadata).GetProtocolOption(name).GetString())
                .IsEqualTo(valid);
            await Assert.That(() => RegistryDomainRules.ValidateMediaEndpointMetadata(metadata.RootElement)).ThrowsNothing();
        }
        foreach (var invalid in new[]
        {
            "", "description", "//media.example.test/description", "http://media.example.test/description",
            "https://user@media.example.test/description", "https://user:password@media.example.test/description",
            "https://@media.example.test/description", "https://:@media.example.test/description",
            "https://media.example.test/has space", "https://media.example.test/%ZZ",
            "https://media.example.test/\n", "https://media.example.test/\\description"
        })
        {
            input["protocoloptions"]![name] = invalid;
            var metadata = RegistryJson.Parse(input.ToJsonString());
            await Rejects(metadata, "/protocoloptions/" + name);
            await RejectsCanonicalMediaMetadata(metadata, "/protocoloptions/" + name);
        }
    }

    [Test]
    [Arguments("SRT", "producer")]
    [Arguments("SRT", "consumer")]
    [Arguments("sRt", "producer")]
    [Arguments("sRt", "consumer")]
    public async Task SrtStreamIdPreservesOmissionAndEmptyValue(string protocol, string usage)
    {
        var source = JsonNode.Parse(ValidEndpoint("SRT", usage).RootElement.GetRawText())!.AsObject();
        source["protocol"] = protocol;
        var omitted = RegistryJson.Parse(source.ToJsonString());
        source["protocoloptions"]!["streamid"] = "";
        var empty = RegistryJson.Parse(source.ToJsonString());

        foreach (var (metadata, present) in new[] { (omitted, false), (empty, true) })
        {
            Func<EndpointDefinition>[] materialize =
            [
                () => EndpointDefinition.Materialize(metadata),
                () => EndpointDefinition.MaterializeMedia(metadata)
            ];
            foreach (var resolve in materialize)
            {
                var result = resolve();
                await Assert.That(result.GetProtocolOption("streamid").ValueKind)
                    .IsEqualTo(present ? JsonValueKind.String : JsonValueKind.Undefined);
                foreach (var representation in new[] { result.Authored, result.Resolved })
                {
                    var options = representation.RootElement.GetProperty("protocoloptions");
                    await Assert.That(options.TryGetProperty("streamid", out var value)).IsEqualTo(present);
                    if (present)
                    {
                        await Assert.That(value.GetString()).IsEqualTo("");
                    }
                }
            }
        }
    }

    [Test]
    [Arguments("SRT", "producer")]
    [Arguments("SRT", "consumer")]
    [Arguments("sRt", "producer")]
    [Arguments("sRt", "consumer")]
    public async Task SrtStreamIdLengthUsesUtf8BytesAcrossValidationPaths(string protocol, string usage)
    {
        var supplementary = string.Concat(Enumerable.Repeat("\U0001F3A5", 128));
        (string Value, bool Valid)[] cases =
        [
            ("", true),
            ("free-form stream ID", true),
            ("#!::r=studio-main,m=publish", true),
            (new string('a', 511), true),
            (new string('a', 512), true),
            (new string('a', 513), false),
            (new string('\u00e9', 255) + "a", true),
            (new string('\u00e9', 256), true),
            (new string('\u00e9', 256) + "a", false),
            (supplementary, true),
            (supplementary + "a", false)
        ];

        foreach (var (value, valid) in cases)
        {
            var input = JsonNode.Parse(ValidEndpoint("SRT", usage).RootElement.GetRawText())!.AsObject();
            input["protocol"] = protocol;
            input["protocoloptions"]!["streamid"] = value;
            var metadata = RegistryJson.Parse(input.ToJsonString());
            Action[] validations =
            [
                () => EndpointDefinition.ValidateAuthored(metadata),
                () => EndpointDefinition.ValidateMediaAuthored(metadata),
                () => EndpointDefinition.Materialize(metadata),
                () => EndpointDefinition.MaterializeMedia(metadata),
                () => RegistryDomainRules.ValidateEndpointMetadata(metadata.RootElement),
                () => RegistryDomainRules.ValidateMediaEndpointMetadata(metadata.RootElement)
            ];
            foreach (var validate in validations)
            {
                if (valid)
                {
                    validate();
                    continue;
                }

                var failure = await Assert.That(validate).Throws<RegistryException>()
                    ?? throw new InvalidOperationException("The oversized SRT Stream ID was accepted.");
                await Assert.That(failure.Diagnostic.Code).IsEqualTo("invalid_attribute");
                await Assert.That(failure.Diagnostic.Path).IsEqualTo("/protocoloptions/streamid");
            }

            if (valid)
            {
                var result = EndpointDefinition.MaterializeMedia(metadata);
                await Assert.That(result.Authored.RootElement.GetProperty("protocoloptions").GetProperty("streamid").GetString())
                    .IsEqualTo(value);
                await Assert.That(result.GetProtocolOption("streamid").GetString()).IsEqualTo(value);
            }
        }
    }

    [Test]
    [Arguments("SRT", "producer")]
    [Arguments("SRT", "consumer")]
    [Arguments("sRt", "producer")]
    [Arguments("sRt", "consumer")]
    public async Task SrtStreamIdLengthIsCheckedAfterTemplateExpansion(string protocol, string usage)
    {
        (int PrefixLength, string Binding, string? Expected)[] cases =
        [
            (506, "\u00e9", new string('a', 506) + "%C3%A9"),
            (507, "\u00e9", null),
            (511, "", new string('a', 511)),
            (512, "", new string('a', 512)),
            (513, "", null)
        ];

        foreach (var (prefixLength, binding, expected) in cases)
        {
            var input = JsonNode.Parse(ValidEndpoint("SRT", usage).RootElement.GetRawText())!.AsObject();
            input["protocol"] = protocol;
            var template = new string('a', prefixLength) + "{value}";
            input["protocoloptions"]!["streamid"] = template;
            var metadata = RegistryJson.Parse(input.ToJsonString());
            var arguments = RegistryJson.Parse(new JsonObject { ["value"] = binding }.ToJsonString());
            EndpointDefinition.ValidateAuthored(metadata);
            EndpointDefinition.ValidateMediaAuthored(metadata);
            RegistryDomainRules.ValidateEndpointMetadata(metadata.RootElement);
            RegistryDomainRules.ValidateMediaEndpointMetadata(metadata.RootElement);

            Func<EndpointDefinition>[] materialize =
            [
                () => EndpointDefinition.Materialize(metadata, arguments),
                () => EndpointDefinition.MaterializeMedia(metadata, arguments)
            ];
            foreach (var resolve in materialize)
            {
                if (expected is not null)
                {
                    var result = resolve();
                    await Assert.That(result.Authored.RootElement.GetProperty("protocoloptions").GetProperty("streamid").GetString())
                        .IsEqualTo(template);
                    await Assert.That(result.GetProtocolOption("streamid").GetString()).IsEqualTo(expected);
                    continue;
                }

                var failure = await Assert.That(resolve).Throws<RegistryException>()
                    ?? throw new InvalidOperationException("The oversized resolved SRT Stream ID was accepted.");
                await Assert.That(failure.Diagnostic.Code).IsEqualTo("invalid_attribute");
                await Assert.That(failure.Diagnostic.Path).IsEqualTo("/protocoloptions/streamid");
            }
        }
    }

    [Test]
    [Arguments("m=video 5004 RTP/AVP 96|a=rtpmap:96 H264/90000|m=audio 5006 RTP/AVP 0", null)]
    [Arguments("m=video 5004 RTP/AVP 96|a=rtpmap:96 H264/90000|m=audio 5006 RTP/AVP 96", "dynamic RTP")]
    [Arguments("m=audio 5004 RTP/AVP 0|a=mid:original|m=audio 5006 RTP/AVP 0|a=mid:original", "media identifier")]
    [Arguments("m=video 5004 RTP/AVP 96|a=rtpmap:97 H264/90000", "advertised payload type")]
    [Arguments("m=video 5004 RTP/AVP 96|a=rtpmap:96 H264/0", "positive clock rate")]
    [Arguments("m=video 5004 RTP/AVP 96|a=fmtp:96 packetization-mode=1;profile-level-id=42e01f|a=rtpmap:96 H264/90000", null)]
    [Arguments("m=video 5004 RTP/AVP 96|a=rtpmap:96 H264/48000", "defined for its codec")]
    [Arguments("m=video 5004 RTP/AVP 96|a=rtpmap:96 H264/90000|a=fmtp:96 packetization-mode=3", "packetization-mode")]
    [Arguments("m=video 5004 RTP/AVP 96|a=rtpmap:96 H264/90000|a=fmtp:96 profile-level-id=bogus!", "profile-level-id")]
    [Arguments("m=video 5004 RTP/AVP 96|a=rtpmap:96 H264/90000|a=fmtp:96 packetization-mode=1|a=fmtp:96 packetization-mode=0", "format parameters must name")]
    [Arguments("m=audio 5004 RTP/AVP 96|a=rtpmap:96 opus/48000/2", null)]
    [Arguments("m=audio 5004 RTP/AVP 96|a=rtpmap:96 opus/48000/1", "defined for its codec")]
    [Arguments("m=video 5004 RTP/SAVP 96|a=crypto:1 AES_CM_128_HMAC_SHA1_80 inline:example", "inline crypto")]
    [Arguments("k=clear:example|m=audio 5006 RTP/AVP 0", "inline crypto")]
    public async Task RtpDescriptionRequiresMediaScopedDynamicMappingsAndNoInlineKeying(string lines, string? error)
    {
        var endpoint = EndpointDefinition.MaterializeMedia(ValidEndpoint("RTP/2", "consumer"));
        var description = "v=0\r\no=- 1 1 IN IP4 192.0.2.1\r\ns=Media\r\n" +
            "c=IN IP4 192.0.2.1\r\nt=0 0\r\n" + lines.Replace("|", "\r\n", StringComparison.Ordinal) + "\r\n";
        if (error is null)
        {
            _ = endpoint.ReadPublicRtpSessionDescription(description);
            return;
        }
        var failure = await Assert.That(() => endpoint.ReadPublicRtpSessionDescription(description))
            .Throws<RegistryException>();
        await Assert.That(failure!.Diagnostic.Path).IsEqualTo("/protocoloptions/sessiondescription");
        await Assert.That(failure.Diagnostic.Message).Contains(error);
    }

    [Test]
    [Arguments("rtp", "PCMU", "m=video 5004 RTP/AVP 96|a=rtpmap:96 H264/90000|m=audio 5006 RTP/AVP 0", null)]
    [Arguments("rtp", "none", "m=video 5004 RTP/AVP 96|a=rtpmap:96 VP8/90000", "effective producer codec")]
    [Arguments("rtp", "none", "m=video 0 RTP/AVP 96|a=rtpmap:96 H264/90000", "effective producer codec")]
    [Arguments("rtp", "none", "a=sendonly|m=video 5004 RTP/AVP 96|a=rtpmap:96 H264/90000", "effective producer codec")]
    [Arguments("rtp", "none", "a=sendonly|m=video 5004 RTP/AVP 96|a=rtpmap:96 H264/90000|a=recvonly", null)]
    [Arguments("rtp", "AAC", "m=video 5004 RTP/AVP 96|a=rtpmap:96 H264/90000|m=audio 5006 RTP/AVP 96|a=rtpmap:96 MP4A-LATM/48000/2", "effective producer codec")]
    [Arguments("rtp", "AAC", "m=video 5004 RTP/AVP 96|a=rtpmap:96 H264/90000|m=audio 5006 RTP/AVP 96|a=rtpmap:96 MPEG4-GENERIC/48000/2", null)]
    [Arguments("rtp-mpegts", "AAC", "m=video 5004 RTP/AVP 33", null)]
    [Arguments("rtp-mpegts", "AAC", "m=video 5004 RTP/AVP 96|a=rtpmap:96 H264/90000", "MPEG-TS RTP payload")]
    public async Task RtpProducerRequiresReceivingMappingsForItsEffectiveCarriage(
        string format, string audio, string lines, string? error)
    {
        var input = ProducerOptions("RTP/2");
        input["protocoloptions"]!["streamformat"] = format;
        input["protocoloptions"]!["audiocodec"] = audio;
        var endpoint = EndpointDefinition.MaterializeMedia(RegistryJson.Parse(input.ToJsonString()));
        var description = "v=0\r\no=- 1 1 IN IP4 192.0.2.1\r\ns=Media\r\n" +
            "c=IN IP4 192.0.2.1\r\nt=0 0\r\n" + lines.Replace("|", "\r\n", StringComparison.Ordinal) + "\r\n";
        if (error is null)
        {
            _ = endpoint.ReadPublicRtpSessionDescription(description);
            return;
        }
        var failure = await Assert.That(() => endpoint.ReadPublicRtpSessionDescription(description))
            .Throws<RegistryException>();
        await Assert.That(failure!.Diagnostic.Path).IsEqualTo("/protocoloptions/sessiondescription");
        await Assert.That(failure.Diagnostic.Message).Contains(error);
    }

    [Test]
    [Arguments("m=video 5008 RTP/AVP 96\r\na=rtpmap:96 H264/90000", "SRTP profile")]
    [Arguments("m=audio 5008 RTP/SAVP 19", "unknown")]
    [Arguments("a=key-mgmt:mikey fixture", "inline crypto")]
    [Arguments("a=crypto:1 AES_CM_128_HMAC_SHA1_80 inline:fixture", "inline crypto")]
    public async Task ProtectedRtpChecksEverySectionBeforeKeyProvisioning(string extra, string expected)
    {
        var endpoint = EndpointDefinition.MaterializeMedia(ValidEndpoint("RTP/2", "consumer"));
        var description = "v=0\r\no=- 1 1 IN IP4 192.0.2.1\r\ns=Studio\r\nc=IN IP4 192.0.2.1\r\nt=0 0\r\n" +
            "m=audio 5004 RTP/SAVP 0\r\na=sendonly\r\na=rtcp:5005 IN IP4 192.0.2.2\r\n";
        var calls = 0;
        bool Deny(IReadOnlyList<MediaRtpPayloadMapping> mappings)
        {
            calls++;
            return mappings.Single().Rtcp?.Connection?.Host != "192.0.2.2";
        }
        var invalid = await Assert.That(() => endpoint.AuthorizeProtectedRtpSession(description + extra + "\r\n", Deny))
            .Throws<RegistryException>();
        await Assert.That(invalid!.Diagnostic.Message).Contains(expected);
        await Assert.That(calls).IsZero();
        await Assert.That(() => endpoint.AuthorizeProtectedRtpSession(description, Deny)).Throws<UnauthorizedAccessException>();
        await Assert.That(calls).IsEqualTo(1);
    }

    [Test]
    public async Task WhipRejectsAnEnabledClearOfferSectionEvenWhenTheAnswerDropsIt()
    {
        var producer = EndpointDefinition.MaterializeMedia(Endpoint("WebRTC", "producer",
            """{"signaling":"WHIP/RFC9725","audiocodec":"none"}"""));
        const string header = "v=0\r\no=- 1 1 IN IP4 192.0.2.1\r\ns=Studio\r\nc=IN IP4 192.0.2.1\r\nt=0 0\r\n" +
            "m=video 5004 UDP/TLS/RTP/SAVPF 96\r\na=rtpmap:96 H264/90000\r\n";
        var session = new MediaWhipSession(new("https://media.example/session"),
            Encoding.ASCII.GetBytes(header + "a=recvonly\r\n"), null);
        var offer = Encoding.ASCII.GetBytes(header + "a=sendonly\r\nm=audio 5008 RTP/AVP 0\r\na=sendonly\r\n");
        var invalid = await Assert.That(() => MediaWhipSignaling.ReadReceivingMappings(producer, session, offer))
            .Throws<RegistryException>();
        await Assert.That(invalid!.Diagnostic.Message).Contains("DTLS-SRTP");
    }

    [Test]
    public async Task RtpDescriptionRetainsMediaOrderEvenWhenPayloadNumbersRepeat()
    {
        var endpoint = EndpointDefinition.MaterializeMedia(ValidEndpoint("RTP/2", "consumer"));
        var mappings = endpoint.ReadPublicRtpSessionDescription("""
            v=0
            o=- 1 1 IN IP4 192.0.2.1
            s=Media
            c=IN IP4 192.0.2.1
            t=0 0
            m=audio 5006 RTP/AVP 96 0
            a=sendonly
            a=rtpmap:96 opus/48000/2
            a=rtcp:5007 IN IP4 192.0.2.2
            m=video 5004 RTP/AVP 96
            c=IN IP4 239.1.2.3/16/2
            c=IN IP6 ff15::abcd/3
            a=rtpmap:96 H264/90000
            a=fmtp:96 profile-level-id=42e01f;packetization-mode=1
            a=rtcp-mux
            """);
        await Assert.That(mappings.Count).IsEqualTo(3);
        await Assert.That(WithoutConnections(mappings[0])).IsEqualTo(new MediaRtpPayloadMapping(0, "audio", 5006, "RTP/AVP",
            false, 96, "opus", 48_000, "2", null));
        await Assert.That(WithoutConnections(mappings[1])).IsEqualTo(new MediaRtpPayloadMapping(0, "audio", 5006, "RTP/AVP",
            false, 0, "PCMU", 8_000, "1", null));
        await Assert.That(WithoutConnections(mappings[2])).IsEqualTo(new MediaRtpPayloadMapping(1, "video", 5004, "RTP/AVP",
            true, 96, "H264", 90_000, null, "profile-level-id=42e01f;packetization-mode=1"));
        await Assert.That(mappings[0].Connections.Single()).IsEqualTo(new MediaRtpConnection("IP4", "192.0.2.1", null, null));
        await Assert.That(mappings[0].Rtcp).IsEqualTo(new MediaRtcpEndpoint(5007, new("IP4", "192.0.2.2", null, null)));
        await Assert.That(mappings[0].AdvertisesRtcpMultiplexing).IsFalse();
        await Assert.That(mappings[2].Rtcp).IsNull();
        await Assert.That(mappings[2].AdvertisesRtcpMultiplexing).IsTrue();
        await Assert.That(mappings[2].Connections.SequenceEqual([
            new MediaRtpConnection("IP4", "239.1.2.3", 16, 2),
            new MediaRtpConnection("IP6", "ff15::abcd", null, 3)])).IsTrue();

        static MediaRtpPayloadMapping WithoutConnections(MediaRtpPayloadMapping mapping) =>
            new(mapping.MediaSectionIndex, mapping.MediaKind, mapping.Port, mapping.Profile, mapping.CanReceive,
                mapping.PayloadType, mapping.Encoding, mapping.ClockRate, mapping.EncodingParameters, mapping.FormatParameters);
    }

    [Test]
    [Arguments("", "requires a media or session connection")]
    [Arguments("c=IN IP6 192.0.2.1\n", "declared address type")]
    [Arguments("c=IN IP4 239.1.2.3\n", "requires a valid TTL")]
    [Arguments("c=IN IP4 192.0.2.1/16\n", "must not include multicast parameters")]
    public async Task RtpDescriptionRejectsMissingOrInvalidMediaConnections(string line, string error)
    {
        var endpoint = EndpointDefinition.MaterializeMedia(ValidEndpoint("RTP/2", "consumer"));
        var sdp = "v=0\no=- 1 1 IN IP4 192.0.2.1\ns=Media\nt=0 0\nm=audio 5006 RTP/AVP 0\n" + line;
        var failure = await Assert.That(() => endpoint.ReadPublicRtpSessionDescription(sdp)).Throws<RegistryException>();
        await Assert.That(failure!.Diagnostic.Message).Contains(error);
    }

    [Test]
    [Arguments("RTSP/1.0", "rtsp")]
    [Arguments("RTSP/2.0", "rtsps")]
    public async Task RtspDescribeUsesTheSelectedNativeVersionAndExactRequestTarget(string protocol, string scheme)
    {
        var target = scheme + "://media.example.test/live%2Ftrack?view=one%2Btwo";
        var endpoint = EndpointDefinition.MaterializeMedia(Endpoint(protocol, "consumer",
            "{\"endpoints\":[{\"uri\":\"" + target + "\"}]}"));
        var request = MediaRtspSignaling.CreateDescribeRequest(endpoint, 0, 7, uri => uri.OriginalString == target);
        await Assert.That(Encoding.ASCII.GetString(request)).IsEqualTo(
            $"DESCRIBE {target} {protocol}\r\nCSeq: 7\r\nAccept: application/sdp\r\n\r\n");
    }

    [Test]
    public async Task RtspAnnounceUsesExactSdpBytesAndTheirByteLength()
    {
        var endpoint = EndpointDefinition.MaterializeMedia(ValidEndpoint("RTSP/1.0", "producer"));
        var sdp = "v=0\r\ns=Caf\u00e9\r\n"u8.ToArray();
        var request = MediaRtspSignaling.CreateAnnounceRequest(endpoint, 0, 9, sdp,
            uri => uri.AbsoluteUri == "rtsp://media.example.test/live");
        var expectedHeaders = FormattableString.Invariant(
            $"ANNOUNCE rtsp://media.example.test/live RTSP/1.0\r\nCSeq: 9\r\nContent-Type: application/sdp\r\nContent-Length: {sdp.Length}\r\n\r\n");
        await Assert.That(Encoding.ASCII.GetString(request, 0, expectedHeaders.Length)).IsEqualTo(expectedHeaders);
        await Assert.That(request.AsSpan(expectedHeaders.Length).SequenceEqual(sdp)).IsTrue();
    }

    [Test]
    [Arguments("RTSP/1.0", "Content-Location: rtsp://media.example.test/other/\r\nContent-Base: rtsp://media.example.test/stream/\r\n", "rtsp://media.example.test/stream/")]
    [Arguments("RTSP/2.0", "Content-Location: rtsp://media.example.test/other/\r\n", "rtsp://media.example.test/other/")]
    [Arguments("RTSP/1.0", "Content-Location: archive.sdp\r\n", "rtsp://media.example.test/live")]
    [Arguments("RTSP/2.0", "Content-Location: archive.sdp\r\n", "rtsp://media.example.test/archive.sdp")]
    [Arguments("RTSP/2.0", "Content-Location: archive/\r\n", "rtsp://media.example.test/archive/")]
    [Arguments("RTSP/2.0", "Content-Location: *\r\n", "rtsp://media.example.test/*")]
    [Arguments("RTSP/2.0", "Content-Base: rtsp://media.example.test/stream/\r\nContent-Location: archive/\r\n", "rtsp://media.example.test/stream/")]
    public async Task RtspDescribeChecksResponseAndPreservesSdpAndControlBase(string protocol, string headers, string expectedBase)
    {
        var endpoint = EndpointDefinition.MaterializeMedia(ValidEndpoint(protocol, "consumer"));
        const string sdp = "v=0\r\ns=Caf\u00e9\r\n";
        var response = Encoding.UTF8.GetBytes(FormattableString.Invariant(
            $"{protocol} 200 OK\r\ncseq: 12\r\nContent-Type: application/sdp\r\nContent-Length: {Encoding.UTF8.GetByteCount(sdp)}\r\n{headers}\r\n{sdp}"));
        var result = MediaRtspSignaling.ReadDescribeResponse(endpoint, 0, 12, response);
        Array.Clear(response);
        await Assert.That(result.ContentBase.AbsoluteUri).IsEqualTo(expectedBase);
        await Assert.That(Encoding.UTF8.GetString(result.Sdp.Span)).IsEqualTo(sdp);
    }

    [Test]
    [Arguments("//user@media.example.test/archive/")]
    [Arguments("//[fe80::1%25eth0]/archive/")]
    [Arguments("archive/#fragment")]
    public async Task RtspTwoDescribeRejectsAnUnusableRelativeControlBase(string location)
    {
        var endpoint = EndpointDefinition.MaterializeMedia(ValidEndpoint("RTSP/2.0", "consumer"));
        var response = Encoding.ASCII.GetBytes("RTSP/2.0 200 OK\r\nCSeq: 12\r\nContent-Type: application/sdp\r\n" +
            $"Content-Length: 5\r\nContent-Location: {location}\r\n\r\nv=0\r\n");
        await Assert.That(() => MediaRtspSignaling.ReadDescribeResponse(endpoint, 0, 12, response))
            .Throws<InvalidDataException>();
    }

    [Test]
    [Arguments("RTSP/1.0 200 OK", "CSeq: 12\r\nContent-Length: 5")]
    [Arguments("RTSP/2.0 302 Found", "CSeq: 12\r\nContent-Length: 5")]
    [Arguments("RTSP/2.0 200 OK", "CSeq: 11\r\nContent-Length: 5")]
    [Arguments("RTSP/2.0 200 OK", "CSeq: 12\r\ncseq: 12\r\nContent-Length: 5")]
    [Arguments("RTSP/2.0 200 OK", "CSeq: 12\r\nContent-Length: 6")]
    [Arguments("RTSP/2.0 200 OK", "CSeq: 12\r\nContent-Length: 4")]
    [Arguments("RTSP/2.0 200 OK", "CSeq: 12\r\nContent-Length: 5\r\nContent-Type: application/sdp")]
    [Arguments("RTSP/2.0 200 OK", "CSeq: 12\r\nContent-Length: 5\r\nContent-Encoding: gzip")]
    [Arguments("RTSP/2.0 200 OK", "CSeq: 12\r\nContent-Length: 5\r\nTransfer-Encoding: chunked")]
    [Arguments("RTSP/2.0 200 OK", "CSeq: 12\r\nContent-Length: 5\r\nContent-Base: https://media.example.test/sdp")]
    public async Task RtspDescribeRejectsMismatchedOrIncompleteResponses(string status, string headers)
    {
        var endpoint = EndpointDefinition.MaterializeMedia(ValidEndpoint("RTSP/2.0", "consumer"));
        var response = Encoding.ASCII.GetBytes($"{status}\r\nContent-Type: application/sdp\r\n{headers}\r\n\r\nv=0\r\n");
        await Assert.That(() => MediaRtspSignaling.ReadDescribeResponse(endpoint, 0, 12, response))
            .Throws<InvalidDataException>();
    }

    [Test]
    [Arguments("; profile=\"a;b\"", true)]
    [Arguments("; profile=one; PROFILE=two", false)]
    [Arguments("; profile", false)]
    public async Task RtspDescribeChecksSdpMediaTypeParameterSyntax(string parameters, bool accepted)
    {
        var endpoint = EndpointDefinition.MaterializeMedia(ValidEndpoint("RTSP/2.0", "consumer"));
        var response = Encoding.ASCII.GetBytes("RTSP/2.0 200 OK\r\nCSeq: 12\r\nContent-Type: application/sdp" +
            parameters + "\r\nContent-Length: 5\r\n\r\nv=0\r\n");
        if (accepted)
        {
            var result = MediaRtspSignaling.ReadDescribeResponse(endpoint, 0, 12, response);
            await Assert.That(result.Sdp.Span.SequenceEqual("v=0\r\n"u8)).IsTrue();
        }
        else
        {
            await Assert.That(() => MediaRtspSignaling.ReadDescribeResponse(endpoint, 0, 12, response))
                .Throws<InvalidDataException>();
        }
    }

    [Test]
    [Arguments(65_536, 0, true)]
    [Arguments(65_537, 0, false)]
    [Arguments(5, 16_384, false)]
    public async Task RtspDescribeEnforcesBodyAndHeaderBounds(int bodyLength, int extraHeaderBytes, bool valid)
    {
        var endpoint = EndpointDefinition.MaterializeMedia(ValidEndpoint("RTSP/2.0", "consumer"));
        var response = Encoding.ASCII.GetBytes(FormattableString.Invariant(
            $"RTSP/2.0 200 OK\r\nCSeq: 12\r\nContent-Type: application/sdp\r\nContent-Length: {bodyLength}\r\nX-Test: {new string('x', extraHeaderBytes)}\r\n\r\n{new string('a', bodyLength)}"));
        if (valid)
        {
            var result = MediaRtspSignaling.ReadDescribeResponse(endpoint, 0, 12, response);
            await Assert.That(result.Sdp.Length).IsEqualTo(bodyLength);
        }
        else
        {
            await Assert.That(() => MediaRtspSignaling.ReadDescribeResponse(endpoint, 0, 12, response))
                .Throws<InvalidDataException>();
        }
    }

    [Test]
    [Arguments("RTSP/1.0")]
    [Arguments("RTSP/2.0")]
    public async Task RtspDescribeControlsResolveTracksIndependentlyOfAggregateControl(string protocol)
    {
        var endpoint = EndpointDefinition.MaterializeMedia(ValidEndpoint(protocol, "consumer"));
        var baseUri = new Uri("rtsps://media.example.test/live/index.sdp");
        var result = MediaRtspSignaling.ReadDescribeControls(endpoint, baseUri, """
            v=0
            a=control:../aggregate
            m=video 0 RTP/AVP 96
            a=control:track%2F1
            m=audio 0 RTP/AVP 0
            a=control:rtsps://audio.example.test/live?track=2
            """u8.ToArray());
        await Assert.That(result.AggregateUri!.AbsoluteUri).IsEqualTo("rtsps://media.example.test/aggregate");
        await Assert.That(result.TrackUris.Select(static uri => uri!.AbsoluteUri).SequenceEqual(
            ["rtsps://media.example.test/live/track%2F1", "rtsps://audio.example.test/live?track=2"])).IsTrue();
    }

    [Test]
    [Arguments("RTSP/1.0", false)]
    [Arguments("RTSP/2.0", true)]
    public async Task RtspDescribeControlsKeepTheBaseForWildcardAndOnlyApplyPinnedSingleTrackFallback(string protocol, bool fallback)
    {
        var endpoint = EndpointDefinition.MaterializeMedia(ValidEndpoint(protocol, "consumer"));
        var baseUri = new Uri("rtsp://media.example.test/live?key=one");
        var result = MediaRtspSignaling.ReadDescribeControls(endpoint, baseUri,
            "v=0\r\na=control:*\r\nm=video 0 RTP/AVP 96\r\n"u8.ToArray());
        await Assert.That(result.AggregateUri).IsEqualTo(baseUri);
        await Assert.That(result.TrackUris.Single()).IsEqualTo(fallback ? baseUri : null);
    }

    [Test]
    [Arguments("m=video 0 RTP/AVP 96\nm=audio 0 RTP/AVP 0\na=control:track2")]
    [Arguments("m=video 0 RTP/AVP 96\na=control:*")]
    [Arguments("m=video 0 RTP/AVP 96\na=control:track1\na=control:track2")]
    [Arguments("m=video 0 RTP/AVP 96\na=control:track1#fragment")]
    [Arguments("m=video 0 RTP/AVP 96\na=control://user@media.example.test/track1")]
    public async Task RtspDescribeControlsRejectAmbiguousMissingOrInvalidTrackTargets(string tracks)
    {
        var endpoint = EndpointDefinition.MaterializeMedia(ValidEndpoint("RTSP/2.0", "consumer"));
        var bytes = Encoding.ASCII.GetBytes("v=0\na=control:*\n" + tracks);
        await Assert.That(() => MediaRtspSignaling.ReadDescribeControls(endpoint,
            new Uri("rtsp://media.example.test/live"), bytes)).Throws<InvalidDataException>();
    }

    [Test]
    public async Task RtspTransportStreamRecordingUsesOnlyWholePacketsAndStaticPayload33()
    {
        var producer = EndpointDefinition.MaterializeMedia(Endpoint("RTSP/1.0", "producer",
            """{"streamformat":"rtp-mpegts","audiocodec":"AAC","videocodec":"none"}"""));
        var program = new byte[376];
        program[0] = program[188] = 0x47;
        var output = new byte[12 + 375];
        var written = producer.WriteRtspMpegTsRtpPacket(program, output, 0x1234, 90000, 0x11223344, true);
        await Assert.That(written).IsEqualTo(200);
        await Assert.That(Convert.ToHexString(output.AsSpan(0, 12))).IsEqualTo("80A1123400015F9011223344");
        await Assert.That(output.AsSpan(12, 188).SequenceEqual(program.AsSpan(0, 188))).IsTrue();
        await Assert.That(() => producer.WriteRtspMpegTsRtpPacket(program.AsSpan(1), output, 1, 0, 1, false))
            .Throws<ArgumentException>();
        var elementary = EndpointDefinition.MaterializeMedia(ValidEndpoint("RTSP/1.0", "producer"));
        await Assert.That(() => elementary.WriteRtspMpegTsRtpPacket(program, output, 1, 0, 1, false))
            .Throws<RegistryException>();
    }

    [Test]
    public async Task RtspPublisherSendsAudioDecodableByAnIndependentFfmpegListener() =>
        await VerifyRtspRecordingAsync(null);

    private static async Task VerifyRtspRecordingAsync(byte[]? program)
    {
        var executable = Environment.GetEnvironmentVariable("XREGISTRY_TEST_FFMPEG");
        if (string.IsNullOrEmpty(executable))
        {
            throw new TUnit.Core.Exceptions.SkipTestException("Set XREGISTRY_TEST_FFMPEG to run independent RTSP interoperability.");
        }

        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        var target = FormattableString.Invariant($"rtsp://127.0.0.1:{port}/live/stream");
        var carriage = program is null ? "rtp" : "rtp-mpegts";
        var audio = program is null ? "PCMU" : "AAC";
        var endpoint = EndpointDefinition.MaterializeMedia(Endpoint("RTSP/1.0", "producer",
            $$$"""{"endpoints":[{"uri":"{{{target}}}"}],"videocodec":"none","audiocodec":"{{{audio}}}","streamformat":"{{{carriage}}}"}"""));
        _ = endpoint.ValidateMediaInput(carriage, [], [audio], static input => input is
            { StreamFormat: "rtp", AudioCodec: "PCMU" } or { StreamFormat: "rtp-mpegts", AudioCodec: "AAC" });
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            CreateNoWindow = true
        };
        foreach (var argument in new[] { "-nostdin", "-hide_banner", "-loglevel", "error", "-rtsp_flags", "listen",
            "-listen_timeout", "10", "-analyzeduration", program is null ? "0" : "200000",
            "-probesize", program is null ? "32" : "8192", "-i", target,
            "-map", "0:a:0", "-frames:a", "1", "-c:a", "pcm_s16le", "-f", "s16le", "pipe:1" })
        {
            start.ArgumentList.Add(argument);
        }
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var peer = Process.Start(start) ?? throw new InvalidOperationException("FFmpeg did not start.");
        var stderr = peer.StandardError.ReadToEndAsync();
        try
        {
            while (!IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners()
                .Any(item => item.Port == port && IPAddress.IsLoopback(item.Address)))
            {
                if (peer.HasExited) { throw new InvalidOperationException("The RTSP listener exited: " + await stderr); }
                await Task.Delay(20, deadline.Token);
            }
            using var client = new TcpClient(AddressFamily.InterNetwork);
            await client.ConnectAsync(IPAddress.Loopback, port, deadline.Token);
            using var stream = client.GetStream();
            var track = new Uri(target + "/streamid=0");
            var description = program is null ? "m=audio 0 RTP/AVP 0\r\n" : "m=video 0 RTP/AVP 33\r\na=rtpmap:33 MP2T/90000\r\n";
            var sdp = "v=0\r\no=- 1 1 IN IP4 127.0.0.1\r\ns=Fixture\r\nc=IN IP4 127.0.0.1\r\nt=0 0\r\n" +
                description + $"a=control:{track.AbsoluteUri}\r\n";
            using var reply = new StreamReader(stream, Encoding.ASCII);
            bool Authorized(Uri uri) => uri.OriginalString == target || uri == track;
            _ = await ExchangeAsync(MediaRtspSignaling.CreateAnnounceRequest(endpoint, 0, 1, Encoding.ASCII.GetBytes(sdp), Authorized), 1);
            var setup = await ExchangeAsync(MediaRtspSignaling.CreatePublisherInterleavedSetupRequest(endpoint, track, 2,
                0, 1, null, Authorized), 2);
            var selected = MediaRtspSignaling.ReadPublisherInterleavedSetupResponse(2, setup);
            await Assert.That(selected.RtpChannel).IsEqualTo((byte)0);
            await Assert.That(selected.RtcpChannel).IsEqualTo((byte)1);
            _ = await ExchangeAsync(MediaRtspSignaling.CreatePublisherRecordRequest(endpoint, new Uri(target), 3,
                selected.SessionId, Authorized), 3);
            var samples = new byte[program is null ? 320 : 2048];
            var read = peer.StandardOutput.BaseStream.ReadExactlyAsync(samples, deadline.Token).AsTask();
            var packet = new byte[12 + (program is null ? 160 : 7 * 188)];
            packet[0] = 0x80;
            BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(8), 0x11223344);
            packet.AsSpan(12).Fill(0x80);
            var frame = new byte[4 + packet.Length];
            var offset = 0;
            for (ushort sequence = 1; !read.IsCompleted && (program is null ? sequence <= 16 : offset < program.Length); sequence++)
            {
                var length = packet.Length;
                if (program is null)
                {
                    BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(2), sequence);
                    BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(4), (uint)(sequence - 1) * 160);
                }
                else
                {
                    length = endpoint.WriteRtspMpegTsRtpPacket(program.AsSpan(offset), packet, sequence,
                        (uint)(sequence - 1) * 1800, 0x11223344, false);
                    offset += length - 12;
                }
                var count = MediaRtspSignaling.WriteInterleavedPacket(selected.RtpChannel, packet.AsSpan(0, length), frame);
                await stream.WriteAsync(frame.AsMemory(0, count), deadline.Token);
                await Task.WhenAny(read, Task.Delay(20, deadline.Token));
            }
            await read;
            if (program is null)
            {
                var matchedSamples = 0;
                for (var index = 0; index < samples.Length; index += 2)
                {
                    if (BinaryPrimitives.ReadInt16LittleEndian(samples.AsSpan(index)) == 32124) { matchedSamples++; }
                }
                await Assert.That(matchedSamples).IsEqualTo(160);
            }
            else { await Assert.That(samples.Any(static sample => sample != 0)).IsTrue(); }
            client.Close();
            await peer.WaitForExitAsync(deadline.Token);
            await Assert.That(peer.ExitCode).IsEqualTo(0);

            async Task<byte[]> ExchangeAsync(byte[] request, int cseq)
            {
                await stream.WriteAsync(request, deadline.Token);
                var status = await reply.ReadLineAsync(deadline.Token);
                for (var blank = 0; cseq > 1 && status == "" && blank < 4; blank++)
                {
                    status = await reply.ReadLineAsync(deadline.Token);
                }
                if (status != "RTSP/1.0 200 OK") { throw new IOException($"Unexpected RTSP status for CSeq {cseq}: {status}"); }
                var headers = new List<string>();
                while (true)
                {
                    var header = await reply.ReadLineAsync(deadline.Token) ??
                        throw new InvalidDataException("FFmpeg closed the RTSP reply before the end of its headers.");
                    if (header.Length == 0) { break; }
                    headers.Add(header);
                }
                await Assert.That(headers.Single(static field => field.StartsWith("CSeq:", StringComparison.OrdinalIgnoreCase)))
                    .IsEqualTo(FormattableString.Invariant($"CSeq: {cseq}"));
                return Encoding.ASCII.GetBytes(status + "\r\n" + string.Join("\r\n", headers) + "\r\n\r\n");
            }
        }
        catch (IOException exception)
        {
            if (!peer.HasExited) { peer.Kill(); }
            await peer.WaitForExitAsync();
            throw new InvalidOperationException("FFmpeg did not complete the RTSP exchange: " + await stderr, exception);
        }
        finally
        {
            if (!peer.HasExited) { peer.Kill(); }
            await peer.WaitForExitAsync();
            _ = await stderr;
        }
    }

    [Test]
    public async Task RtspPlaybackReceivesPcmuFromAnIndependentMediaMtxServer()
    {
        var executable = Environment.GetEnvironmentVariable("XREGISTRY_TEST_MEDIAMTX");
        var ffmpeg = Environment.GetEnvironmentVariable("XREGISTRY_TEST_FFMPEG");
        if (string.IsNullOrEmpty(executable) || string.IsNullOrEmpty(ffmpeg))
        {
            throw new TUnit.Core.Exceptions.SkipTestException("Set XREGISTRY_TEST_MEDIAMTX and XREGISTRY_TEST_FFMPEG for independent RTSP playback.");
        }

        var reservation = new TcpListener(IPAddress.Loopback, 0);
        reservation.Start();
        var port = ((IPEndPoint)reservation.LocalEndpoint).Port;
        reservation.Stop();
        var target = FormattableString.Invariant($"rtsp://127.0.0.1:{port}/fixture");
        var directory = Directory.CreateTempSubdirectory("xregistry-mediamtx-");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        try
        {
            var config = Path.Combine(directory.FullName, "mediamtx.yml");
            await File.WriteAllTextAsync(config, FormattableString.Invariant($"""
                logDestinations: [stdout]
                rtspAddress: 127.0.0.1:{port}
                rtspTransports: [tcp]
                rtmp: false
                hls: false
                webrtc: false
                srt: false
                moq: false
                paths:
                  fixture:
                    source: publisher
                """), deadline.Token);
            using var server = StartPeer(executable, [config], redirectOutput: true);
            var serverError = server.StandardError.ReadToEndAsync();
            try
            {
                while (!IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners()
                    .Any(item => item.Port == port && IPAddress.IsLoopback(item.Address)))
                {
                    if (server.HasExited) { throw new InvalidOperationException("The RTSP server exited early: " + await serverError); }
                    await Task.Delay(20, deadline.Token);
                }
                using var publisher = StartPeer(ffmpeg, ["-nostdin", "-hide_banner", "-loglevel", "error", "-re",
                    "-f", "lavfi", "-i", "aevalsrc=0.5:s=8000", "-c:a", "pcm_mulaw", "-f", "rtsp",
                    "-rtsp_transport", "tcp", target], redirectOutput: false);
                var publisherError = publisher.StandardError.ReadToEndAsync();
                try
                {
                    await WaitForServerLineAsync("is publishing to path 'fixture'");
                    var endpoint = EndpointDefinition.MaterializeMedia(Endpoint("RTSP/1.0", "consumer",
                        "{\"endpoints\":[{\"uri\":\"" + target + "\"}]}"));
                    using var client = new TcpClient(AddressFamily.InterNetwork);
                    await client.ConnectAsync(IPAddress.Loopback, port, deadline.Token);
                    using var stream = client.GetStream();
                    bool Authorized(Uri uri) => uri.Scheme == "rtsp" && uri.Host == "127.0.0.1" &&
                        uri.Port == port && (uri.AbsolutePath == "/fixture" ||
                            uri.AbsolutePath.StartsWith("/fixture/", StringComparison.Ordinal));
                    var wire = await ExchangeAsync(MediaRtspSignaling.CreateDescribeRequest(endpoint, 0, 1, Authorized));
                    var description = MediaRtspSignaling.ReadDescribeResponse(endpoint, 0, 1, wire);
                    var controls = MediaRtspSignaling.ReadDescribeControls(endpoint, description.ContentBase, description.Sdp, deadline.Token);
                    var track = controls.TrackUris.Single() ?? throw new InvalidDataException("MediaMTX did not declare its track.");
                    wire = await ExchangeAsync(MediaRtspSignaling.CreatePlaybackInterleavedSetupRequest(endpoint, track, 2,
                        0, 1, null, Authorized));
                    var selected = MediaRtspSignaling.ReadPlaybackInterleavedSetupResponse(endpoint, 2, wire);
                    var playTarget = controls.AggregateUri ?? new Uri(target);
                    wire = await ExchangeAsync(MediaRtspSignaling.CreatePlaybackPlayRequest(endpoint, playTarget,
                        3, selected.SessionId, Authorized));
                    _ = MediaRtspSignaling.ReadPlaybackPlayResponse(endpoint, 3, selected.SessionId, wire);
                    var first = await ReadPcmuAsync();
                    wire = await ExchangeAsync(MediaRtspSignaling.CreatePlaybackPauseRequest(endpoint, playTarget,
                        4, selected.SessionId, Authorized), allowInterleaved: true);
                    _ = MediaRtspSignaling.ReadPlaybackPauseResponse(endpoint, 4, selected.SessionId, wire);
                    wire = await ExchangeAsync(MediaRtspSignaling.CreateKeepAliveRequest(endpoint, playTarget,
                        5, selected.SessionId, Authorized));
                    MediaRtspSignaling.ValidateKeepAliveResponse(endpoint, 5, selected.SessionId, wire);
                    wire = await ExchangeAsync(MediaRtspSignaling.CreatePlaybackPlayRequest(endpoint, playTarget,
                        6, selected.SessionId, Authorized));
                    _ = MediaRtspSignaling.ReadPlaybackPlayResponse(endpoint, 6, selected.SessionId, wire);
                    var resumed = await ReadPcmuAsync();
                    await Assert.That(resumed.Sequence).IsNotEqualTo(first.Sequence);
                    await ExpectSenderReportAsync(resumed.Ssrc);
                    wire = await ExchangeAsync(MediaRtspSignaling.CreateTeardownRequest(endpoint, playTarget,
                        7, selected.SessionId, Authorized), allowInterleaved: true);
                    MediaRtspSignaling.ValidateTeardownResponse(endpoint, 7, selected.SessionId, wire);

                    async Task<(ushort Sequence, uint Ssrc)> ReadPcmuAsync()
                    {
                        for (var index = 0; index < 32; index++)
                        {
                            var (channel, packet) = await ReadPacketAsync();
                            if (channel != selected.RtpChannel) { continue; }
                            await Assert.That(packet.Length).IsGreaterThan(12);
                            await Assert.That(packet.Span[0]).IsEqualTo((byte)0x80);
                            await Assert.That(packet.Span[1] & 0x7f).IsEqualTo(0);
                            await Assert.That(packet.Span[12..].IndexOfAnyExcept((byte)0x8f)).IsEqualTo(-1);
                            return (BinaryPrimitives.ReadUInt16BigEndian(packet.Span[2..]),
                                BinaryPrimitives.ReadUInt32BigEndian(packet.Span[8..]));
                        }
                        throw new InvalidDataException("MediaMTX did not deliver PCMU on the selected RTP channel.");
                    }

                    async Task ExpectSenderReportAsync(uint ssrc)
                    {
                        for (var index = 0; index < 512; index++)
                        {
                            var (channel, packet) = await ReadPacketAsync();
                            if (channel != selected.RtcpChannel) { continue; }
                            var remaining = packet;
                            while (remaining.Length >= 4)
                            {
                                var size = 4 * (BinaryPrimitives.ReadUInt16BigEndian(remaining.Span[2..]) + 1);
                                if (size > remaining.Length || (remaining.Span[0] >> 6) != 2)
                                {
                                    throw new InvalidDataException("MediaMTX sent malformed RTCP on the selected channel.");
                                }
                                if (remaining.Span[1] == 200)
                                {
                                    await Assert.That(size).IsGreaterThanOrEqualTo(28);
                                    await Assert.That(BinaryPrimitives.ReadUInt32BigEndian(remaining.Span[4..])).IsEqualTo(ssrc);
                                    return;
                                }
                                remaining = remaining[size..];
                            }
                        }
                        throw new InvalidDataException("MediaMTX did not deliver an RTCP Sender Report for the RTP stream.");
                    }

                    async Task<(byte Channel, ReadOnlyMemory<byte> Packet)> ReadPacketAsync()
                    {
                        var marker = new byte[1];
                        await stream.ReadExactlyAsync(marker, deadline.Token);
                        var frame = await ReadFrameAsync(marker[0]);
                        if (!MediaRtspSignaling.TryReadInterleavedPacket(frame, out var channel, out var packet, out var consumed) ||
                            consumed != frame.Length)
                        {
                            throw new InvalidDataException("MediaMTX sent an incomplete interleaved frame.");
                        }
                        return (channel, packet);
                    }

                    async Task<byte[]> ReadFrameAsync(byte marker)
                    {
                        if (marker != (byte)'$') { throw new InvalidDataException("Expected an RTSP interleaved frame."); }
                        var header = new byte[4];
                        header[0] = marker;
                        await stream.ReadExactlyAsync(header.AsMemory(1), deadline.Token);
                        var frame = new byte[4 + BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(2))];
                        header.CopyTo(frame, 0);
                        await stream.ReadExactlyAsync(frame.AsMemory(4), deadline.Token);
                        return frame;
                    }

                    async Task<byte[]> ExchangeAsync(byte[] request, bool allowInterleaved = false)
                    {
                        await stream.WriteAsync(request, deadline.Token);
                        using var reply = new MemoryStream();
                        var octet = new byte[1];
                        for (var waiting = 0; ; waiting++)
                        {
                            await stream.ReadExactlyAsync(octet, deadline.Token);
                            if (octet[0] != (byte)'$') { break; }
                            if (!allowInterleaved || waiting >= 32)
                            {
                                throw new InvalidDataException("Unexpected RTP or RTCP before the RTSP reply.");
                            }
                            _ = await ReadFrameAsync(octet[0]);
                        }
                        reply.WriteByte(octet[0]);
                        uint suffix = octet[0];
                        do
                        {
                            if (reply.Length >= 16_384) { throw new InvalidDataException("MediaMTX response headers are too large."); }
                            await stream.ReadExactlyAsync(octet, deadline.Token);
                            reply.WriteByte(octet[0]);
                            suffix = (suffix << 8) | octet[0];
                        } while (suffix != 0x0d0a0d0a);
                        var headers = Encoding.ASCII.GetString(reply.GetBuffer(), 0, (int)reply.Length)
                            .Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
                        const string lengthField = "Content-Length:";
                        var length = headers.SingleOrDefault(line => line.StartsWith(lengthField, StringComparison.OrdinalIgnoreCase));
                        if (length is not null)
                        {
                            if (!int.TryParse(length.AsSpan(lengthField.Length), out var size) || size is < 0 or > 65_536)
                            {
                                throw new InvalidDataException("MediaMTX response has an invalid body length.");
                            }
                            var body = new byte[size];
                            await stream.ReadExactlyAsync(body, deadline.Token);
                            reply.Write(body);
                        }
                        return reply.ToArray();
                    }
                }
                finally
                {
                    if (!publisher.HasExited) { publisher.Kill(); }
                    await publisher.WaitForExitAsync();
                    _ = await publisherError;
                }

                async Task WaitForServerLineAsync(string marker)
                {
                    var observed = new List<string>();
                    try
                    {
                        while (await server.StandardOutput.ReadLineAsync(deadline.Token) is { } line)
                        {
                            if (line.Contains(marker, StringComparison.Ordinal)) { return; }
                            observed.Add(line);
                        }
                    }
                    catch (OperationCanceledException exception) when (deadline.IsCancellationRequested)
                    {
                        throw new InvalidOperationException("MediaMTX did not report the expected readiness: " +
                            string.Join("\n", observed), exception);
                    }
                    throw new InvalidOperationException("The RTSP server exited early: " + await serverError);
                }
            }
            finally
            {
                if (!server.HasExited) { server.Kill(); }
                await server.WaitForExitAsync();
                _ = await serverError;
            }
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static Process StartPeer(string path, string[] arguments, bool redirectOutput)
    {
        var start = new ProcessStartInfo(path)
        {
            UseShellExecute = false,
            RedirectStandardOutput = redirectOutput,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var argument in arguments) { start.ArgumentList.Add(argument); }
        return Process.Start(start) ?? throw new InvalidOperationException("The independent media fixture did not start.");
    }

    [Test]
    public Task RtspTwoRejectsIncompleteSetupFromIndependentGStreamer() => ExerciseGStreamerAsync(modern: true);

    [Test]
    public Task RtspLegacyUdpPlaybackReceivesPcmuFromIndependentGStreamer() => ExerciseGStreamerAsync(modern: false);

    private static async Task ExerciseGStreamerAsync(bool modern)
    {
        var executable = Environment.GetEnvironmentVariable("XREGISTRY_TEST_GSTREAMER_PYTHON");
        if (string.IsNullOrEmpty(executable))
        {
            throw new TUnit.Core.Exceptions.SkipTestException("Set XREGISTRY_TEST_GSTREAMER_PYTHON for the GStreamer 1.24.2 fixture.");
        }
        const string script = """
            import gi
            gi.require_version('Gst', '1.0')
            gi.require_version('GstRtspServer', '1.0')
            from gi.repository import Gst, GstRtspServer, GLib
            Gst.init(None)
            assert Gst.version()[:3] == (1, 24, 2), Gst.version_string()
            def receive_rtcp(session, buffer):
                packet = buffer.extract_dup(0, buffer.get_size())
                if len(packet) >= 8 and packet[1] == 201:
                    print('rr=' + packet.hex(), flush=True)
            def prepared(media):
                media.get_stream(0).get_rtpsession().connect('on-receiving-rtcp', receive_rtcp)
            def configured(factory, media):
                media.connect('prepared', prepared)
            server = GstRtspServer.RTSPServer.new()
            server.set_address('127.0.0.1')
            server.set_service('0')
            factory = GstRtspServer.RTSPMediaFactory.new()
            factory.set_launch('( audiotestsrc is-live=true wave=silence ! audio/x-raw,rate=8000,channels=1 ! mulawenc ! rtppcmupay name=pay0 pt=0 )')
            factory.connect('media-configure', configured)
            server.get_mount_points().add_factory('/live', factory)
            assert server.attach(None)
            print(server.get_bound_port(), flush=True)
            GLib.MainLoop.new(None, False).run()
            """;
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        if (OperatingSystem.IsWindows() && Path.IsPathFullyQualified(executable) &&
            Path.GetDirectoryName(executable) is { } bin)
        {
            start.Environment["PATH"] = bin + Path.PathSeparator + start.Environment["PATH"];
        }
        start.ArgumentList.Add("-u");
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add(script);
        using var peer = Process.Start(start) ?? throw new InvalidOperationException("GStreamer did not start.");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var errors = peer.StandardError.ReadToEndAsync(deadline.Token);
        try
        {
            var ready = await peer.StandardOutput.ReadLineAsync(deadline.Token);
            if (!ushort.TryParse(ready, System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var port) || port == 0)
            {
                throw new InvalidOperationException("GStreamer did not report a loopback port: " + await errors);
            }
            var target = FormattableString.Invariant($"rtsp://127.0.0.1:{port}/live");
            var revision = modern ? "RTSP/2.0" : "RTSP/1.0";
            var endpoint = EndpointDefinition.MaterializeMedia(Endpoint(revision, "consumer",
                "{\"endpoints\":[{\"uri\":\"" + target + "\"}]}"));
            using var client = new TcpClient(AddressFamily.InterNetwork);
            await client.ConnectAsync(IPAddress.Loopback, port, deadline.Token);
            using var stream = client.GetStream();
            bool Authorized(Uri uri) => uri.Scheme == "rtsp" && uri.Host == "127.0.0.1" &&
                uri.Port == port && (uri.AbsolutePath == "/live" ||
                    uri.AbsolutePath.StartsWith("/live/", StringComparison.Ordinal));
            var describe = await ExchangeAsync(MediaRtspSignaling.CreateDescribeRequest(endpoint, 0, 1, Authorized));
            var description = MediaRtspSignaling.ReadDescribeResponse(endpoint, 0, 1, describe);
            var controls = MediaRtspSignaling.ReadDescribeControls(endpoint, description.ContentBase, description.Sdp, deadline.Token);
            var track = controls.TrackUris.Single() ?? throw new InvalidDataException("GStreamer did not declare its track.");
            await Assert.That(Encoding.ASCII.GetString(description.Sdp.Span)).Contains("PCMU/8000");
            if (modern)
            {
                var setup = await ExchangeAsync(MediaRtspSignaling.CreatePlaybackInterleavedSetupRequest(endpoint, track, 2,
                    0, 1, null, Authorized));
                var setupText = Encoding.ASCII.GetString(setup);
                await Assert.That(setupText).Contains("Time-Progressing");
                await Assert.That(setupText.Contains("\r\nMedia-Range:", StringComparison.OrdinalIgnoreCase)).IsFalse();
                var failure = await Assert.That(() => MediaRtspSignaling.ReadPlaybackInterleavedSetupDetails(endpoint, 2, setup))
                    .Throws<InvalidDataException>();
                await Assert.That(failure!.Message).Contains("Accept-Ranges");
            }
            else
            {
                var (rtp, rtcp) = BindUdpPair();
                using (rtp)
                using (rtcp)
                {
                    var rtpPort = (ushort)((IPEndPoint)rtp.Client.LocalEndPoint!).Port;
                    var rtcpPort = (ushort)((IPEndPoint)rtcp.Client.LocalEndPoint!).Port;
                    var setup = await ExchangeAsync(MediaRtspSignaling.CreatePlaybackUdpSetupRequest(endpoint, track, 2,
                        rtpPort, rtcpPort, null, Authorized));
                    var selected = MediaRtspSignaling.ReadLegacyPlaybackUdpSetupResponse(endpoint, 2, rtpPort, rtcpPort, setup);
                    await Assert.That(selected.SourceAddress is null or "127.0.0.1").IsTrue();
                    await Assert.That(selected.DestinationAddress is null or "127.0.0.1").IsTrue();
                    var playTarget = controls.AggregateUri ?? new Uri(target);
                    var play = await ExchangeAsync(MediaRtspSignaling.CreatePlaybackPlayRequest(endpoint, playTarget, 3,
                        selected.SessionId, Authorized));
                    _ = MediaRtspSignaling.ReadPlaybackPlayResponse(endpoint, 3, selected.SessionId, play);
                    var rtcpPeer = new IPEndPoint(IPAddress.Loopback, selected.ServerRtcpPort);
                    const uint receiver = 0x01020304;
                    const string cname = "xregistry-rtsp-fixture";
                    await ConfirmReceiverReportAsync(MediaRtcp.CreateReceiverReport(receiver, cname));

                    var packet = await rtp.ReceiveAsync(deadline.Token);
                    await Assert.That(packet.RemoteEndPoint).IsEqualTo(new IPEndPoint(IPAddress.Loopback, selected.ServerRtpPort));
                    await Assert.That(packet.Buffer.Length > 12 && packet.Buffer[0] == 0x80 &&
                        (packet.Buffer[1] & 0x7f) == 0 && !packet.Buffer.AsSpan(12).ContainsAnyExcept((byte)0xff)).IsTrue();
                    var sender = BinaryPrimitives.ReadUInt32BigEndian(packet.Buffer.AsSpan(8));
                    var senderReport = await rtcp.ReceiveAsync(deadline.Token);
                    await Assert.That(senderReport.RemoteEndPoint).IsEqualTo(rtcpPeer);
                    var timing = MediaRtcp.ReadSenderReport(senderReport.Buffer, sender);
                    var reply = MediaRtcp.CreateReceiverReport(receiver,
                        new(sender, 0, 0, BinaryPrimitives.ReadUInt16BigEndian(packet.Buffer.AsSpan(2)), 0, timing.LastSenderReport, 0),
                        cname);
                    await ConfirmReceiverReportAsync(reply);
                    var teardown = await ExchangeAsync(MediaRtspSignaling.CreateTeardownRequest(endpoint, playTarget, 4,
                        selected.SessionId, Authorized));
                    MediaRtspSignaling.ValidateTeardownResponse(endpoint, 4, selected.SessionId, teardown);

                    async Task ConfirmReceiverReportAsync(byte[] report)
                    {
                        await rtcp.SendAsync(report, rtcpPeer, deadline.Token);
                        string observed;
                        do
                        {
                            observed = await peer.StandardOutput.ReadLineAsync(deadline.Token)
                                ?? throw new InvalidOperationException("GStreamer stopped before observing the Receiver Report.");
                        } while (!observed.StartsWith("rr=", StringComparison.Ordinal));
                        await Assert.That(observed).IsEqualTo("rr=" + Convert.ToHexString(report).ToLowerInvariant());
                    }
                }
            }

            async Task<byte[]> ExchangeAsync(byte[] request)
            {
                await stream.WriteAsync(request, deadline.Token);
                var header = new byte[16_384];
                for (var index = 0; index < header.Length; index++)
                {
                    await stream.ReadExactlyAsync(header.AsMemory(index, 1), deadline.Token);
                    var length = index + 1;
                    if (length < 4 || !header.AsSpan(length - 4, 4).SequenceEqual("\r\n\r\n"u8)) { continue; }
                    var fields = Encoding.ASCII.GetString(header, 0, length).Split("\r\n", StringSplitOptions.None);
                    await Assert.That(fields[0]).IsEqualTo(revision + " 200 OK");
                    var sizeField = fields.SingleOrDefault(field => field.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase));
                    var size = sizeField is null ? 0 : int.Parse(sizeField.AsSpan("Content-Length:".Length),
                        System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture);
                    if (size is < 0 or > 65_536) { throw new InvalidDataException("The GStreamer response body is too large."); }
                    var reply = new byte[length + size];
                    header.AsSpan(0, length).CopyTo(reply);
                    await stream.ReadExactlyAsync(reply.AsMemory(length), deadline.Token);
                    return reply;
                }
                throw new InvalidDataException("The GStreamer response header is too large.");
            }

            static (UdpClient Rtp, UdpClient Rtcp) BindUdpPair()
            {
                for (var attempt = 0; attempt < 64; attempt++)
                {
                    var first = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
                    var firstPort = ((IPEndPoint)first.Client.LocalEndPoint!).Port;
                    if ((firstPort & 1) == 0)
                    {
                        try { return (first, new UdpClient(new IPEndPoint(IPAddress.Loopback, firstPort + 1))); }
                        catch (SocketException exception) when (exception.SocketErrorCode == SocketError.AddressAlreadyInUse)
                        {
                            first.Dispose();
                            continue;
                        }
                        catch
                        {
                            first.Dispose();
                            throw;
                        }
                    }
                    first.Dispose();
                }
                throw new InvalidOperationException("The fixture could not bind consecutive loopback UDP receive ports.");
            }
        }
        finally
        {
            if (!peer.HasExited) { peer.Kill(entireProcessTree: true); }
            await peer.WaitForExitAsync();
        }
    }

    [Test]
    public async Task RtcpSenderReportRetainsTheSelectedSendersNetworkOrderTimingAndCounters()
    {
        var wire = Convert.FromHexString("80C80006112233440123456789ABCDEF102030400000000500000006" +
            "81CA0003112233440103614062000000");
        var result = MediaRtcp.ReadSenderReport(wire, 0x11223344);
        await Assert.That(result).IsEqualTo(
            new MediaRtcpSenderReport(0x11223344, 0x0123456789abcdef, 0x10203040, 5, 6));
        await Assert.That(result.LastSenderReport).IsEqualTo(0x456789abu);
        await Assert.That(() => MediaRtcp.ReadSenderReport(wire, 0x11223345)).Throws<InvalidDataException>();
    }

    [Test]
    [Arguments("81C80006112233440123456789ABCDEF102030400000000500000006")]
    [Arguments("80C80007112233440123456789ABCDEF102030400000000500000006")]
    [Arguments("80C80006112233440123456789ABCDEF10203040000000050000000681CA0003")]
    [Arguments("A0C80006112233440123456789ABCDEF10203040000000050000000481CA0003112233440103614062000000")]
    [Arguments("80C80006112233440123456789ABCDEF102030400000000500000006A1CA0003112233440103614062000005")]
    public async Task RtcpSenderReportRejectsTruncationOrInvalidCompoundFraming(string hex)
    {
        var wire = Convert.FromHexString(hex);
        await Assert.That(() => MediaRtcp.ReadSenderReport(wire, 0x11223344)).Throws<InvalidDataException>();
    }

    [Test]
    public async Task RtcpReceiverReportEncodesNetworkOrderSignedLossAndPaddedCname()
    {
        var wire = MediaRtcp.CreateReceiverReport(0x01020304,
            new(0x11223344, 0x7f, -2, 0x00010002, 0x10203040, 0x55667788, 0x99aabbcc), "a@b");
        await Assert.That(Convert.ToHexString(wire)).IsEqualTo(
            "81C9000701020304112233447FFFFFFE00010002102030405566778899AABBCC81CA0003010203040103614062000000");
    }

    [Test]
    public async Task RtcpReceiverReportWithoutStatisticsStartsWithZeroBlocksAndRetainsCname()
    {
        var wire = MediaRtcp.CreateReceiverReport(0x01020304, "peer");
        await Assert.That(Convert.ToHexString(wire)).IsEqualTo("80C900010102030481CA0003010203040104706565720000");
    }

    [Test]
    [Arguments("80BF00000000000000000001", MediaRtpRtcpPacketKind.Rtp)]
    [Arguments("80E000000000000000000001", MediaRtpRtcpPacketKind.Rtp)]
    [Arguments("80C9000100000001", MediaRtpRtcpPacketKind.Rtcp)]
    public async Task RtcpMuxDistinguishesTheRtpMarkerFromTheRtcpPacketType(string hex, MediaRtpRtcpPacketKind kind)
    {
        var wire = Convert.FromHexString(hex);
        await Assert.That(MediaRtcp.ClassifyMultiplexedDatagram(wire, [63, 96])).IsEqualTo(kind);
    }

    [Test]
    [Arguments("80C9000200000001")]
    [Arguments("80E0")]
    [Arguments("806100000000000000000001")]
    [Arguments("40E000000000000000000001")]
    public async Task RtcpMuxRejectsTruncatedUnnegotiatedOrWrongVersionDatagrams(string hex)
    {
        var wire = Convert.FromHexString(hex);
        await Assert.That(() => MediaRtcp.ClassifyMultiplexedDatagram(wire, [96])).Throws<InvalidDataException>();
    }

    [Test]
    [Arguments(63, true, true)]
    [Arguments(64, true, false)]
    [Arguments(95, true, false)]
    [Arguments(96, true, true)]
    [Arguments(64, false, true)]
    public async Task DeclarativeRtpSdpRejectsCollidingPayloadTypesOnlyOnMultiplexedMedia(int payloadType, bool mux, bool valid)
    {
        var endpoint = EndpointDefinition.MaterializeMedia(ValidEndpoint("RTP/2", "consumer"));
        var sdp = "v=0\r\no=- 1 1 IN IP4 192.0.2.1\r\ns=Media\r\nc=IN IP4 192.0.2.1\r\nt=0 0\r\n" +
            $"m=audio 5004 RTP/AVP {payloadType}\r\na=rtpmap:{payloadType} PCMU/8000\r\n" +
            (mux ? "a=rtcp-mux\r\n" : "");
        if (valid)
        {
            var mapping = endpoint.ReadPublicRtpSessionDescription(sdp).Single();
            await Assert.That(mapping.PayloadType).IsEqualTo(payloadType);
            await Assert.That(mapping.AdvertisesRtcpMultiplexing).IsEqualTo(mux);
        }
        else
        {
            var failure = await Assert.That(() => endpoint.ReadPublicRtpSessionDescription(sdp)).Throws<RegistryException>();
            await Assert.That(failure!.Diagnostic.Message).Contains("payload types 64 through 95");
        }
    }

    [Test]
    [Arguments(64, false)]
    [Arguments(96, true)]
    public async Task WhipAnswerCannotSelectACollidingPayloadTypeWithRtcpMux(int payloadType, bool valid)
    {
        var endpoint = EndpointDefinition.MaterializeMedia(Endpoint("WebRTC", "producer", """
            {"signaling":"WHIP/RFC9725","audiocodec":"none","endpoints":[{"uri":"https://media.example/ingest"}]}
            """));
        const string common = "v=0\r\no=- 1 1 IN IP4 192.0.2.1\r\ns=Media\r\nc=IN IP4 192.0.2.1\r\nt=0 0\r\n";
        var offer = Encoding.ASCII.GetBytes(common + "m=video 5004 UDP/TLS/RTP/SAVPF 96\r\n" +
            "a=rtpmap:96 H264/90000\r\na=sendonly\r\na=rtcp-mux\r\na=rtcp-mux-only\r\n");
        var session = new MediaWhipSession(new("https://media.example/session"),
            Encoding.ASCII.GetBytes(common + $"m=video 5004 UDP/TLS/RTP/SAVPF {payloadType}\r\n" +
                $"a=rtpmap:{payloadType} H264/90000\r\na=recvonly\r\na=rtcp-mux\r\n"), null);
        if (!valid)
        {
            var failure = await Assert.That(() => MediaWhipSignaling.ReadReceivingMappings(endpoint, session, offer))
                .Throws<RegistryException>();
            await Assert.That(failure!.Diagnostic.Message).Contains("payload types 64 through 95");
        }
        else
        {
            var mapping = MediaWhipSignaling.ReadReceivingMappings(endpoint, session, offer).Single();
            await Assert.That(mapping.PayloadType).IsEqualTo(96);
            await Assert.That(mapping.AdvertisesRtcpMultiplexing).IsTrue();
        }
    }

    [Test]
    [Arguments(64, false)]
    [Arguments(95, true)]
    [Arguments(96, true)]
    public async Task WhipBundledOffersExcludePayloadsThatCollideWithRtcp(int payload, bool bundleOnly)
    {
        var endpoint = EndpointDefinition.MaterializeMedia(Endpoint("WebRTC", "producer", """
            {"signaling":"WHIP/RFC9725","audiocodec":"Opus","endpoints":[{"uri":"https://media.example/ingest"}]}
            """));
        var offer = Sdp("sendonly", bundleOnly ? 0 : 5006, payload, bundleOnly ? "a=bundle-only\r\n" : "a=rtcp-mux\r\n");
        var session = new MediaWhipSession(new("https://media.example/session"), Sdp("recvonly", 5004, 96, ""), null);
        if (payload == 96)
        {
            var video = MediaWhipSignaling.ReadReceivingMappings(endpoint, session, offer).Single(mapping => mapping.Mid == "video");
            await Assert.That(video.BundleTransportMid).IsEqualTo("audio");
            await Assert.That(video.PayloadType).IsEqualTo(96);
        }
        else
        {
            var failure = await Assert.That(() => MediaWhipSignaling.ReadReceivingMappings(endpoint, session, offer))
                .Throws<RegistryException>();
            await Assert.That(failure!.Diagnostic.Message).Contains("payload types 64 through 95");
        }

        static byte[] Sdp(string direction, int videoPort, int videoPayload, string videoAttributes) => Encoding.ASCII.GetBytes(
            "v=0\r\no=- 1 1 IN IP4 192.0.2.1\r\ns=Media\r\nc=IN IP4 192.0.2.1\r\nt=0 0\r\na=group:BUNDLE audio video\r\n" +
            MidExtension + $"\r\nm=audio 5004 UDP/TLS/RTP/SAVPF 111\r\na=mid:audio\r\na={direction}\r\n" +
            "a=rtpmap:111 opus/48000/2\r\na=rtcp-mux\r\n" +
            $"m=video {videoPort} UDP/TLS/RTP/SAVPF {videoPayload}\r\na=mid:video\r\na={direction}\r\n" +
            $"a=rtpmap:{videoPayload} H264/90000\r\n" + videoAttributes);
    }

    [Test]
    [Arguments(64)]
    [Arguments(95)]
    [Arguments(128)]
    public async Task RtcpMuxRejectsCollidingOrOutOfRangeRtpPayloadAssignments(int payloadType)
    {
        var wire = MediaRtcp.CreateReceiverReport(1, "peer");
        await Assert.That(() => MediaRtcp.ClassifyMultiplexedDatagram(wire, [(byte)payloadType]))
            .Throws<ArgumentException>();
    }

    [Test]
    [Arguments(31)]
    [Arguments(32)]
    public async Task RtcpReceiverReportsPreserveSourceOrderAcrossThe31BlockPacketBoundary(int sources)
    {
        var reports = Enumerable.Range(1, sources)
            .Select(static ssrc => new MediaRtcpReceptionReport((uint)ssrc, 0, 0, 0, 0, 0, 0)).ToArray();
        var wire = MediaRtcp.CreateReceiverReports(0x01020304, reports, "peer");
        const int boundary = 8 + 31 * 24;
        await Assert.That(Convert.ToHexString(wire.AsSpan(0, 8))).IsEqualTo("9FC900BB01020304");
        for (var index = 0; index < 31; index++)
        {
            await Assert.That(BinaryPrimitives.ReadUInt32BigEndian(wire.AsSpan(8 + index * 24))).IsEqualTo((uint)index + 1);
        }
        var sdes = boundary;
        if (sources == 32)
        {
            await Assert.That(Convert.ToHexString(wire.AsSpan(boundary, 12))).IsEqualTo("81C900070102030400000020");
            sdes += 32;
        }
        await Assert.That(Convert.ToHexString(wire.AsSpan(sdes))).IsEqualTo("81CA0003010203040104706565720000");
    }

    [Test]
    [Arguments(2700, true)]
    [Arguments(2701, false)]
    public async Task RtcpCompoundReportsRespectTheDatagramBound(int sources, bool fits)
    {
        var reports = Enumerable.Repeat(new MediaRtcpReceptionReport(2, 0, 0, 0, 0, 0, 0), sources).ToArray();
        if (fits)
        {
            await Assert.That(MediaRtcp.CreateReceiverReports(1, reports, "peer").Length).IsEqualTo(65520);
        }
        else
        {
            await Assert.That(() => MediaRtcp.CreateReceiverReports(1, reports, "peer")).Throws<ArgumentOutOfRangeException>();
        }
    }

    [Test]
    [Arguments(-8388609)]
    [Arguments(8388608)]
    public async Task RtcpReceiverReportRejectsLossOutsideTheSignedField(int lost)
    {
        await Assert.That(() => MediaRtcp.CreateReceiverReport(1, new(2, 0, lost, 0, 0, 0, 0), "fixture"))
            .Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task RtcpCnameLimitUsesUtf8BytesNotUtf16Length()
    {
        var report = new MediaRtcpReceptionReport(2, 0, 0, 0, 0, 0, 0);
        var name = new string('\u00e9', 127) + "a";
        var wire = MediaRtcp.CreateReceiverReport(1, report, name);
        await Assert.That(wire[41]).IsEqualTo((byte)255);
        await Assert.That(Encoding.UTF8.GetString(wire.AsSpan(42, 255))).IsEqualTo(name);
        await Assert.That(() => MediaRtcp.CreateReceiverReport(1, report, name + "b")).Throws<ArgumentException>();
    }

    [Test]
    [Arguments("", 60)]
    [Arguments(";timeout=30", 30)]
    [Arguments(";timeout=0", 0)]
    [Arguments(";timeout=30; TIMEOUT=60", 0)]
    [Arguments(";timeout", 0)]
    [Arguments(";unexpected=1", 0)]
    public async Task RtspSetupRetainsTheSelectedSessionTimeoutOrDefault(string parameters, int seconds)
    {
        var endpoint = EndpointDefinition.MaterializeMedia(ValidEndpoint("RTSP/2.0", "consumer"));
        var reply = Encoding.ASCII.GetBytes("RTSP/2.0 200 OK\r\nCSeq: 2\r\nSession: selected" + parameters +
            "\r\nTransport: RTP/AVP/TCP;unicast;interleaved=0-1\r\nAccept-Ranges: npt\r\nMedia-Properties: Immutable\r\n\r\n");
        if (seconds == 0)
        {
            await Assert.That(() => MediaRtspSignaling.ReadPlaybackInterleavedSetupDetails(endpoint, 2, reply))
                .Throws<InvalidDataException>();
        }
        else
        {
            var selection = MediaRtspSignaling.ReadPlaybackInterleavedSetupDetails(endpoint, 2, reply);
            await Assert.That(selection.SessionTimeout).IsEqualTo(TimeSpan.FromSeconds(seconds));
        }
    }

    [Test]
    public async Task RtspTwoKeepAliveSendsOnlyTheSelectedSessionAndRequiresTheSameSessionInTheReply()
    {
        var endpoint = EndpointDefinition.MaterializeMedia(ValidEndpoint("RTSP/2.0", "consumer"));
        var uri = new Uri("rtsp://media.example.test/live");
        var request = MediaRtspSignaling.CreateKeepAliveRequest(endpoint, uri, 5, "selected", target => target == uri);
        await Assert.That(Encoding.ASCII.GetString(request)).IsEqualTo(
            $"OPTIONS {uri.AbsoluteUri} RTSP/2.0\r\nCSeq: 5\r\nSession: selected\r\n\r\n");
        MediaRtspSignaling.ValidateKeepAliveResponse(endpoint, 5, "selected",
            "RTSP/2.0 200 OK\r\nCSeq: 5\r\nSession: selected\r\n\r\n"u8.ToArray());
        await Assert.That(() => MediaRtspSignaling.ValidateKeepAliveResponse(endpoint, 5, "selected",
            "RTSP/2.0 200 OK\r\nCSeq: 5\r\n\r\n"u8.ToArray())).Throws<InvalidDataException>();
        await Assert.That(() => MediaRtspSignaling.ValidateKeepAliveResponse(endpoint, 5, "selected",
            "RTSP/2.0 200 OK\r\nCSeq: 5\r\nSession: other\r\n\r\n"u8.ToArray())).Throws<InvalidDataException>();
    }

    [Test]
    [Arguments("RTSP/1.0", true, null, true)]
    [Arguments("RTSP/1.0", true, "selected", true)]
    [Arguments("RTSP/1.0", true, "other", false)]
    [Arguments("RTSP/2.0", true, null, true)]
    [Arguments("RTSP/2.0", true, "selected", false)]
    [Arguments("RTSP/2.0", false, "selected;timeout=30", true)]
    [Arguments("RTSP/2.0", false, "selected;timeout=30;timeout=40", false)]
    [Arguments("RTSP/2.0", false, "selected;timeout=garbage", false)]
    [Arguments("RTSP/1.0", true, "selected;timeout", false)]
    [Arguments("RTSP/2.0", false, null, false)]
    public async Task RtspTeardownValidatesTheRevisionSpecificSessionOutcome(string revision, bool entireSession,
        string? returnedSession, bool valid)
    {
        var endpoint = EndpointDefinition.MaterializeMedia(ValidEndpoint(revision, "consumer"));
        var target = new Uri("rtsp://media.example.test/live");
        var request = MediaRtspSignaling.CreateTeardownRequest(endpoint, target, 4, "selected", uri => uri == target);
        await Assert.That(Encoding.ASCII.GetString(request)).IsEqualTo(
            $"TEARDOWN {target.AbsoluteUri} {revision}\r\nCSeq: 4\r\nSession: selected\r\n\r\n");
        var session = returnedSession is null ? "" : $"Session: {returnedSession}\r\n";
        var reply = Encoding.ASCII.GetBytes($"{revision} 200 OK\r\nCSeq: 4\r\n{session}\r\n");
        if (valid)
        {
            MediaRtspSignaling.ValidateTeardownResponse(endpoint, 4, "selected", reply, entireSession);
        }
        else
        {
            await Assert.That(() => MediaRtspSignaling.ValidateTeardownResponse(endpoint, 4, "selected", reply, entireSession))
                .Throws<InvalidDataException>();
        }
    }

    [Test]
    [Arguments("RTSP/1.0", "")]
    [Arguments("RTSP/2.0", "Accept-Ranges: npt\r\n")]
    public async Task RtspPlaybackSetsUpTheTrackAndPlaysTheSelectedSession(string revision, string rangeHeader)
    {
        var endpoint = EndpointDefinition.MaterializeMedia(ValidEndpoint(revision, "consumer"));
        var track = new Uri("rtsp://media.example.test/live/track%2F1");
        var presentation = new Uri("rtsp://media.example.test/live");
        var setup = MediaRtspSignaling.CreatePlaybackInterleavedSetupRequest(endpoint, track, 12, 0, 1, null,
            uri => uri == track);
        await Assert.That(Encoding.ASCII.GetString(setup)).IsEqualTo(
            $"SETUP {track.AbsoluteUri} {revision}\r\nCSeq: 12\r\nTransport: RTP/AVP/TCP;unicast;interleaved=0-1\r\n{rangeHeader}\r\n");
        var properties = revision == "RTSP/2.0" ? "Media-Properties: Random-Access, Immutable, Unlimited\r\n" : "";
        var response = $"{revision} 200 OK\r\nCSeq: 12\r\nSession: selected-1;timeout=30\r\n" +
            $"Transport: RTP/AVP/TCP;unicast;vendor=\"a,b;mode=RECORD\";interleaved = 6 - 7;mode = \"PLAY\"\r\n{rangeHeader}{properties}\r\n";
        var session = MediaRtspSignaling.ReadPlaybackInterleavedSetupResponse(endpoint, 12, Encoding.ASCII.GetBytes(response));
        await Assert.That(session).IsEqualTo(("selected-1", (byte)6, (byte)7));
        var play = MediaRtspSignaling.CreatePlaybackPlayRequest(endpoint, presentation, 13, session.SessionId,
            uri => uri == presentation);
        await Assert.That(Encoding.ASCII.GetString(play)).IsEqualTo(
            $"PLAY {presentation.AbsoluteUri} {revision}\r\nCSeq: 13\r\nSession: selected-1\r\n\r\n");
        await Assert.That(() => MediaRtspSignaling.ReadPlaybackInterleavedSetupResponse(endpoint, 12,
            Encoding.ASCII.GetBytes(response.Replace("mode = \"PLAY\"", "mode = \"RECORD\"", StringComparison.Ordinal))))
            .Throws<InvalidDataException>();
        await Assert.That(() => MediaRtspSignaling.ReadPlaybackInterleavedSetupResponse(endpoint, 12,
            Encoding.ASCII.GetBytes(response.Replace("mode = \"PLAY\"", "mode", StringComparison.Ordinal))))
            .Throws<InvalidDataException>();
    }

    [Test]
    [Arguments("6-4", "", false)]
    [Arguments("4-6", ";RTCP-mux", false)]
    [Arguments("4-6", "", true)]
    public async Task RtspTwoInterleavedSetupRequiresAHigherSeparateRtcpChannel(string channels, string parameter, bool accepted)
    {
        var endpoint = EndpointDefinition.MaterializeMedia(ValidEndpoint("RTSP/2.0", "consumer"));
        var track = new Uri("rtsp://media.example.test/live/track");
        await Assert.That(() => MediaRtspSignaling.CreatePlaybackInterleavedSetupRequest(endpoint, track, 2,
            6, 4, null, _ => throw new InvalidOperationException("The invalid offer must not reach authorization.")))
            .Throws<ArgumentException>();
        var reply = Encoding.ASCII.GetBytes("RTSP/2.0 200 OK\r\nCSeq: 2\r\nSession: selected\r\n" +
            $"Transport: RTP/AVP/TCP;unicast;interleaved={channels}{parameter}\r\n" +
            "Accept-Ranges: npt\r\nMedia-Properties: Immutable\r\n\r\n");
        if (accepted)
        {
            var setup = MediaRtspSignaling.ReadPlaybackInterleavedSetupDetails(endpoint, 2, reply);
            await Assert.That((setup.RtpChannel, setup.RtcpChannel)).IsEqualTo(((byte)4, (byte)6));
        }
        else
        {
            await Assert.That(() => MediaRtspSignaling.ReadPlaybackInterleavedSetupDetails(endpoint, 2, reply))
                .Throws<InvalidDataException>();
        }
    }

    [Test]
    [Arguments("src_addr=\":5000\"/\":5001\"")]
    [Arguments("DEST_ADDR = \":3056\"/\":3057\"")]
    public async Task RtspTwoInterleavedSetupRejectsSeparateMediaAddresses(string addresses)
    {
        var endpoint = EndpointDefinition.MaterializeMedia(ValidEndpoint("RTSP/2.0", "consumer"));
        var reply = Encoding.ASCII.GetBytes("RTSP/2.0 200 OK\r\nCSeq: 2\r\nSession: selected\r\n" +
            $"Transport: RTP/AVP/TCP;unicast;interleaved=0-1;{addresses}\r\n" +
            "Accept-Ranges: npt\r\nMedia-Properties: Immutable\r\n\r\n");
        await Assert.That(() => MediaRtspSignaling.ReadPlaybackInterleavedSetupDetails(endpoint, 2, reply))
            .Throws<InvalidDataException>();
    }

    [Test]
    [Arguments("RTSP/1.0", null, "Transport: RTP/AVP;unicast;client_port=3056-3057\r\n")]
    [Arguments("RTSP/2.0", "selected", "Transport: RTP/AVP/UDP;unicast;dest_addr=\":3056\"/\":3057\"\r\nAccept-Ranges: npt\r\n")]
    public async Task RtspUdpSetupOffersOnlyTheCallersUnicastReceivePorts(string revision, string? session, string headers)
    {
        var endpoint = EndpointDefinition.MaterializeMedia(ValidEndpoint(revision, "consumer"));
        var track = new Uri("rtsp://media.example.test/live/track%2F1");
        var authorized = new List<Uri>();
        var bytes = MediaRtspSignaling.CreatePlaybackUdpSetupRequest(endpoint, track, 2, 3056, 3057, session,
            uri => { authorized.Add(uri); return uri == track; });
        var sessionField = session is null ? "" : $"Session: {session}\r\n";
        await Assert.That(Encoding.ASCII.GetString(bytes))
            .IsEqualTo($"SETUP {track.AbsoluteUri} {revision}\r\nCSeq: 2\r\n{sessionField}{headers}\r\n");
        await Assert.That(authorized.Single()).IsEqualTo(track);
        await Assert.That(() => MediaRtspSignaling.CreatePlaybackUdpSetupRequest(endpoint, track, 2,
            3056, 3057, session, _ => false)).Throws<UnauthorizedAccessException>();
    }

    [Test]
    [Arguments(0, 3057)]
    [Arguments(3056, 0)]
    [Arguments(3056, 3056)]
    public async Task RtspUdpSetupRejectsUnusablePortsBeforeDestinationAuthorization(int rtp, int rtcp)
    {
        var endpoint = EndpointDefinition.MaterializeMedia(ValidEndpoint("RTSP/2.0", "consumer"));
        var track = new Uri("rtsp://media.example.test/live/track");
        await Assert.That(() => MediaRtspSignaling.CreatePlaybackUdpSetupRequest(endpoint, track, 2, (ushort)rtp,
            (ushort)rtcp, null, _ => throw new InvalidOperationException("An invalid offer must not reach authorization.")))
            .Throws<ArgumentException>();
    }

    [Test]
    [Arguments("RTP/AVP", "", null, null)]
    [Arguments("RTP/AVP/UDP", ";source=192.0.2.1;destination=192.0.2.2;mode=\"PLAY\"", "192.0.2.1", "192.0.2.2")]
    public async Task RtspLegacyUdpSetupChecksClientPortsAndReturnsSelectedMediaHints(
        string profile, string hints, string? source, string? destination)
    {
        var endpoint = EndpointDefinition.MaterializeMedia(ValidEndpoint("RTSP/1.0", "consumer"));
        var wire = Encoding.ASCII.GetBytes("RTSP/1.0 200 OK\r\nCSeq: 2\r\nSession: selected;timeout=30\r\n" +
            $"Transport: {profile};unicast;client_port=3056-3057;server_port=5000-5001{hints}\r\n\r\n");
        var selected = MediaRtspSignaling.ReadLegacyPlaybackUdpSetupResponse(endpoint, 2, 3056, 3057, wire, "selected");
        await Assert.That(selected.SessionId).IsEqualTo("selected");
        await Assert.That(selected.SessionTimeout).IsEqualTo(TimeSpan.FromSeconds(30));
        await Assert.That((selected.ServerRtpPort, selected.ServerRtcpPort)).IsEqualTo(((ushort)5000, (ushort)5001));
        await Assert.That(selected.SourceAddress).IsEqualTo(source);
        await Assert.That(selected.DestinationAddress).IsEqualTo(destination);
    }

    [Test]
    [Arguments("RTP/AVP;multicast;client_port=3056-3057;server_port=5000-5001", "selected")]
    [Arguments("RTP/AVP/TCP;unicast;client_port=3056-3057;server_port=5000-5001", "selected")]
    [Arguments("RTP/AVP;unicast;client_port=3058-3059;server_port=5000-5001", "selected")]
    [Arguments("RTP/AVP;unicast;client_port=3056-3057;server_port=0-5001", "selected")]
    [Arguments("RTP/AVP;unicast;client_port=3056-3057;server_port=5000-5000", "selected")]
    [Arguments("RTP/AVP;unicast;client_port=3056-3057", "selected")]
    [Arguments("RTP/AVP;unicast;client_port=3056-3057;server_port=5000-5001;SERVER_PORT=6000-6001", "selected")]
    [Arguments("RTP/AVP;unicast;client_port=3056-3057;server_port=5000-5001;rtcp-mux", "selected")]
    [Arguments("RTP/AVP;unicast;client_port=3056-3057;server_port=5000-5001;mode=record", "selected")]
    [Arguments("RTP/AVP;unicast;client_port=3056-3057;server_port=5000-5001;source=192.0.2.1/path", "selected")]
    [Arguments("RTP/AVP;unicast;client_port=3056-3057;server_port=5000-5001", "different")]
    public async Task RtspLegacyUdpSetupRejectsTransportOrSessionSubstitution(string transport, string session)
    {
        var endpoint = EndpointDefinition.MaterializeMedia(ValidEndpoint("RTSP/1.0", "consumer"));
        var wire = Encoding.ASCII.GetBytes($"RTSP/1.0 200 OK\r\nCSeq: 2\r\nSession: {session}\r\nTransport: {transport}\r\n\r\n");
        await Assert.That(() => MediaRtspSignaling.ReadLegacyPlaybackUdpSetupResponse(endpoint, 2, 3056, 3057, wire, "selected"))
            .Throws<InvalidDataException>();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task RtspTwoUdpSetupValidatesTheSelectedPortsAndCarriesMediaRequirementsIntoPlayback(bool pause)
    {
        var endpoint = EndpointDefinition.MaterializeMedia(ValidEndpoint("RTSP/2.0", "consumer"));
        var setup = Encoding.ASCII.GetBytes("RTSP/2.0 200 OK\r\nCSeq: 2\r\nSession: selected;timeout=30\r\n" +
            "Transport: RTP/AVP/UDP;unicast;dest_addr=\":3056\"/\"192.0.2.2:3057\";\r\n" +
            " src_addr=\"[2001:db8::1]:5000\"/\"media.example.test:5001\";vendor=\"a,b;c\";mode=\"PLAY\"\r\n" +
            "Accept-Ranges: npt, clock\r\nMedia-Properties: Time-Progressing\r\n" +
            "Media-Range: npt=0-now, clock=20260101T000000Z-\r\n\r\n");
        var selected = MediaRtspSignaling.ReadPlaybackUdpSetupDetails(endpoint, 2, 3056, 3057, setup, "selected");
        await Assert.That(selected.SessionId).IsEqualTo("selected");
        await Assert.That(selected.SessionTimeout).IsEqualTo(TimeSpan.FromSeconds(30));
        await Assert.That(selected.SourceRtp).IsEqualTo(new MediaRtspUdpAddress("[2001:db8::1]", 5000));
        await Assert.That(selected.SourceRtcp).IsEqualTo(new MediaRtspUdpAddress("media.example.test", 5001));
        await Assert.That(selected.DestinationRtp).IsEqualTo(new MediaRtspUdpAddress(null, 3056));
        await Assert.That(selected.DestinationRtcp).IsEqualTo(new MediaRtspUdpAddress("192.0.2.2", 3057));
        await Assert.That(selected.AcceptRanges.SequenceEqual(["npt", "clock"])).IsTrue();
        await Assert.That(selected.MediaRange).IsEqualTo("npt=0-now, clock=20260101T000000Z-");

        MediaRtspPlaybackResponse Read(string additionalHeaders)
        {
            var wire = Encoding.ASCII.GetBytes("RTSP/2.0 200 OK\r\nCSeq: 3\r\nSession: selected\r\nRange: npt=20-\r\n" +
                additionalHeaders + "\r\n");
            return pause ? MediaRtspSignaling.ReadUdpPlaybackPauseDetails(endpoint, 3, selected, wire) :
                MediaRtspSignaling.ReadUdpPlaybackPlayDetails(endpoint, 3, selected, wire);
        }
        await Assert.That(() => Read("Media-Range: npt=20-40\r\n")).Throws<InvalidDataException>();
        await Assert.That(() => Read("Media-Range: npt=20-40, clock=20260101T000000Z-, smpte\r\n"))
            .Throws<InvalidDataException>();
        await Assert.That(Read("Media-Range: npt=20-40, clock=20260101T000020Z-\r\n").MediaRange)
            .IsEqualTo("npt=20-40, clock=20260101T000020Z-");
    }

    [Test]
    [Arguments("one", true)]
    [Arguments("two", true)]
    [Arguments("not-confirmed", false)]
    [Arguments("valued", false)]
    [Arguments("different-port", false)]
    public async Task RtspTwoSinglePortUdpSetupRequiresExplicitMultiplexingAndUsesTheFirstEndpoint(
        string selection, bool accepted)
    {
        var endpoint = EndpointDefinition.MaterializeMedia(ValidEndpoint("RTSP/2.0", "consumer"));
        var track = new Uri("rtsp://media.example.test/live/track");
        var request = MediaRtspSignaling.CreatePlaybackMultiplexedUdpSetupRequest(endpoint, track, 2, 3056, null,
            destination => destination == track);
        await Assert.That(Encoding.ASCII.GetString(request)).IsEqualTo(
            $"SETUP {track.AbsoluteUri} RTSP/2.0\r\nCSeq: 2\r\nTransport: RTP/AVP/UDP;unicast;dest_addr=\":3056\";RTCP-mux\r\nAccept-Ranges: npt\r\n\r\n");

        var source = selection == "two" ? "\"192.0.2.1:5000\"/\"192.0.2.2:5001\"" : "\"192.0.2.1:5000\"";
        var destination = selection switch
        {
            "two" => "\":3056\"/\":3057\"",
            "different-port" => "\":3057\"/\":3056\"",
            _ => "\":3056\""
        };
        var mux = selection switch { "not-confirmed" => "", "valued" => ";RTCP-mux=true", _ => ";RTCP-mux" };
        var reply = Encoding.ASCII.GetBytes("RTSP/2.0 200 OK\r\nCSeq: 2\r\nSession: selected\r\n" +
            $"Transport: RTP/AVP/UDP;unicast;dest_addr={destination};src_addr={source}{mux}\r\n" +
            "Accept-Ranges: npt\r\nMedia-Properties: Immutable\r\n\r\n");
        MediaRtspUdpPlaybackSetup Read() => MediaRtspSignaling.ReadPlaybackMultiplexedUdpSetupDetails(endpoint, 2, 3056, reply);
        if (accepted)
        {
            var setup = Read();
            await Assert.That(setup.RtcpMultiplexed).IsTrue();
            await Assert.That(setup.SourceRtp).IsEqualTo(new MediaRtspUdpAddress("192.0.2.1", 5000));
            await Assert.That(setup.SourceRtcp).IsEqualTo(setup.SourceRtp);
            await Assert.That(setup.DestinationRtp).IsEqualTo(new MediaRtspUdpAddress(null, 3056));
            await Assert.That(setup.DestinationRtcp).IsEqualTo(setup.DestinationRtp);
        }
        else
        {
            await Assert.That(() => Read()).Throws<InvalidDataException>();
        }
    }

    [Test]
    [Arguments(true, true, true)]
    [Arguments(false, true, true)]
    [Arguments(false, false, false)]
    public async Task RtspTwoDualPortOfferAcceptsMultiplexingOrTheExactSeparateFallback(
        bool multiplexed, bool correctSecondPort, bool accepted)
    {
        var endpoint = EndpointDefinition.MaterializeMedia(ValidEndpoint("RTSP/2.0", "consumer"));
        var track = new Uri("rtsp://media.example.test/live/track");
        var request = MediaRtspSignaling.CreatePlaybackMultiplexedUdpSetupRequest(endpoint, track, 2, 3056, 3057, null,
            destination => destination == track);
        await Assert.That(Encoding.ASCII.GetString(request)).IsEqualTo(
            $"SETUP {track.AbsoluteUri} RTSP/2.0\r\nCSeq: 2\r\nTransport: RTP/AVP/UDP;unicast;dest_addr=\":3056\"/\":3057\";RTCP-mux\r\nAccept-Ranges: npt\r\n\r\n");

        var transport = multiplexed
            ? "dest_addr=\":3056\";src_addr=\"192.0.2.1:5000\";RTCP-mux"
            : $"dest_addr=\":3056\"/\":{(correctSecondPort ? 3057 : 3058)}\";src_addr=\"192.0.2.1:5000\"/\"192.0.2.1:5001\"";
        var reply = Encoding.ASCII.GetBytes("RTSP/2.0 200 OK\r\nCSeq: 2\r\nSession: selected\r\n" +
            $"Transport: RTP/AVP/UDP;unicast;{transport}\r\nAccept-Ranges: npt\r\nMedia-Properties: Immutable\r\n\r\n");
        MediaRtspUdpPlaybackSetup Read() =>
            MediaRtspSignaling.ReadPlaybackMultiplexedUdpSetupDetails(endpoint, 2, 3056, 3057, reply, "selected");
        if (accepted)
        {
            var setup = Read();
            await Assert.That(setup.RtcpMultiplexed).IsEqualTo(multiplexed);
            await Assert.That(setup.SourceRtcp.Port).IsEqualTo((ushort)(multiplexed ? 5000 : 5001));
            await Assert.That(setup.DestinationRtcp.Port).IsEqualTo((ushort)(multiplexed ? 3056 : 3057));
        }
        else
        {
            await Assert.That(() => Read()).Throws<InvalidDataException>();
        }
    }

    [Test]
    [Arguments("192.0.2.1:5000", "192.0.2.2:5000", true)]
    [Arguments("[2001:db8::1]:5000", "[2001:db8::2]:5000", true)]
    [Arguments("[2001:db8::1]:5000", "[2001:0db8:0:0:0:0:0:1]:5000", false)]
    [Arguments("media.example.test:5000", "Media.Example.Test:5000", false)]
    [Arguments("192.0.2.1:5000", ":5000", false)]
    public async Task RtspTwoUdpSetupDistinguishesSourceEndpointsRatherThanPortNumbers(
        string rtpAddress, string rtcpAddress, bool distinct)
    {
        var endpoint = EndpointDefinition.MaterializeMedia(ValidEndpoint("RTSP/2.0", "consumer"));
        var reply = Encoding.ASCII.GetBytes("RTSP/2.0 200 OK\r\nCSeq: 2\r\nSession: selected\r\n" +
            $"Transport: RTP/AVP/UDP;unicast;dest_addr=\":3056\"/\":3057\";src_addr=\"{rtpAddress}\"/\"{rtcpAddress}\"\r\n" +
            "Accept-Ranges: npt\r\nMedia-Properties: Immutable\r\n\r\n");
        MediaRtspUdpPlaybackSetup Read() => MediaRtspSignaling.ReadPlaybackUdpSetupDetails(endpoint, 2, 3056, 3057, reply);
        if (distinct)
        {
            var selection = Read();
            await Assert.That(selection.SourceRtp).IsEqualTo(new MediaRtspUdpAddress(rtpAddress[..^5], 5000));
            await Assert.That(selection.SourceRtcp).IsEqualTo(new MediaRtspUdpAddress(rtcpAddress[..^5], 5000));
        }
        else
        {
            await Assert.That(() => Read()).Throws<InvalidDataException>();
        }
    }

    [Test]
    [Arguments("RTP/AVP/TCP", "unicast", "\":3056\"/\":3057\"", "\":5000\"/\":5001\"", "", "selected")]
    [Arguments("RTP/AVP/UDP", "multicast", "\":3056\"/\":3057\"", "\":5000\"/\":5001\"", "", "selected")]
    [Arguments("RTP/AVP/UDP", "unicast", "\":3057\"/\":3056\"", "\":5000\"/\":5001\"", "", "selected")]
    [Arguments("RTP/AVP/UDP", "unicast", "\":3056\"/\":3057\"", "\":5000\"", "", "selected")]
    [Arguments("RTP/AVP/UDP", "unicast", "\":3056\"/\":3057\"", "\":5000\"/\":5000\"", "", "selected")]
    [Arguments("RTP/AVP/UDP", "unicast", "\":3056\"/\":3057\"", "\":5000\"/\":0\"", "", "selected")]
    [Arguments("RTP/AVP/UDP", "unicast", "\":3056\"/\":3057\"", "\"2001:db8::1:5000\"/\":5001\"", "", "selected")]
    [Arguments("RTP/AVP/UDP", "unicast", "\":3056\"/\":3057\"", "\"[fe80::1%253]:5000\"/\":5001\"", "", "selected")]
    [Arguments("RTP/AVP/UDP", "unicast", "\":3056\"/\":3057\"", "\":5000\"/\":5001\"", ";RTCP-mux", "selected")]
    [Arguments("RTP/AVP/UDP", "unicast", "\":3056\"/\":3057\"", "\":5000\"/\":5001\"", ";DEST_ADDR=\":3056\"/\":3057\"", "selected")]
    [Arguments("RTP/AVP/UDP", "unicast", "\":3056\"/\":3057\"", "\":5000\"/\":5001\"", ", RTP/AVP/TCP;unicast", "selected")]
    [Arguments("RTP/AVP/UDP", "unicast", "\":3056\"/\":3057\"", "\":5000\"/\":5001\"", ";vendor=\"a,b;c", "selected")]
    [Arguments("RTP/AVP/UDP", "unicast", "\":3056\"/\":3057\"", "\":5000\"/\":5001\"", "", "other")]
    public async Task RtspTwoUdpSetupRejectsUnusableTransportSelections(string protocol, string delivery,
        string destination, string source, string extra, string session)
    {
        var endpoint = EndpointDefinition.MaterializeMedia(ValidEndpoint("RTSP/2.0", "consumer"));
        var wire = Encoding.ASCII.GetBytes($"RTSP/2.0 200 OK\r\nCSeq: 2\r\nSession: {session}\r\n" +
            $"Transport: {protocol};{delivery};dest_addr={destination};src_addr={source}{extra}\r\n" +
            "Accept-Ranges: npt\r\nMedia-Properties: Immutable\r\n\r\n");
        await Assert.That(() => MediaRtspSignaling.ReadPlaybackUdpSetupDetails(endpoint, 2, 3056, 3057, wire, "selected"))
            .Throws<InvalidDataException>();
    }

    [Test]
    public async Task RtspTwoUdpPlaybackBindsRtpInfoToTheSelectedSessionAndMediaRange()
    {
        var endpoint = EndpointDefinition.MaterializeMedia(ValidEndpoint("RTSP/2.0", "consumer"));
        var target = new Uri("rtsp://media.example.test/live/");
        var setup = MediaRtspSignaling.ReadPlaybackUdpSetupDetails(endpoint, 2, 3056, 3057, Encoding.ASCII.GetBytes(
            "RTSP/2.0 200 OK\r\nCSeq: 2\r\nSession: selected\r\n" +
            "Transport: RTP/AVP/UDP;unicast;dest_addr=\":3056\"/\":3057\";src_addr=\":5000\"/\":5001\"\r\n" +
            "Accept-Ranges: npt, clock\r\nMedia-Properties: Time-Progressing\r\n" +
            "Media-Range: npt=0-now, clock=20260101T000000Z-\r\n\r\n"));
        const string coordinates = "url=\"track%2F1\" ssrc=11223344:seq=42;rtptime=8000";
        const string supportedRanges = "npt=20-40, clock=20260101T000020Z-";

        IReadOnlyList<MediaRtspSsrcStart> Read(string session, string ranges, string? info, params Uri[] tracks) =>
            MediaRtspSignaling.ReadUdpPlaybackSsrcStarts(endpoint, target, 3, setup, Encoding.ASCII.GetBytes(
                $"RTSP/2.0 200 OK\r\nCSeq: 3\r\nSession: {session}\r\nRange: npt=20-\r\nMedia-Range: {ranges}\r\n" +
                (info is null ? "\r\n" : $"RTP-Info: {info}\r\n\r\n")),
                tracks.Length == 0 ? [new("rtsp://media.example.test/live/track%2F1")] : tracks);

        var start = Read("selected", supportedRanges, coordinates).Single();
        await Assert.That(start.TrackUri.AbsoluteUri).IsEqualTo("rtsp://media.example.test/live/track%2F1");
        await Assert.That(start.SynchronizationSource).IsEqualTo(0x11223344u);
        await Assert.That(start.SequenceNumber).IsEqualTo((ushort)42);
        await Assert.That(start.RtpTimestamp).IsEqualTo(8000u);
        await Assert.That(Read("selected", supportedRanges, null).Count).IsEqualTo(0);
        await Assert.That(() => Read("different", supportedRanges, coordinates)).Throws<InvalidDataException>();
        await Assert.That(() => Read("selected", "npt=20-40", coordinates)).Throws<InvalidDataException>();
        await Assert.That(() => Read("selected", supportedRanges,
            "url=rtsp://media.example.test/live/track;seq=42;rtptime=8000")).Throws<InvalidDataException>();
        var wrongTrack = await Assert.That(() => Read("selected", supportedRanges, coordinates,
            new Uri("rtsp://media.example.test/live/track/1"))).Throws<InvalidDataException>();
        await Assert.That(wrongTrack!.Message).Contains("not established by SETUP");
    }

    [Test]
    public async Task RtspTwoRtpInfoResolvesTracksAgainstTheRequestAndRetainsEachSsrc()
    {
        var endpoint = EndpointDefinition.MaterializeMedia(ValidEndpoint("RTSP/2.0", "consumer"));
        var target = new Uri("rtsps://media.example.test/live/index");
        var setup = new MediaRtspPlaybackSetup("selected", 0, 1, ["npt"], "Immutable", null);
        const string wire = "RTSP/2.0 200 OK\r\nCSeq: 3\r\nSession: selected\r\nRange: npt=0-\r\n" +
            "RTP-Info: url=\"track,main%2F1\" ssrc=00000001:seq=65535;rtptime=4294967295 " +
            "ssrc=11223344:vendor=\"caf\u00e9, \\\"text\\\"\";host=[2001:db8::1];rtptime=80,\r\n" +
            " url=\"rtsps://media.example.test/other\" ssrc=00000001:seq=0\r\n\r\n";
        var response = Encoding.UTF8.GetBytes(wire);
        var starts = MediaRtspSignaling.ReadPlaybackSsrcStarts(endpoint, target, 3, setup, response,
            [new("rtsps://media.example.test/live/track,main%2F1"), new("rtsps://media.example.test/other")]);
        MediaRtspSsrcStart[] expected =
        [
            new(new("rtsps://media.example.test/live/track,main%2F1"), 1, ushort.MaxValue, uint.MaxValue),
            new(new("rtsps://media.example.test/live/track,main%2F1"), 0x11223344, null, 80),
            new(new("rtsps://media.example.test/other"), 1, 0, null)
        ];
        await Assert.That(starts.SequenceEqual(expected)).IsTrue();
        await Assert.That(() => MediaRtspSignaling.ReadPlaybackSsrcStarts(endpoint, target, 3, setup, response,
            [new("rtsps://media.example.test/live/track,main%2F1")])).Throws<InvalidDataException>();
    }

    [Test]
    [Arguments("url=\"track\" ssrc=FFFFFFFF:seq=65536")]
    [Arguments("url=\"track\" ssrc=00000000:rtptime=4294967296")]
    [Arguments("url=\"track\" ssrc=1234567:seq=1")]
    [Arguments("url=\"track\" ssrc=00000001:seq=0;SEQ=1")]
    [Arguments("url=\"track\" ssrc=00000001:seq=0 ssrc=00000001:seq=1")]
    [Arguments("url=\"track\"")]
    [Arguments("url=\"//user@media.example.test/track\" ssrc=00000001:seq=0")]
    [Arguments("url=\"//[fe80::1%25eth0]/track\" ssrc=00000001:seq=0")]
    [Arguments("url=\"track\" ssrc=00000001:host=[not-an-ip];seq=0")]
    [Arguments("url=\"track\" ssrc=00000001:vendor=\"bad\\q\";seq=0")]
    [Arguments("url=\"tr\u00e4ck\" ssrc=00000001:seq=0")]
    public async Task RtspTwoRtpInfoRejectsInvalidOrAmbiguousCoordinates(string info)
    {
        var endpoint = EndpointDefinition.MaterializeMedia(ValidEndpoint("RTSP/2.0", "consumer"));
        var setup = new MediaRtspPlaybackSetup("selected", 0, 1, ["npt"], "Immutable", null);
        var response = Encoding.UTF8.GetBytes("RTSP/2.0 200 OK\r\nCSeq: 3\r\nSession: selected\r\nRange: npt=0-\r\nRTP-Info: " + info + "\r\n\r\n");
        await Assert.That(() => MediaRtspSignaling.ReadPlaybackSsrcStarts(endpoint,
            new("rtsps://media.example.test/live"), 3, setup, response)).Throws<InvalidDataException>();
    }

    [Test]
    public async Task RtspLegacyRtpInfoPreservesTrackOrderAndOptionalPacketCoordinates()
    {
        var endpoint = EndpointDefinition.MaterializeMedia(ValidEndpoint("RTSP/1.0", "consumer"));
        var response = "RTSP/1.0 200 OK\r\nCSeq: 3\r\nSession: selected\r\n" +
            "RTP-Info: url=rtsp://media.example.test/live;profile=main/track%2F1;seq=65535\r\n" +
            "RTP-Info: url=rtsps://media.example.test/live/audio;rtptime=4294967295;seq=0\r\n\r\n";
        var tracks = MediaRtspSignaling.ReadLegacyPlaybackTrackStarts(endpoint, 3, "selected", Encoding.ASCII.GetBytes(response));
        await Assert.That(tracks.Count).IsEqualTo(2);
        await Assert.That(tracks[0].TrackUri.AbsoluteUri).IsEqualTo("rtsp://media.example.test/live;profile=main/track%2F1");
        await Assert.That(tracks[0].SequenceNumber).IsEqualTo(ushort.MaxValue);
        await Assert.That(tracks[0].RtpTimestamp).IsNull();
        await Assert.That(tracks[1].TrackUri.AbsoluteUri).IsEqualTo("rtsps://media.example.test/live/audio");
        await Assert.That(tracks[1].SequenceNumber).IsEqualTo((ushort)0);
        await Assert.That(tracks[1].RtpTimestamp).IsEqualTo(uint.MaxValue);
        await Assert.That(MediaRtspSignaling.ReadLegacyPlaybackTrackStarts(endpoint, 3, "selected",
            "RTSP/1.0 200 OK\r\nCSeq: 3\r\n\r\n"u8.ToArray())).IsEmpty();
    }

    [Test]
    [Arguments("url=rtsp://media.example.test/a;seq=65536")]
    [Arguments("url=rtsp://media.example.test/a;rtptime=4294967296")]
    [Arguments("url=rtsp://media.example.test/a;seq=0;seq=1")]
    [Arguments("url=rtsp://media.example.test/a")]
    [Arguments("url=rtsp://media.example.test/a;seq=0, url=rtsp://media.example.test/a;seq=1")]
    [Arguments("url=rtsp://user@media.example.test/a;seq=1")]
    public async Task RtspLegacyRtpInfoRejectsUnusableTrackCoordinates(string info)
    {
        var endpoint = EndpointDefinition.MaterializeMedia(ValidEndpoint("RTSP/1.0", "consumer"));
        var response = Encoding.ASCII.GetBytes("RTSP/1.0 200 OK\r\nCSeq: 3\r\nRTP-Info: " + info + "\r\n\r\n");
        await Assert.That(() => MediaRtspSignaling.ReadLegacyPlaybackTrackStarts(endpoint, 3, "selected", response))
            .Throws<InvalidDataException>();
    }

    [Test]
    public async Task RtspSynchronizationQueryRequestsBothHeadersForTheAuthorizedSession()
    {
        var endpoint = EndpointDefinition.MaterializeMedia(ValidEndpoint("RTSP/2.0", "consumer"));
        var target = new Uri("rtsp://media.example.test/live");
        var request = MediaRtspSignaling.CreatePlaybackSynchronizationRequest(endpoint, target, 4, "selected",
            destination => destination == target);
        await Assert.That(Encoding.ASCII.GetString(request)).IsEqualTo(
            "GET_PARAMETER rtsp://media.example.test/live RTSP/2.0\r\nCSeq: 4\r\nSession: selected\r\nRange:\r\nRTP-Info:\r\n\r\n");
        await Assert.That(() => MediaRtspSignaling.CreatePlaybackSynchronizationRequest(endpoint, target, 4,
            "selected", _ => false)).Throws<UnauthorizedAccessException>();
    }

    [Test]
    public async Task RtspSynchronizationQueryChecksPositionStateAndEstablishedTrackIdentity()
    {
        var endpoint = EndpointDefinition.MaterializeMedia(ValidEndpoint("RTSP/2.0", "consumer"));
        var requestUri = new Uri("rtsp://media.example.test/live/aggregate");
        var track = new Uri("rtsp://media.example.test/live/audio");
        const string position = "Range: npt=20.25-\r\n";
        const string coordinates = "RTP-Info: url=\"audio\" ssrc=00000001:seq=42;rtptime=8000\r\n";

        MediaRtspPlaybackSynchronization Read(bool playing, string fields, string session = "selected") =>
            MediaRtspSignaling.ReadPlaybackSynchronizationResponse(endpoint, requestUri, 4, "selected", playing,
                Encoding.ASCII.GetBytes("RTSP/2.0 200 OK\r\nCSeq: 4\r\nSession: " + session + "\r\n" + fields + "\r\n"),
                [track]);

        var active = Read(true, position + coordinates + "Scale: 2\r\n");
        await Assert.That(active.Range).IsEqualTo("npt=20.25-");
        await Assert.That(active.Scale).IsEqualTo("2");
        await Assert.That(active.Tracks.Single()).IsEqualTo(new MediaRtspSsrcStart(track, 1, 42, 8000));
        var paused = Read(false, position + "RTP-Info:\r\n");
        await Assert.That(paused.Range).IsEqualTo("npt=20.25-");
        await Assert.That(paused.Tracks).IsEmpty();
        await Assert.That(Read(false, "Range:\r\nRTP-Info:\r\n").Range).IsNull();
        await Assert.That(() => Read(true, position + "RTP-Info:\r\n")).Throws<InvalidDataException>();
        await Assert.That(() => Read(true, "Range: npt=now-\r\n" + coordinates)).Throws<InvalidDataException>();
        await Assert.That(() => Read(true, position + coordinates.Replace("\"audio\"", "\"other\"", StringComparison.Ordinal)))
            .Throws<InvalidDataException>();
        await Assert.That(() => Read(true, position + coordinates + "Scale: 0\r\n")).Throws<InvalidDataException>();
        await Assert.That(() => Read(true, position + coordinates, session: "other")).Throws<InvalidDataException>();
        await Assert.That(() => Read(false, position + coordinates)).Throws<InvalidDataException>();
        await Assert.That(() => Read(false, position)).Throws<InvalidDataException>();
        await Assert.That(() => Read(false, "RTP-Info:\r\n")).Throws<InvalidDataException>();
    }

    [Test]
    public async Task RtspMediaRangeQueryUsesAuthorizedSessionAndEmptyHeader()
    {
        var endpoint = EndpointDefinition.MaterializeMedia(ValidEndpoint("RTSP/2.0", "consumer"));
        var target = new Uri("rtsp://media.example.test/live");
        var request = MediaRtspSignaling.CreatePlaybackMediaRangeRequest(endpoint, target, 4, "selected",
            destination => destination == target);
        await Assert.That(Encoding.ASCII.GetString(request)).IsEqualTo(
            "GET_PARAMETER rtsp://media.example.test/live RTSP/2.0\r\nCSeq: 4\r\nSession: selected\r\nMedia-Range:\r\n\r\n");
        await Assert.That(() => MediaRtspSignaling.CreatePlaybackMediaRangeRequest(endpoint, target, 4, "selected", _ => false))
            .Throws<UnauthorizedAccessException>();
        var legacy = EndpointDefinition.MaterializeMedia(ValidEndpoint("RTSP/1.0", "consumer"));
        await Assert.That(() => MediaRtspSignaling.CreatePlaybackMediaRangeRequest(legacy, target, 4, "selected", _ => true))
            .Throws<ArgumentException>();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task RtspMediaRangeQueryRequiresTheSelectedSessionAndAllAdvertisedUnits(bool udp)
    {
        var endpoint = EndpointDefinition.MaterializeMedia(ValidEndpoint("RTSP/2.0", "consumer"));
        var transport = udp
            ? "RTP/AVP/UDP;unicast;dest_addr=\":3056\"/\":3057\";src_addr=\"media.example.test:5000\"/\"media.example.test:5001\""
            : "RTP/AVP/TCP;unicast;interleaved=0-1";
        var setup = Encoding.ASCII.GetBytes("RTSP/2.0 200 OK\r\nCSeq: 2\r\nSession: selected\r\nTransport: " +
            transport + "\r\nAccept-Ranges: npt, clock\r\nMedia-Properties: Dynamic\r\n\r\n");
        string Read(string fields, int cseq = 4)
        {
            var response = Encoding.ASCII.GetBytes("RTSP/2.0 200 OK\r\nCSeq: 4\r\n" + fields + "\r\n");
            return udp
                ? MediaRtspSignaling.ReadPlaybackMediaRangeResponse(endpoint, cseq,
                    MediaRtspSignaling.ReadPlaybackUdpSetupDetails(endpoint, 2, 3056, 3057, setup), response)
                : MediaRtspSignaling.ReadPlaybackMediaRangeResponse(endpoint, cseq,
                    MediaRtspSignaling.ReadPlaybackInterleavedSetupDetails(endpoint, 2, setup), response);
        }

        const string current = "npt=10-40, clock=20260101T000000Z-";
        await Assert.That(Read($"Session: selected\r\nMedia-Range: {current}\r\n")).IsEqualTo(current);
        await Assert.That(() => Read($"Session: selected\r\nMedia-Range: {current}\r\n", cseq: 5)).Throws<InvalidDataException>();
        await Assert.That(() => Read($"Session: other\r\nMedia-Range: {current}\r\n")).Throws<InvalidDataException>();
        await Assert.That(() => Read($"Media-Range: {current}\r\n")).Throws<InvalidDataException>();
        await Assert.That(() => Read("Session: selected\r\n")).Throws<InvalidDataException>();
        await Assert.That(() => Read("Session: selected\r\nMedia-Range:\r\n")).Throws<InvalidDataException>();
        await Assert.That(() => Read("Session: selected\r\nMedia-Range: npt=10-40\r\n")).Throws<InvalidDataException>();
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task RtspDynamicMediaChangeRequiresTheAdvertisedRanges(bool udp, bool pause)
    {
        var endpoint = EndpointDefinition.MaterializeMedia(ValidEndpoint("RTSP/2.0", "consumer"));
        var transport = udp
            ? "RTP/AVP/UDP;unicast;dest_addr=\":3056\"/\":3057\";src_addr=\"media.example.test:5000\"/\"media.example.test:5001\""
            : "RTP/AVP/TCP;unicast;interleaved=0-1";
        var setup = Encoding.ASCII.GetBytes("RTSP/2.0 200 OK\r\nCSeq: 2\r\nSession: selected\r\nTransport: " +
            transport + "\r\nAccept-Ranges: npt, clock\r\nMedia-Properties: Dynamic\r\n\r\n");
        const string fields = "RTSP/2.0 200 OK\r\nCSeq: 3\r\nSession: selected\r\nRange: npt=20-\r\n";

        MediaRtspPlaybackResponse Read(bool dynamicMediaChanged, string additionalFields)
        {
            var response = Encoding.ASCII.GetBytes(fields + additionalFields + "\r\n");
            if (udp)
            {
                var selected = MediaRtspSignaling.ReadPlaybackUdpSetupDetails(endpoint, 2, 3056, 3057, setup);
                return pause
                    ? MediaRtspSignaling.ReadUdpPlaybackPauseDetails(endpoint, 3, selected, response, dynamicMediaChanged)
                    : MediaRtspSignaling.ReadUdpPlaybackPlayDetails(endpoint, 3, selected, response, dynamicMediaChanged);
            }
            var interleaved = MediaRtspSignaling.ReadPlaybackInterleavedSetupDetails(endpoint, 2, setup);
            return pause
                ? MediaRtspSignaling.ReadPlaybackPauseDetails(endpoint, 3, interleaved, response, dynamicMediaChanged)
                : MediaRtspSignaling.ReadPlaybackPlayDetails(endpoint, 3, interleaved, response, dynamicMediaChanged);
        }

        await Assert.That(Read(false, "").MediaRange).IsNull();
        await Assert.That(() => Read(true, "")).Throws<InvalidDataException>();
        await Assert.That(() => Read(true, "Media-Range: npt=0-40\r\n")).Throws<InvalidDataException>();
        const string currentRange = "npt=0-40, clock=20260101T000000Z-";
        await Assert.That(Read(true, $"Media-Range: {currentRange}\r\n").MediaRange).IsEqualTo(currentRange);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task RtspPlaybackRequiresTheMediaRangeEvenWhenThePeerDoesNotRepeatSetupProperties(bool pause)
    {
        var endpoint = EndpointDefinition.MaterializeMedia(ValidEndpoint("RTSP/2.0", "consumer"));
        var setup = MediaRtspSignaling.ReadPlaybackInterleavedSetupDetails(endpoint, 2, Encoding.ASCII.GetBytes(
            "RTSP/2.0 200 OK\r\nCSeq: 2\r\nSession: selected\r\nTransport: RTP/AVP/TCP;unicast;interleaved=0-1\r\n" +
            "Accept-Ranges: npt, clock\r\nMedia-Properties: No-Seeking, Time-Progressing\r\n" +
            "Media-Range: npt=0-now, clock=20260101T000000Z-\r\n\r\n"));
        const string fields = "RTSP/2.0 200 OK\r\nCSeq: 4\r\nSession: selected\r\nRange: npt=30.5-\r\n";

        MediaRtspPlaybackResponse Read(string additionalFields)
        {
            var response = Encoding.ASCII.GetBytes(fields + additionalFields + "\r\n");
            return pause
                ? MediaRtspSignaling.ReadPlaybackPauseDetails(endpoint, 4, setup, response)
                : MediaRtspSignaling.ReadPlaybackPlayDetails(endpoint, 4, setup, response);
        }

        await Assert.That(() => Read("")).Throws<InvalidDataException>();
        await Assert.That(() => Read("Media-Range: \r\n")).Throws<InvalidDataException>();
        await Assert.That(() => Read("Media-Range: npt=20-40\r\n")).Throws<InvalidDataException>();
        await Assert.That(() => Read("Media-Range: npt=20-40, vendor=\"x, clock=20260101T000000Z-\"\r\n"))
            .Throws<InvalidDataException>();
        await Assert.That(() => Read("Media-Range: npt=invalid, clock=20260101T000000Z-\r\n")).Throws<InvalidDataException>();
        await Assert.That(() => Read("Media-Range: npt=20-40, clock=20260230T000000Z-\r\n")).Throws<InvalidDataException>();
        await Assert.That(() => Read("Media-Range: npt=20-40, clock=20260101T000000Z-, vendor=one two\r\n"))
            .Throws<InvalidDataException>();
        await Assert.That(() => Read("Media-Range: npt=20-40, clock=20260101T000000Z-, vendor=\"one\\q\"\r\n"))
            .Throws<InvalidDataException>();
        var result = Read("Media-Range: clock=20260101T000000Z-, npt=20-40, npt=45-60\r\n");
        const string ordered = "clock=20260101T000000Z-, npt=00:00:20.9-21, npt=21.000000001-, npt=9999999999999999999:00:00-";
        await Assert.That(Read($"Media-Range: {ordered}\r\n").MediaRange).IsEqualTo(ordered);
        const string clockOrdered = "clock=20261231T235959.999999999Z-, npt=20-40, clock=20261231T235960Z-, clock=20270101T000000Z-";
        await Assert.That(Read($"Media-Range: {clockOrdered}\r\n").MediaRange).IsEqualTo(clockOrdered);
        const string smpteOrdered = "npt=20-40, clock=20260101T000000Z-, smpte-25=0:00:20:24.99-, " +
            "smpte=0:00:30-, smpte-25=0:00:21-";
        await Assert.That(Read($"Media-Range: {smpteOrdered}\r\n").MediaRange).IsEqualTo(smpteOrdered);
        foreach (var unorderedSmpte in new[]
        {
            "smpte-25=0:00:20-, SMPTE-25=00:00:20:0.00-",
            "smpte-25=0:00:20:24.02-, smpte-25=0:00:20:24.01-",
            "smpte-25=0:00:21-, smpte-25=-0:00:22, smpte-25=0:00:20:24.99-"
        })
        {
            var failure = await Assert.That(() => Read($"Media-Range: npt=20-40, clock=20260101T000000Z-, {unorderedSmpte}\r\n"))
                .Throws<InvalidDataException>();
            await Assert.That(failure!.Message).Contains("order Media-Range smpte-25 starts");
        }
        foreach (var unorderedClock in new[]
        {
            "clock=20261231T240000Z-, clock=20270101T000000.0Z-",
            "clock=20270101T000000.000000002Z-, clock=20270101T000000.000000001Z-"
        })
        {
            var failure = await Assert.That(() => Read($"Media-Range: npt=20-40, {unorderedClock}\r\n"))
                .Throws<InvalidDataException>();
            await Assert.That(failure!.Message).Contains("order Media-Range clock starts");
        }
        foreach (var unordered in new[] { "npt=20.1-40, npt=00:00:20.10-45", "npt=45-60, npt=now-, npt=20-40" })
        {
            var failure = await Assert.That(() => Read($"Media-Range: clock=20260101T000000Z-, {unordered}\r\n"))
                .Throws<InvalidDataException>();
            await Assert.That(failure!.Message).Contains("order Media-Range NPT starts");
        }
        await Assert.That(result.MediaRange).IsEqualTo("clock=20260101T000000Z-, npt=20-40, npt=45-60");
        await Assert.That(result.MediaProperties).IsNull();
        const string extensionRange = "npt=20-40, clock=20260101T000000Z-, vendor=local:\"one, \\\"two\\\"\"";
        await Assert.That(Read($"Media-Range: {extensionRange}\r\n").MediaRange).IsEqualTo(extensionRange);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task RtspPlaybackDetailsRetainUpdatedMediaWindowAndRtpInfo(bool pause)
    {
        var endpoint = EndpointDefinition.MaterializeMedia(ValidEndpoint("RTSP/2.0", "consumer"));
        const string fields = "RTSP/2.0 200 OK\r\nCSeq: 4\r\nSession: selected\r\nRange: npt=30.5-\r\n" +
            "Media-Properties: No-Seeking, Time-Progressing\r\n" +
            "RTP-Info: url=\"track%2F1\" ssrc=11223344:seq=42;rtptime=8000\r\n" +
            "rtp-info: url=\"track2\"\r\n ssrc=AABBCCDD:seq=21;rtptime=9000\r\n";

        MediaRtspPlaybackResponse Read(string additionalFields)
        {
            var response = Encoding.ASCII.GetBytes(fields + additionalFields + "\r\n");
            return pause
                ? MediaRtspSignaling.ReadPlaybackPauseDetails(endpoint, 4, "selected", response)
                : MediaRtspSignaling.ReadPlaybackPlayDetails(endpoint, 4, "selected", response);
        }

        var result = Read("Media-Range: npt=20-40\r\n");
        await Assert.That(result.Range).IsEqualTo("npt=30.5-");
        await Assert.That(result.MediaProperties).IsEqualTo("No-Seeking, Time-Progressing");
        await Assert.That(result.MediaRange).IsEqualTo("npt=20-40");
        await Assert.That(result.RtpInfo).IsEqualTo("url=\"track%2F1\" ssrc=11223344:seq=42;rtptime=8000, " +
            "url=\"track2\" ssrc=AABBCCDD:seq=21;rtptime=9000");
        await Assert.That(() => Read("")).Throws<InvalidDataException>();
    }

    [Test]
    public async Task RtspTwoPausePreservesThePausePointAndRangedPlayUsesTheSelectedRange()
    {
        var endpoint = EndpointDefinition.MaterializeMedia(ValidEndpoint("RTSP/2.0", "consumer"));
        var target = new Uri("rtsp://media.example.test/live");
        var pause = MediaRtspSignaling.CreatePlaybackPauseRequest(endpoint, target, 4, "selected", uri => uri == target);
        await Assert.That(Encoding.ASCII.GetString(pause)).IsEqualTo(
            $"PAUSE {target.AbsoluteUri} RTSP/2.0\r\nCSeq: 4\r\nSession: selected\r\n\r\n");
        var range = MediaRtspSignaling.ReadPlaybackPauseResponse(endpoint, 4, "selected",
            "RTSP/2.0 200 OK\r\nCSeq: 4\r\nSession: selected\r\nRange: npt=30.5-\r\n\r\n"u8.ToArray());
        await Assert.That(range).IsEqualTo("npt=30.5-");
        var play = MediaRtspSignaling.CreatePlaybackPlayRequest(endpoint, target, 5, "selected", "npt=now-", uri => uri == target);
        await Assert.That(Encoding.ASCII.GetString(play)).IsEqualTo(
            $"PLAY {target.AbsoluteUri} RTSP/2.0\r\nCSeq: 5\r\nSession: selected\r\nRange: npt=now-\r\n\r\n");
        await Assert.That(() => MediaRtspSignaling.ReadPlaybackPauseResponse(endpoint, 4, "selected",
            "RTSP/2.0 200 OK\r\nCSeq: 4\r\nSession: selected\r\n\r\n"u8.ToArray())).Throws<InvalidDataException>();
        await Assert.That(() => MediaRtspSignaling.CreatePlaybackPlayRequest(endpoint, target, 5, "selected",
            "npt=1.-", _ => throw new InvalidOperationException("No valid request to authorize."))).Throws<ArgumentException>();
    }

    [Test]
    [Arguments("Session: selected\r\nRange: npt=now-\r\n", "npt=now-")]
    [Arguments("Session: selected;timeout=30\r\nRange: npt=00:03:04.25-456.000000001\r\n", "npt=00:03:04.25-456.000000001")]
    [Arguments("Session: selected\r\nRange: npt=-12\r\n", "npt=-12")]
    [Arguments("Session: other\r\nRange: npt=0-\r\n", null)]
    [Arguments("Range: npt=0-\r\n", null)]
    [Arguments("Session: selected\r\n", null)]
    [Arguments("Session: selected\r\nRange: clock=20260101T000000Z-\r\n", null)]
    [Arguments("Session: selected\r\nRange: npt=-\r\n", null)]
    [Arguments("Session: selected\r\nRange: npt=01:60:00-\r\n", null)]
    [Arguments("Session: selected\r\nRange: npt=1.0000000001-\r\n", null)]
    [Arguments("Session: selected\r\nRange: npt=0-\r\nrange: npt=1-\r\n", null)]
    public async Task RtspTwoPlayConfirmsTheSelectedSessionAndPreservesOnlyAValidNptRange(string headers, string? expected)
    {
        var endpoint = EndpointDefinition.MaterializeMedia(ValidEndpoint("RTSP/2.0", "consumer"));
        var response = Encoding.ASCII.GetBytes("RTSP/2.0 200 OK\r\nCSeq: 3\r\n" + headers + "\r\n");
        if (expected is not null)
        {
            await Assert.That(MediaRtspSignaling.ReadPlaybackPlayResponse(endpoint, 3, "selected", response)).IsEqualTo(expected);
        }
        else
        {
            await Assert.That(() => MediaRtspSignaling.ReadPlaybackPlayResponse(endpoint, 3, "selected", response))
                .Throws<InvalidDataException>();
        }
    }

    [Test]
    [Arguments("0.000", "now-", false)]
    [Arguments("0", "-30", false)]
    [Arguments("0", "00:00:20.125-", true)]
    public async Task RtspTwoLivePlayRequiresAnExplicitStartWhenSetupDisallowsSeekingAndRetention(
        string retention, string range, bool accepted)
    {
        var endpoint = EndpointDefinition.MaterializeMedia(ValidEndpoint("RTSP/2.0", "consumer"));
        var setup = MediaRtspSignaling.ReadPlaybackInterleavedSetupDetails(endpoint, 2, Encoding.ASCII.GetBytes(
            "RTSP/2.0 200 OK\r\nCSeq: 2\r\nSession: selected\r\nTransport: RTP/AVP/TCP;unicast;interleaved=6-7\r\n" +
            $"Accept-Ranges: npt\r\nMedia-Properties: No-Seeking, Time-Progressing, Time-Duration={retention}\r\n" +
            "Media-Range: npt=0-now\r\n\r\n"));
        var response = Encoding.ASCII.GetBytes(
            $"RTSP/2.0 200 OK\r\nCSeq: 3\r\nSession: selected\r\nRange: npt={range}\r\nMedia-Range: npt=0-now\r\n\r\n");
        if (accepted)
        {
            await Assert.That(MediaRtspSignaling.ReadPlaybackPlayDetails(endpoint, 3, setup, response).Range)
                .IsEqualTo("npt=" + range);
        }
        else
        {
            var failure = await Assert.That(() => MediaRtspSignaling.ReadPlaybackPlayDetails(endpoint, 3, setup, response))
                .Throws<InvalidDataException>();
            await Assert.That(failure!.Message).Contains("explicit numeric NPT start");
        }
    }

    [Test]
    [Arguments(null, true)]
    [Arguments("0.000000001", true)]
    [Arguments("-2.5", true)]
    [Arguments("-0.000", false)]
    [Arguments("1e2", false)]
    [Arguments("1, 2", false)]
    public async Task RtspTwoPlayValidatesAndRetainsTheActualScale(string? scale, bool accepted)
    {
        var endpoint = EndpointDefinition.MaterializeMedia(ValidEndpoint("RTSP/2.0", "consumer"));
        var response = Encoding.ASCII.GetBytes("RTSP/2.0 200 OK\r\nCSeq: 3\r\nSession: selected\r\nRange: npt=20-\r\n" +
            (scale is null ? "" : $"Scale: {scale}\r\n") + "\r\n");
        if (accepted)
        {
            await Assert.That(MediaRtspSignaling.ReadPlaybackPlayDetails(endpoint, 3, "selected", response).Scale)
                .IsEqualTo(scale);
        }
        else
        {
            var failure = await Assert.That(() => MediaRtspSignaling.ReadPlaybackPlayDetails(endpoint, 3, "selected", response))
                .Throws<InvalidDataException>();
            await Assert.That(failure!.Message).Contains("invalid Scale value");
        }
    }

    [Test]
    [Arguments("-3.5", "00:00:15.1-10", true)]
    [Arguments("-3.5", "10-15", false)]
    [Arguments("-1", "10.0-00:00:10", false)]
    [Arguments("0.5", "15-10", false)]
    [Arguments(null, "15-10", false)]
    [Arguments(null, "10-15", true)]
    public async Task RtspTwoPlayRangeDirectionMustAgreeWithScale(string? scale, string range, bool accepted)
    {
        var endpoint = EndpointDefinition.MaterializeMedia(ValidEndpoint("RTSP/2.0", "consumer"));
        var response = Encoding.ASCII.GetBytes(
            $"RTSP/2.0 200 OK\r\nCSeq: 3\r\nSession: selected\r\nRange: npt={range}\r\n" +
            (scale is null ? "" : $"Scale: {scale}\r\n") + "\r\n");
        if (accepted)
        {
            await Assert.That(MediaRtspSignaling.ReadPlaybackPlayDetails(endpoint, 3, "selected", response).Range)
                .IsEqualTo("npt=" + range);
        }
        else
        {
            var failure = await Assert.That(() => MediaRtspSignaling.ReadPlaybackPlayDetails(endpoint, 3, "selected", response))
                .Throws<InvalidDataException>();
            await Assert.That(failure!.Message).Contains("Range direction does not agree with Scale");
        }
    }

    [Test]
    [Arguments("-3.5", "00:00:15.1-0", true)]
    [Arguments("0.5", "10-", true)]
    [Arguments("-1", "10-", false)]
    [Arguments("-1", "10-15", false)]
    [Arguments(null, "15-10", false)]
    [Arguments("1\r\nCSeq: 7", "10-15", false)]
    public async Task RtspTwoRangedPlayRequestsValidateScaleBeforeAuthorizingTheDestination(string? scale, string range, bool accepted)
    {
        var endpoint = EndpointDefinition.MaterializeMedia(ValidEndpoint("RTSP/2.0", "consumer"));
        var target = new Uri("rtsp://media.example.test/live");
        var authorized = false;
        bool Authorize(Uri uri) => authorized = uri == target;
        byte[] Create() => scale is null
            ? MediaRtspSignaling.CreatePlaybackPlayRequest(endpoint, target, 3, "selected", "npt=" + range, Authorize)
            : MediaRtspSignaling.CreatePlaybackPlayRequest(endpoint, target, 3, "selected", "npt=" + range, scale, Authorize);
        if (accepted)
        {
            await Assert.That(Encoding.ASCII.GetString(Create())).IsEqualTo(
                $"PLAY {target.AbsoluteUri} RTSP/2.0\r\nCSeq: 3\r\nSession: selected\r\nRange: npt={range}\r\nScale: {scale}\r\n\r\n");
        }
        else
        {
            await Assert.That(() => Create()).Throws<ArgumentException>();
        }
        await Assert.That(authorized).IsEqualTo(accepted);
    }

    [Test]
    [Arguments("30.5-40", null, true)]
    [Arguments("30.5-0", "-2", true)]
    [Arguments("-40", null, false)]
    [Arguments("now-", null, false)]
    public async Task RtspTwoResumesASeekablePauseRangeWithNext(string range, string? scale, bool accepted)
    {
        var endpoint = EndpointDefinition.MaterializeMedia(ValidEndpoint("RTSP/2.0", "consumer"));
        var target = new Uri("rtsp://media.example.test/live");
        var scaleHeader = scale is null ? "" : $"Scale: {scale}\r\n";
        var response = Encoding.ASCII.GetBytes(
            $"RTSP/2.0 200 OK\r\nCSeq: 4\r\nSession: selected\r\nRange: npt={range}\r\n{scaleHeader}\r\n");
        if (!accepted)
        {
            var failure = await Assert.That(() => MediaRtspSignaling.ReadPlaybackPauseDetails(endpoint, 4, "selected", response))
                .Throws<InvalidDataException>();
            await Assert.That(failure!.Message).Contains("numeric NPT pause point");
            return;
        }
        var pause = MediaRtspSignaling.ReadPlaybackPauseDetails(endpoint, 4, "selected", response);
        var request = MediaRtspSignaling.CreatePlaybackResumeRequest(endpoint, target, 5, "selected", pause, uri => uri == target);
        await Assert.That(Encoding.ASCII.GetString(request)).IsEqualTo(
            $"PLAY {target.AbsoluteUri} RTSP/2.0\r\nCSeq: 5\r\nSession: selected\r\nRange: npt={range}\r\n{scaleHeader}Seek-Style: Next\r\n\r\n");
    }

    [Test]
    [Arguments(null, true, null, "requires Seek-Style")]
    [Arguments(null, false, null, null)]
    [Arguments("First-Prior", true, "First-Prior", null)]
    [Arguments("Vendor-Policy", true, null, null)]
    [Arguments("First-Prior, Next", true, null, "invalid Seek-Style")]
    [Arguments("Next\r\nSeek-Style: RAP", true, null, "repeats a singleton")]
    public async Task RtspTwoPlayReportsKnownSeekStyleAndRequiresItForRandomAccess(
        string? seekStyle, bool randomAccess, string? expected, string? error)
    {
        var endpoint = EndpointDefinition.MaterializeMedia(ValidEndpoint("RTSP/2.0", "consumer"));
        var setup = MediaRtspSignaling.ReadPlaybackInterleavedSetupDetails(endpoint, 2, Encoding.ASCII.GetBytes(
            "RTSP/2.0 200 OK\r\nCSeq: 2\r\nSession: selected\r\nTransport: RTP/AVP/TCP;unicast;interleaved=6-7\r\n" +
            $"Accept-Ranges: npt\r\nMedia-Properties: {(randomAccess ? "Random-Access=2.5" : "No-Seeking")}, Immutable\r\n\r\n"));
        var response = Encoding.ASCII.GetBytes("RTSP/2.0 200 OK\r\nCSeq: 3\r\nSession: selected\r\nRange: npt=20-40\r\n" +
            (seekStyle is null ? "" : $"Seek-Style: {seekStyle}\r\n") + "\r\n");
        if (error is null)
        {
            var details = MediaRtspSignaling.ReadPlaybackPlayDetails(endpoint, 3, setup, response);
            await Assert.That(details.SeekStyle).IsEqualTo(expected);
            await Assert.That(details.Range).IsEqualTo("npt=20-40");
        }
        else
        {
            var failure = await Assert.That(() => MediaRtspSignaling.ReadPlaybackPlayDetails(endpoint, 3, setup, response))
                .Throws<InvalidDataException>();
            await Assert.That(failure!.Message).Contains(error);
        }
    }

    [Test]
    [Arguments("No-Seeking, Time-Progressing, Time-Duration=0.0")]
    [Arguments("Time-Progressing, Time-Duration=0")]
    [Arguments("Beginning-Only, Immutable")]
    public async Task RtspTwoRangedResumeHonorsTheRetainedSetupMediaProperties(string properties)
    {
        var endpoint = EndpointDefinition.MaterializeMedia(ValidEndpoint("RTSP/2.0", "consumer"));
        var target = new Uri("rtsp://media.example.test/live");
        var setup = MediaRtspSignaling.ReadPlaybackInterleavedSetupDetails(endpoint, 2, Encoding.ASCII.GetBytes(
            "RTSP/2.0 200 OK\r\nCSeq: 2\r\nSession: selected\r\nTransport: RTP/AVP/TCP;unicast;interleaved=6-7\r\n" +
            $"Accept-Ranges: npt\r\nMedia-Properties: {properties}\r\nMedia-Range: npt=0-now\r\n\r\n"));
        var pause = MediaRtspSignaling.ReadPlaybackPauseDetails(endpoint, 4, setup,
            "RTSP/2.0 200 OK\r\nCSeq: 4\r\nSession: selected\r\nRange: npt=30.5-\r\nMedia-Range: npt=0-now\r\n\r\n"u8.ToArray());
        var failure = await Assert.That(() => MediaRtspSignaling.CreatePlaybackResumeRequest(endpoint, target, 5, "selected", pause,
            _ => throw new InvalidOperationException("The unsupported resume must not reach authorization.")))
            .Throws<ArgumentException>();
        await Assert.That(failure!.Message).Contains("do not allow resuming a range");
    }

    [Test]
    [Arguments("other-session")]
    [Arguments("changed-range")]
    [Arguments("play")]
    [Arguments("unverified")]
    public async Task RtspTwoResumeRequiresAnUnchangedPauseAcknowledgmentForTheSameSession(string scenario)
    {
        var endpoint = EndpointDefinition.MaterializeMedia(ValidEndpoint("RTSP/2.0", "consumer"));
        var target = new Uri("rtsp://media.example.test/live");
        var response = "RTSP/2.0 200 OK\r\nCSeq: 4\r\nSession: selected\r\nRange: npt=30.5-\r\n\r\n"u8.ToArray();
        var pause = MediaRtspSignaling.ReadPlaybackPauseDetails(endpoint, 4, "selected", response);
        var details = scenario switch
        {
            "changed-range" => pause with { Range = "npt=10-" },
            "play" => MediaRtspSignaling.ReadPlaybackPlayDetails(endpoint, 4, "selected", response),
            "unverified" => new MediaRtspPlaybackResponse("npt=30.5-", null, null, null),
            _ => pause
        };
        var session = scenario == "other-session" ? "another" : "selected";
        var failure = await Assert.That(() => MediaRtspSignaling.CreatePlaybackResumeRequest(endpoint, target, 5, session, details,
            _ => throw new InvalidOperationException("The unchecked resume must not reach authorization.")))
            .Throws<ArgumentException>();
        await Assert.That(failure!.Message).Contains("unchanged PAUSE acknowledgment for the selected session");
    }

    [Test]
    public async Task RtspTwoSetupCombinesFoldedAndRepeatedListFieldsWithoutLosingOrder()
    {
        var endpoint = EndpointDefinition.MaterializeMedia(ValidEndpoint("RTSP/2.0", "consumer"));
        var reply = """
            RTSP/2.0 200 OK
            CSeq: 12
            Session: selected
            Transport: RTP/AVP/TCP;unicast;
             interleaved=6-7
            Accept-Ranges: npt
            accept-ranges: clock,
              smpte
            Media-Properties: No-Seeking,
               Time-Progressing
            media-properties: Time-Duration=0
            Media-Range: npt=0-now,
               clock=20260101T000000.123456789Z-
            media-range: smpte=0:00:00:29.99-
            """.Replace("\n", "\r\n", StringComparison.Ordinal) + "\r\n\r\n";
        var setup = MediaRtspSignaling.ReadPlaybackInterleavedSetupDetails(endpoint, 12, Encoding.ASCII.GetBytes(reply));
        await Assert.That(setup.RtpChannel).IsEqualTo((byte)6);
        await Assert.That(setup.AcceptRanges.SequenceEqual(["npt", "clock", "smpte"])).IsTrue();
        await Assert.That(setup.MediaProperties).IsEqualTo("No-Seeking, Time-Progressing, Time-Duration=0");
        await Assert.That(setup.MediaRange).IsEqualTo("npt=0-now, clock=20260101T000000.123456789Z-, smpte=0:00:00:29.99-");
    }

    [Test]
    [Arguments(" CSeq: 12\r\n")]
    [Arguments("CSeq: 12\r\ncseq:\r\n 12\r\n")]
    [Arguments("CSeq: 12\r\nContent-Length: 0\r\n 1\r\n")]
    public async Task RtspFoldingDoesNotAdmitOrphanedContinuationsOrDuplicateSingletons(string fields)
    {
        var endpoint = EndpointDefinition.MaterializeMedia(ValidEndpoint("RTSP/2.0", "consumer"));
        await Assert.That(() => MediaRtspSignaling.ValidateTeardownResponse(endpoint, 12, "selected",
                Encoding.ASCII.GetBytes("RTSP/2.0 200 OK\r\n" + fields + "\r\n")))
            .Throws<InvalidDataException>();
    }

    [Test]
    [Arguments("Accept-Ranges: npt, clock\r\nMedia-Properties: No-Seeking, Time-Progressing\r\nMedia-Range: npt=0-now, clock=20260101T000000Z-\r\n", true)]
    [Arguments("Accept-Ranges: npt, clock\r\nMedia-Properties: No-Seeking, Time-Progressing\r\nMedia-Range: npt=0-now\r\n", false)]
    [Arguments("Accept-Ranges: npt, clock\r\nMedia-Properties: Time-Progressing\r\nMedia-Range: npt=0-now, clock=20260101T236000Z-\r\n", false)]
    [Arguments("Accept-Ranges: npt, clock\r\nMedia-Properties: Time-Progressing\r\nMedia-Range: npt=0-now, clock=20260101T000000.1234567890Z-\r\n", false)]
    [Arguments("Accept-Ranges: npt, smpte-25\r\nMedia-Properties: Time-Progressing\r\nMedia-Range: npt=0-now, smpte-25=0:00:00:25-\r\n", false)]
    [Arguments("Accept-Ranges: npt, smpte\r\nMedia-Properties: Time-Progressing\r\nMedia-Range: npt=0-now, smpte=0:60:00-\r\n", false)]
    [Arguments("Accept-Ranges: npt, smpte\r\nMedia-Properties: Time-Progressing\r\nMedia-Range: npt=0-now, smpte=0:01:00-\r\n", false)]
    [Arguments("Accept-Ranges: npt, smpte-30-drop\r\nMedia-Properties: Time-Progressing\r\nMedia-Range: npt=0-now, smpte-30-drop=0:00:59:29-0:01:00:01\r\n", false)]
    [Arguments("Accept-Ranges: npt, smpte-30-drop\r\nMedia-Properties: Time-Progressing\r\nMedia-Range: npt=0-now, smpte-30-drop=0:01:00:02-0:10:00:00\r\n", true)]
    [Arguments("Accept-Ranges: npt, smpte-25\r\nMedia-Properties: Time-Progressing\r\nMedia-Range: npt=0-now, smpte-25=0:01:00-0:02:00:01\r\n", true)]
    [Arguments("Accept-Ranges: npt\r\nMedia-Properties: No-Seeking, Time-Progressing\r\nMedia-Range: npt=invalid\r\n", false)]
    [Arguments("Accept-Ranges: npt\r\nMedia-Properties: vendor=\"a, Time-Progressing, b\"\r\n", true)]
    [Arguments("Accept-Ranges: npt\r\nMedia-Properties: vendor=one two\r\n", false)]
    [Arguments("Accept-Ranges: npt\r\nMedia-Properties: vendor=\"one\\q\"\r\n", false)]
    [Arguments("Accept-Ranges: npt\r\nMedia-Properties: vendor=\"one\"\"two\"\r\n", false)]
    [Arguments("Accept-Ranges: npt\r\nMedia-Properties: bad name=yes\r\n", false)]
    [Arguments("Accept-Ranges: npt\r\nMedia-Properties: vendor=one,,other\r\n", false)]
    [Arguments("Accept-Ranges: npt\r\nMedia-Properties: No-Seeking, Time-Progressing\r\n", false)]
    [Arguments("Accept-Ranges: npt\r\n", false)]
    [Arguments("Media-Properties: Immutable\r\n", false)]
    [Arguments("Accept-Ranges: clock\r\nMedia-Properties: Immutable\r\n", false)]
    [Arguments("Accept-Ranges: npt,\r\nMedia-Properties: Immutable\r\n", false)]
    public async Task RtspTwoSetupRequiresUsableRangeAndMediaHeaders(string mediaHeaders, bool valid)
    {
        var endpoint = EndpointDefinition.MaterializeMedia(ValidEndpoint("RTSP/2.0", "consumer"));
        var raw = Encoding.ASCII.GetBytes("RTSP/2.0 200 OK\r\nCSeq: 12\r\nSession: selected\r\n" +
            "Transport: RTP/AVP/TCP;unicast;interleaved=6-7\r\n" + mediaHeaders + "\r\n");
        if (!valid)
        {
            await Assert.That(() => MediaRtspSignaling.ReadPlaybackInterleavedSetupDetails(endpoint, 12, raw))
                .Throws<InvalidDataException>();
            return;
        }
        var details = MediaRtspSignaling.ReadPlaybackInterleavedSetupDetails(endpoint, 12, raw);
        await Assert.That(details.RtpChannel).IsEqualTo((byte)6);
        await Assert.That(details.AcceptRanges[0]).IsEqualTo("npt");
        if (mediaHeaders.Contains("npt, clock", StringComparison.Ordinal))
        {
            await Assert.That(details.AcceptRanges[1]).IsEqualTo("clock");
            await Assert.That(details.MediaProperties).IsEqualTo("No-Seeking, Time-Progressing");
            await Assert.That(details.MediaRange).IsEqualTo("npt=0-now, clock=20260101T000000Z-");
        }
        else if (mediaHeaders.Contains("npt, smpte", StringComparison.Ordinal))
        {
            var expectedUnit = mediaHeaders.Split("\r\n", StringSplitOptions.None)[0]["Accept-Ranges: npt, ".Length..];
            await Assert.That(details.AcceptRanges[1]).IsEqualTo(expectedUnit);
            await Assert.That(details.MediaProperties).IsEqualTo("Time-Progressing");
            await Assert.That(details.MediaRange).Contains(expectedUnit + "=");
        }
        else
        {
            await Assert.That(details.MediaProperties).IsEqualTo("vendor=\"a, Time-Progressing, b\"");
            await Assert.That(details.MediaRange).IsNull();
        }
    }

    [Test]
    [Arguments("\"-20, -10:-4, 0.5:1.5, 25\"", true)]
    [Arguments("\"-0.000000001,999999999999.999999999\"", true)]
    [Arguments("\"-2,0,1\"", false)]
    [Arguments("\"-0.000:1\"", false)]
    [Arguments("\"1:0.000\"", false)]
    [Arguments("\"1,,2\"", false)]
    [Arguments("\"1:2:3\"", false)]
    [Arguments("\"1e1\"", false)]
    [Arguments("\"0.0000000001\"", false)]
    [Arguments("1", false)]
    public async Task RtspTwoSetupChecksAdvertisedPlaybackScales(string scales, bool valid)
    {
        var endpoint = EndpointDefinition.MaterializeMedia(ValidEndpoint("RTSP/2.0", "consumer"));
        var properties = "Random-Access=2.5, Scales=" + scales + ", Immutable";
        var raw = Encoding.ASCII.GetBytes("RTSP/2.0 200 OK\r\nCSeq: 12\r\nSession: selected\r\n" +
            "Transport: RTP/AVP/TCP;unicast;interleaved=6-7\r\nAccept-Ranges: npt\r\n" +
            $"Media-Properties: {properties}\r\n\r\n");
        if (valid)
        {
            var setup = MediaRtspSignaling.ReadPlaybackInterleavedSetupDetails(endpoint, 12, raw);
            await Assert.That(setup.MediaProperties).IsEqualTo(properties);
        }
        else
        {
            await Assert.That(() => MediaRtspSignaling.ReadPlaybackInterleavedSetupDetails(endpoint, 12, raw))
                .Throws<InvalidDataException>();
        }
    }

    [Test]
    [Arguments("Random-Access=2.5, Immutable, Time-Limited=20280229T120000.5Z", true)]
    [Arguments("Random-Access, Immutable, Time-Duration=0.0, Vendor=\"Time-Progressing=1\"", true)]
    [Arguments("No-Seeking, Time-Limited=20260229T120000Z", false)]
    [Arguments("Random-Access, Time-Limited=20280401T126000Z", false)]
    [Arguments("Time-Limited", false)]
    [Arguments("Time-Duration", false)]
    [Arguments("Time-Duration=-1", false)]
    [Arguments("Random-Access=", false)]
    [Arguments("Random-Access=1e2", false)]
    [Arguments("Time-Progressing=true", false)]
    [Arguments("Immutable=1", false)]
    public async Task RtspTwoPauseChecksKnownMediaPropertyValues(string properties, bool valid)
    {
        var endpoint = EndpointDefinition.MaterializeMedia(ValidEndpoint("RTSP/2.0", "consumer"));
        var raw = Encoding.ASCII.GetBytes("RTSP/2.0 200 OK\r\nCSeq: 12\r\nSession: selected\r\n" +
            $"Range: npt=1-\r\nMedia-Properties: {properties}\r\n\r\n");
        if (valid)
        {
            var pause = MediaRtspSignaling.ReadPlaybackPauseDetails(endpoint, 12, "selected", raw);
            await Assert.That(pause.MediaProperties).IsEqualTo(properties);
        }
        else
        {
            await Assert.That(() => MediaRtspSignaling.ReadPlaybackPauseDetails(endpoint, 12, "selected", raw))
                .Throws<InvalidDataException>();
        }
    }

    [Test]
    [Arguments("RTSP/2.0", "valid", true)]
    [Arguments("RTSP/2.0", "invalid-utf8", false)]
    [Arguments("RTSP/2.0", "invalid-name", false)]
    [Arguments("RTSP/2.0", "invalid-session", false)]
    [Arguments("RTSP/1.0", "valid", false)]
    public async Task RtspTwoAcceptsUtf8TextWithoutRelaxingAsciiFieldSyntax(string revision, string shape, bool valid)
    {
        var endpoint = EndpointDefinition.MaterializeMedia(ValidEndpoint(revision, "consumer"));
        const string properties = "Immutable, vendor=\"caf\u00e9\"";
        const string range = "npt=0-5, vendor=\"caf\u00e9\"";
        var name = shape == "invalid-name" ? "M\u00e9dia-Range" : "Media-Range";
        var session = shape == "invalid-session" ? "s\u00e9lected" : "selected";
        var response = Encoding.UTF8.GetBytes($"{revision} 200 R\u00e9ussi\r\nCSeq: 4\r\nSession: {session}\r\n" +
            $"Range: npt=0-5\r\nMedia-Properties: {properties}\r\n{name}: {range}\r\n\r\n");
        if (shape == "invalid-utf8") { response[Array.IndexOf(response, (byte)0xa9)] = 0xff; }
        if (!valid)
        {
            await Assert.That(() => MediaRtspSignaling.ReadPlaybackPauseDetails(endpoint, 4, "selected", response))
                .Throws<InvalidDataException>();
            return;
        }
        var pause = MediaRtspSignaling.ReadPlaybackPauseDetails(endpoint, 4, "selected", response);
        await Assert.That(pause.MediaProperties).IsEqualTo(properties);
        await Assert.That(pause.MediaRange).IsEqualTo(range);
    }

    [Test]
    public async Task RtspInterleavedReaderDistinguishesPartialPacketsAndLeavesTrailingMessages()
    {
        byte[] response = [(byte)'$', 7, 0, 3, 0x80, 0x01, 0x02, (byte)'R', (byte)'T'];
        foreach (var length in new[] { 0, 3, 6 })
        {
            var read = MediaRtspSignaling.TryReadInterleavedPacket(response.AsMemory(0, length),
                out _, out var packet, out var consumed);
            await Assert.That(read).IsFalse();
            await Assert.That(packet.IsEmpty).IsTrue();
            await Assert.That(consumed).IsEqualTo(0);
        }
        var complete = MediaRtspSignaling.TryReadInterleavedPacket(response, out var channel, out var frame, out var count);
        await Assert.That(complete).IsTrue();
        await Assert.That(channel).IsEqualTo((byte)7);
        await Assert.That(Convert.ToHexString(frame.Span)).IsEqualTo("800102");
        await Assert.That(Encoding.ASCII.GetString(response.AsSpan(count))).IsEqualTo("RT");
        await Assert.That(() => MediaRtspSignaling.TryReadInterleavedPacket(response.AsMemory(count),
            out _, out _, out _)).Throws<InvalidDataException>();
        await Assert.That(() => MediaRtspSignaling.TryReadInterleavedPacket(new byte[] { (byte)'$', 7, 0, 0 },
            out _, out _, out _)).Throws<InvalidDataException>();
    }

    [Test]
    public async Task RtspInterleavedFramingPreservesThePacketAndUsesNetworkByteOrderAtTheLengthLimit()
    {
        var packet = new byte[ushort.MaxValue];
        packet[0] = 0x80;
        packet[^1] = 0x42;
        var frame = new byte[packet.Length + 5];
        frame[^1] = 0x7f;
        var count = MediaRtspSignaling.WriteInterleavedPacket(255, packet, frame);
        await Assert.That(count).IsEqualTo(packet.Length + 4);
        await Assert.That(Convert.ToHexString(frame.AsSpan(0, 4))).IsEqualTo("24FFFFFF");
        await Assert.That(frame.AsSpan(4, packet.Length).SequenceEqual(packet)).IsTrue();
        await Assert.That(frame[^1]).IsEqualTo((byte)0x7f);
        await Assert.That(() => MediaRtspSignaling.WriteInterleavedPacket(0, new byte[packet.Length + 1], frame))
            .Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => MediaRtspSignaling.WriteInterleavedPacket(0, packet, frame.AsSpan(0, count - 1)))
            .Throws<ArgumentException>();
    }

    [Test]
    [Arguments("RTP/AVP/TCP;unicast;interleaved=4-5;mode=\"RECORD\"", "s-1;timeout=60", true)]
    [Arguments("RTP/AVP/TCP;unicast;interleaved=4-5", "other", false)]
    [Arguments("RTP/AVP/TCP;unicast;interleaved=4-4", "s-1", false)]
    [Arguments("RTP/AVP/TCP;unicast;interleaved=4-5;interleaved=6-7", "s-1", false)]
    [Arguments("RTP/AVP/TCP;unicast;interleaved=4-5;mode=play", "s-1", false)]
    [Arguments("RTP/AVP/TCP;multicast;interleaved=4-5", "s-1", false)]
    public async Task RtspPublisherSetupReadsOnlyUsableSessionAndChannelAssignments(string transport, string session, bool valid)
    {
        var wire = Encoding.ASCII.GetBytes($"RTSP/1.0 200 OK\r\nCSeq: 2\r\nSession: {session}\r\nTransport: {transport}\r\n\r\n");
        if (!valid)
        {
            await Assert.That(() => MediaRtspSignaling.ReadPublisherInterleavedSetupResponse(2, wire, "s-1"))
                .Throws<InvalidDataException>();
            return;
        }
        var result = MediaRtspSignaling.ReadPublisherInterleavedSetupResponse(2, wire, "s-1");
        await Assert.That(result).IsEqualTo(("s-1", (byte)4, (byte)5));
    }

    [Test]
    public async Task RtspRequestRejectsWrongUsageAndRequiresDestinationApproval()
    {
        var consumer = EndpointDefinition.MaterializeMedia(ValidEndpoint("RTSP/2.0", "consumer"));
        var producer = EndpointDefinition.MaterializeMedia(ValidEndpoint("RTSP/1.0", "producer"));
        await Assert.That(() => MediaRtspSignaling.CreateAnnounceRequest(consumer, 0, 1, "v=0\r\n"u8.ToArray(),
            _ => throw new InvalidOperationException("The selected endpoint cannot announce."))).Throws<RegistryException>();
        await Assert.That(() => MediaRtspSignaling.CreateDescribeRequest(producer, 0, 1,
            _ => throw new InvalidOperationException("The selected endpoint cannot describe."))).Throws<RegistryException>();
        await Assert.That(() => MediaRtspSignaling.CreateDescribeRequest(consumer, 0, 1_000_000_000, _ => true))
            .Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => MediaRtspSignaling.CreateDescribeRequest(consumer, 0, 1, _ => false))
            .Throws<UnauthorizedAccessException>();
    }

    [Test]
    public async Task RtpDescriptionPreservesSessionCountForEachMediaSection()
    {
        var endpoint = EndpointDefinition.MaterializeMedia(ValidEndpoint("RTP/2", "consumer"));
        var mappings = endpoint.ReadPublicRtpSessionDescription("""
            v=0
            o=- 1 1 IN IP4 192.0.2.1
            s=Media
            t=0 0
            m=audio 49170/2 RTP/AVP 0 8
            c=IN IP4 233.252.0.1/127/2
            m=audio 5000 RTP/AVP 0
            c=IN IP4 192.0.2.1
            m=audio 6000/1 RTP/AVP 8
            c=IN IP4 192.0.2.2
            """);

        await Assert.That(mappings.Select(static mapping => mapping.RtpSessionCount).SequenceEqual([2, 2, null, 1])).IsTrue();
        await Assert.That(mappings[0].Port).IsEqualTo((ushort)49170);
        await Assert.That(mappings[0].Connections.Single().AddressCount).IsEqualTo(2);
        await Assert.That(mappings[2].Port).IsEqualTo((ushort)5000);
    }

    [Test]
    public async Task RtpSourceFiltersInheritOrOverridePerMediaSection()
    {
        var endpoint = EndpointDefinition.MaterializeMedia(ValidEndpoint("RTP/2", "consumer"));
        var mappings = endpoint.ReadPublicRtpSessionDescription("""
            v=0
            o=- 1 1 IN IP4 192.0.2.1
            s=Media
            c=IN IP4 232.3.4.5/16
            t=0 0
            a=source-filter: incl IN IP4 232.3.4.5 192.0.2.10 192.0.2.11
            m=audio 5006 RTP/AVP 0
            m=audio 5008 RTP/AVP 8
            a=source-filter: excl IN IP4 * 192.0.2.12
            m=audio 5010 RTP/AVP 8
            c=IN IP6 ff3e::1234
            m=audio 5012 RTP/AVP 8
            c=IN IP6 ff3e::abcd
            a=source-filter: incl IN IP6 ff3e:0:0:0:0:0:0:abcd 2001:db8::1
            """);

        var inherited = mappings[0].SourceFilters.Single();
        await Assert.That(inherited.Include).IsTrue();
        await Assert.That(inherited.Destination).IsEqualTo("232.3.4.5");
        await Assert.That(inherited.Sources.SequenceEqual(["192.0.2.10", "192.0.2.11"])).IsTrue();
        var overridden = mappings[1].SourceFilters.Single();
        await Assert.That(overridden.Include).IsFalse();
        await Assert.That(overridden.Destination).IsEqualTo("*");
        await Assert.That(overridden.Sources.Single()).IsEqualTo("192.0.2.12");
        await Assert.That(mappings[2].SourceFilters).IsEmpty();
        var ipv6 = mappings[3].SourceFilters.Single();
        await Assert.That(ipv6.AddressType).IsEqualTo("IP6");
        await Assert.That(ipv6.Destination).IsEqualTo("ff3e:0:0:0:0:0:0:abcd");
    }

    [Test]
    [Arguments("incl IN IP4 232.3.4.6 192.0.2.10")]
    [Arguments("incl IN IP4 * 2001:db8::1")]
    [Arguments("incl IN IP4 * 232.3.4.6")]
    [Arguments("incl IN IP4 *")]
    [Arguments("incl IN IP4 * 192.0.2.10\na=source-filter: excl IN IP4 232.3.4.5 192.0.2.11")]
    public async Task RtpSourceFiltersRejectUnmatchedDestinationsInvalidSourcesAndOverlap(string filter)
    {
        var endpoint = EndpointDefinition.MaterializeMedia(ValidEndpoint("RTP/2", "consumer"));
        var description = "v=0\no=- 1 1 IN IP4 192.0.2.1\ns=Media\nc=IN IP4 232.3.4.5/16\nt=0 0\n" +
            "m=audio 5006 RTP/AVP 0\na=source-filter: " + filter;
        var error = await Assert.That(() => endpoint.ReadPublicRtpSessionDescription(description)).Throws<RegistryException>();
        await Assert.That(error!.Diagnostic.Path).IsEqualTo("/protocoloptions/sessiondescription");
    }

    [Test]
    [Arguments("a=rtcp:0", "requires a port")]
    [Arguments("a=rtcp:5007|a=rtcp:5009", "once per media section")]
    [Arguments("a=rtcp-mux|a=rtcp-mux", "once per media section")]
    public async Task RtpDescriptionRejectsInvalidOrRepeatedRtcpDeclarations(string lines, string error)
    {
        var endpoint = EndpointDefinition.MaterializeMedia(ValidEndpoint("RTP/2", "consumer"));
        var sdp = "v=0\no=- 1 1 IN IP4 192.0.2.1\ns=Media\nc=IN IP4 192.0.2.1\nt=0 0\nm=audio 5006 RTP/AVP 0\n" +
            lines.Replace('|', '\n');
        var failure = await Assert.That(() => endpoint.ReadPublicRtpSessionDescription(sdp)).Throws<RegistryException>();
        await Assert.That(failure!.Diagnostic.Message).Contains(error);
    }

    [Test]
    [Arguments("whip")]
    [Arguments("whep")]
    [Arguments("restart")]
    [Arguments("rtp")]
    public async Task MediaResponsesRejectRepeatedContentTypeFields(string path)
    {
        var uri = new Uri("https://media.example/sessions/42");
        var setup = path is "whip" or "whep";
        var type = path == "restart" ? "application/trickle-ice-sdpfrag" : "application/sdp";
        var bytes = Encoding.UTF8.GetBytes(path == "restart"
            ? "a=ice-ufrag:peer\r\na=ice-pwd:abcdefghijklmnopqrstuv\r\n"
            : "v=0\r\no=- 1 1 IN IP4 192.0.2.1\r\ns=Media\r\nc=IN IP4 192.0.2.1\r\nt=0 0\r\nm=audio 5006 RTP/AVP 0\r\n");
        using var response = new HttpResponseMessage(setup ? HttpStatusCode.Created : HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(bytes)
        };
        response.Headers.Location = uri;
        response.Headers.ETag = new("\"new\"");
        response.Content.Headers.TryAddWithoutValidation("Content-Type", [type, type]);
        await Assert.That(async () =>
        {
            switch (path)
            {
                case "whip":
                    _ = MediaWhipSignaling.ReadCreatedSession(uri, response, bytes);
                    break;
                case "whep":
                    _ = MediaWhepSignaling.ReadOfferResponse(uri, response, bytes, DateTimeOffset.UtcNow);
                    break;
                case "restart":
                    _ = MediaWhipSignaling.ReadIceRestartResponse(new(uri, bytes, new("\"old\"")), response, bytes);
                    break;
                default:
                    var endpoint = EndpointDefinition.MaterializeMedia(ValidEndpoint("RTP/2", "consumer"));
                    _ = await endpoint.ReadPublicRtpSessionDescriptionResponseAsync(response);
                    break;
            }
        }).Throws<InvalidDataException>();
    }

    [Test]
    public async Task PublicRtpSessionDescriptionRequestRequiresAuthorizationForTheAdvertisedUri()
    {
        var endpoint = EndpointDefinition.MaterializeMedia(ValidEndpoint("RTP/2", "producer"));
        var expected = new Uri("https://media.example.test/session.sdp");
        Uri? deniedTarget = null;
        await Assert.That(() => endpoint.CreatePublicRtpSessionDescriptionRequest(uri =>
        {
            deniedTarget = uri;
            return false;
        })).Throws<UnauthorizedAccessException>();
        await Assert.That(deniedTarget).IsEqualTo(expected);

        using var request = endpoint.CreatePublicRtpSessionDescriptionRequest(uri => uri == expected);
        await Assert.That(request.RequestUri).IsEqualTo(expected);
        await Assert.That(request.Method).IsEqualTo(HttpMethod.Get);
        await Assert.That(request.Headers.Accept.Single().MediaType).IsEqualTo("application/sdp");
        await Assert.That(request.Headers.AcceptEncoding.Single().Value).IsEqualTo("identity");
        await Assert.That(request.Headers.Authorization).IsNull();

        var consumer = EndpointDefinition.MaterializeMedia(ValidEndpoint("RTP/2", "consumer"));
        var error = await Assert.That(() => consumer.CreatePublicRtpSessionDescriptionRequest(
            _ => throw new InvalidOperationException("No description was advertised."))).Throws<RegistryException>();
        await Assert.That(error!.Diagnostic.Path).IsEqualTo("/protocoloptions/sessiondescription");
    }

    [Test]
    public async Task PublicRtpSessionDescriptionResponseReadsNativePayloadMappings()
    {
        var endpoint = EndpointDefinition.MaterializeMedia(ValidEndpoint("RTP/2", "consumer"));
        using var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("v=0\r\no=- 1 1 IN IP4 192.0.2.1\r\ns=Media\r\nc=IN IP4 192.0.2.1\r\n" +
                "t=0 0\r\nm=audio 5006 RTP/AVP 0\r\n", Encoding.UTF8, "application/sdp")
        };
        var mapping = (await endpoint.ReadPublicRtpSessionDescriptionResponseAsync(response)).Single();
        await Assert.That(mapping.Encoding).IsEqualTo("PCMU");
        await Assert.That(mapping.PayloadType).IsEqualTo(0);
        await Assert.That(mapping.Port).IsEqualTo((ushort)5006);
    }

    [Test]
    [Arguments("range")]
    [Arguments("coding")]
    [Arguments("media-type")]
    [Arguments("declared-large")]
    [Arguments("truncated")]
    [Arguments("unknown-large")]
    [Arguments("invalid-utf8")]
    public async Task PublicRtpSessionDescriptionResponseRejectsInvalidOrOversizedBodies(string scenario)
    {
        const int limit = 65_536;
        var endpoint = EndpointDefinition.MaterializeMedia(ValidEndpoint("RTP/2", "consumer"));
        using var stream = new UnknownLengthSdpStream(scenario switch
        {
            "unknown-large" => new byte[limit + 128],
            "invalid-utf8" => [0xff],
            _ => "v=0\r\n"u8.ToArray()
        });
        using var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(stream) };
        var headers = response.Content.Headers;
        headers.ContentType = new(scenario == "media-type" ? "text/plain" : "application/sdp");
        if (scenario == "range") { headers.ContentRange = new(0, 4, 20); }
        if (scenario == "coding") { headers.ContentEncoding.Add("gzip"); }
        if (scenario == "declared-large") { headers.ContentLength = limit + 1; }
        if (scenario == "truncated") { headers.ContentLength = 6; }

        await Assert.That(async () => await endpoint.ReadPublicRtpSessionDescriptionResponseAsync(response))
            .Throws<InvalidDataException>();
        await Assert.That(stream.Position).IsEqualTo(scenario switch
        {
            "unknown-large" => limit + 1L,
            "invalid-utf8" => 1L,
            "truncated" => 5L,
            _ => 0L
        });
    }

    [Test]
    [Arguments(206)]
    [Arguments(307)]
    public async Task PublicRtpSessionDescriptionResponseDoesNotAcceptPartialContentOrRedirects(int statusCode)
    {
        var endpoint = EndpointDefinition.MaterializeMedia(ValidEndpoint("RTP/2", "consumer"));
        using var response = new HttpResponseMessage((HttpStatusCode)statusCode);
        var failure = await Assert.That(async () => await endpoint.ReadPublicRtpSessionDescriptionResponseAsync(response))
            .Throws<HttpRequestException>();
        await Assert.That(failure!.StatusCode).IsEqualTo((HttpStatusCode)statusCode);
    }

    private sealed class UnknownLengthSdpStream(byte[] bytes) : MemoryStream(bytes, writable: false)
    {
        public override bool CanSeek => false;
    }

    [Test]
    [Arguments(33, false, "802112340102030411223344")]
    [Arguments(103, true, "80E712340102030411223344")]
    public async Task MpegTsRtpWritesTheAdvertisedPayloadTypeAndWholePackets(int payloadType, bool discontinuity, string header)
    {
        var input = ProducerOptions("RTP/2");
        input["protocoloptions"]!["streamformat"] = "rtp-mpegts";
        var endpoint = EndpointDefinition.MaterializeMedia(RegistryJson.Parse(input.ToJsonString()));
        var sdp = "v=0\no=- 1 1 IN IP4 192.0.2.1\ns=Media\nc=IN IP4 192.0.2.1\nt=0 0\n" +
            FormattableString.Invariant($"m=video 5004 RTP/AVP {payloadType}\na=rtpmap:{payloadType} MP2T/90000\n");
        var mapping = endpoint.ReadPublicRtpSessionDescription(sdp).Single();
        var packets = new byte[188 * 3];
        packets[0] = packets[188] = packets[376] = 0x47;
        packets[189] = 0xFE;
        var wire = new byte[12 + 188 * 2 + 10];
        wire.AsSpan().Fill(0xFF);

        var written = endpoint.WriteMpegTsRtpPacket(mapping, packets, wire, 0x1234, 0x01020304, 0x11223344, discontinuity);
        await Assert.That(written).IsEqualTo(388);
        await Assert.That(Convert.ToHexString(wire.AsSpan(0, 12))).IsEqualTo(header);
        await Assert.That(wire.AsSpan(12, 376).SequenceEqual(packets.AsSpan(0, 376))).IsTrue();
        await Assert.That(wire[written]).IsEqualTo((byte)0xFF);

        await Assert.That(() => endpoint.WriteMpegTsRtpPacket(mapping with { Profile = "RTP/SAVP" },
            packets, wire, 0, 0, 0, false)).Throws<ArgumentException>();
        await Assert.That(() => endpoint.WriteMpegTsRtpPacket(mapping,
            packets, wire.AsSpan(0, 199), 0, 0, 0, false)).Throws<ArgumentException>();
    }

    [Test]
    public async Task MpegTsRtpReadsPayloadAfterContributorsExtensionAndBeforePadding()
    {
        var endpoint = EndpointDefinition.MaterializeMedia(ValidEndpoint("RTP/2", "consumer"));
        var mapping = endpoint.ReadPublicRtpSessionDescription("""
            v=0
            o=- 1 1 IN IP4 192.0.2.1
            s=Media
            c=IN IP4 192.0.2.1
            t=0 0
            m=video 5004 RTP/AVP 103
            a=sendonly
            a=rtpmap:103 MP2T/90000
            """).Single();
        var packet = new byte[24 + 188 + 2];
        Convert.FromHexString("B1E7ABCD010203041122334455667788BEDE000100000000").CopyTo(packet, 0);
        packet[24] = 0x47;
        packet[^3] = 0x6B;
        packet[^1] = 2;

        var payload = endpoint.ReadMpegTsRtpPacket(mapping, packet, out var header).ToArray();
        await Assert.That(header).IsEqualTo(new MediaRtpPacketHeader(0xABCD, 0x01020304, 0x11223344, true));
        await Assert.That(payload.AsSpan().SequenceEqual(packet.AsSpan(24, 188))).IsTrue();

        await Assert.That(() => endpoint.ReadMpegTsRtpPacket(mapping with { PayloadType = 33 }, packet, out _).Length)
            .Throws<ArgumentException>();
        await Assert.That(() => endpoint.ReadMpegTsRtpPacket(mapping, packet.AsSpan(0, 19), out _).Length)
            .Throws<ArgumentException>();
        packet[^1] = 0;
        await Assert.That(() => endpoint.ReadMpegTsRtpPacket(mapping, packet, out _).Length).Throws<ArgumentException>();
    }

    [Test]
    [NotInParallel]
    [Arguments("MP2T")]
    [Arguments("H264")]
    [Arguments("opus")]
    public async Task RtpConsumerReadsAnIndependentFfmpegStream(string encoding)
    {
        var executable = Environment.GetEnvironmentVariable("XREGISTRY_TEST_FFMPEG");
        if (string.IsNullOrEmpty(executable))
        {
            throw new TUnit.Core.Exceptions.SkipTestException("Set XREGISTRY_TEST_FFMPEG to run independent RTP interoperability.");
        }
        using var receiver = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var control = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var port = ((IPEndPoint)receiver.Client.LocalEndPoint!).Port;
        var controlPort = ((IPEndPoint)control.Client.LocalEndPoint!).Port;
        var definition = EndpointDefinition.MaterializeMedia(ValidEndpoint("RTP/2", "consumer"));
        var h264 = encoding == "H264";
        var opus = encoding == "opus";
        var sdp = FormattableString.Invariant(
            $"v=0\no=- 1 1 IN IP4 127.0.0.1\ns=Loopback\nc=IN IP4 127.0.0.1\nt=0 0\nm=video {port} RTP/AVP 103\na=rtpmap:103 MP2T/90000\n");
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            CreateNoWindow = true
        };
        string[] arguments = encoding switch
        {
            "H264" => ["-f", "lavfi", "-i", "testsrc2=size=64x64:rate=5", "-frames:v", "1", "-c:v", "libx264",
                "-preset", "ultrafast", "-tune", "zerolatency", "-f", "rtp", "-payload_type", "103", "-seq", "4660",
                "-sdp_file", "pipe:1"],
            "opus" => ["-f", "lavfi", "-i", "sine=sample_rate=48000", "-t", "0.2", "-c:a", "libopus",
                "-frame_duration", "20", "-f", "rtp", "-payload_type", "103", "-seq", "4660", "-sdp_file", "pipe:1"],
            _ => ["-f", "lavfi", "-i", "sine=sample_rate=48000", "-t", "0.5", "-c:a", "mp2", "-f",
                "rtp_mpegts", "-rtp_muxer_options", "payload_type=103:seq=4660"]
        };
        start.ArgumentList.Add("-nostdin");
        start.ArgumentList.Add("-hide_banner");
        start.ArgumentList.Add("-loglevel");
        start.ArgumentList.Add("error");
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }
        var packetSize = h264 ? 300 : 600;
        start.ArgumentList.Add(FormattableString.Invariant(
            $"rtp://127.0.0.1:{port}?rtcpport={controlPort}&pkt_size={packetSize}&localaddr=127.0.0.1"));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var process = Process.Start(start) ?? throw new InvalidOperationException("FFmpeg did not start.");
        try
        {
            var stderr = process.StandardError.ReadToEndAsync(deadline.Token);
            var stdout = process.StandardOutput.ReadToEndAsync(deadline.Token);
            await process.WaitForExitAsync(deadline.Token);
            var diagnostic = await stderr;
            var output = await stdout;
            if (process.ExitCode != 0)
            {
                throw new InvalidOperationException($"FFmpeg exited with code {process.ExitCode}: {diagnostic}");
            }

            var mapping = definition.ReadPublicRtpSessionDescription(h264 || opus ? output : sdp).Single();
            await Assert.That(mapping.Port).IsEqualTo((ushort)port);
            await Assert.That(mapping.PayloadType).IsEqualTo(103);
            if (h264)
            {
                await CheckH264AccessUnitAsync(mapping);
                return;
            }
            var first = await receiver.ReceiveAsync(deadline.Token);
            var second = await receiver.ReceiveAsync(deadline.Token);
            if (opus)
            {
                var firstOpusBytes = definition.ReadOpusRtpPacket(mapping, first.Buffer, out var firstOpus, out var firstDuration).Length;
                var secondOpusBytes = definition.ReadOpusRtpPacket(mapping, second.Buffer, out var secondOpus, out var secondDuration).Length;
                await Assert.That(firstOpusBytes > 1 && secondOpusBytes > 1).IsTrue();
                await Assert.That(firstDuration).IsEqualTo(960);
                await Assert.That(secondDuration).IsEqualTo(960);
                await Assert.That(unchecked(secondOpus.Timestamp - firstOpus.Timestamp)).IsEqualTo(960u);
                await Assert.That(firstOpus.SequenceNumber).IsEqualTo((ushort)4660);
                await Assert.That(secondOpus.SequenceNumber).IsEqualTo((ushort)4661);
                return;
            }
            var firstLength = definition.ReadMpegTsRtpPacket(mapping, first.Buffer, out var firstHeader).Length;
            var secondLength = definition.ReadMpegTsRtpPacket(mapping, second.Buffer, out var secondHeader).Length;
            await Assert.That(firstLength + secondLength).IsGreaterThanOrEqualTo(376);
            await Assert.That(first.Buffer.Length <= 600 && second.Buffer.Length <= 600).IsTrue();
            await Assert.That(firstHeader.SequenceNumber).IsEqualTo((ushort)4660);
            await Assert.That(secondHeader.SequenceNumber).IsEqualTo((ushort)4661);
            await Assert.That(secondHeader.SynchronizationSource).IsEqualTo(firstHeader.SynchronizationSource);
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill();
                await process.WaitForExitAsync();
            }
        }

        async Task CheckH264AccessUnitAsync(MediaRtpPayloadMapping mapping)
        {
            var nalTypes = new List<int>();
            var ranges = new Range[20];
            var sequence = (ushort)4660;
            uint? timestamp = null;
            var aggregate = false;
            var fragmented = false;
            var assembler = new MediaH264NalAssembler(maxNalBytes: 65_536);
            MediaRtpPacketHeader header;
            do
            {
                var packet = (await receiver.ReceiveAsync(deadline.Token)).Buffer;
                await Assert.That(packet.Length <= packetSize && packet.Length > 12 && packet[0] == 0x80).IsTrue();
                if ((packet[12] & 0x1F) == 24)
                {
                    aggregate = true;
                    var count = definition.ReadH264RtpAggregationPacket(mapping, packet, ranges, out header);
                    for (var i = 0; i < count; i++) { nalTypes.Add(packet[ranges[i].Start.Value] & 0x1F); }
                }
                else
                {
                    var complete = ReadNal(packet, out header, out var fragmentedPacket);
                    fragmented |= fragmentedPacket;
                    if (complete is not null) { nalTypes.Add(complete[0] & 0x1F); }
                }
                await Assert.That(header.SequenceNumber).IsEqualTo(sequence++);
                timestamp ??= header.Timestamp;
                await Assert.That(header.Timestamp).IsEqualTo(timestamp.Value);
            } while (!header.Marker);
            await Assert.That(aggregate && fragmented).IsTrue();
            await Assert.That(nalTypes.Contains(7) && nalTypes.Contains(8) && nalTypes.Contains(5)).IsTrue();

            byte[]? ReadNal(byte[] packet, out MediaRtpPacketHeader header, out bool fragmentedPacket)
            {
                var body = definition.ReadH264RtpPacket(mapping, packet, out header, out var fragment);
                fragmentedPacket = !fragment.IsStart || !fragment.IsEnd;
                return assembler.Append(header, fragment, body);
            }
        }
    }

    [Test]
    [NotInParallel]
    public async Task MpegTsUdpConsumerReadsAnIndependentFfmpegStream()
    {
        var executable = Environment.GetEnvironmentVariable("XREGISTRY_TEST_FFMPEG");
        if (string.IsNullOrEmpty(executable))
        {
            throw new TUnit.Core.Exceptions.SkipTestException("Set XREGISTRY_TEST_FFMPEG to run independent MPEG-TS UDP interoperability.");
        }
        const int limit = 188 * 7;
        using var receiver = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var port = ((IPEndPoint)receiver.Client.LocalEndPoint!).Port;
        var endpoint = EndpointDefinition.MaterializeMedia(Endpoint("MPEGTS-UDP", "consumer",
            FormattableString.Invariant($$$"""{"endpoints":[{"uri":"udp://127.0.0.1:{{{port}}}"}]}""")));
        var destination = endpoint.GetMpegTsUdpDestination(0, uri => uri.Host == "127.0.0.1" && uri.Port == port);
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        string[] arguments = ["-nostdin", "-hide_banner", "-loglevel", "error", "-f", "lavfi",
            "-i", "sine=sample_rate=48000", "-t", "0.5", "-c:a", "aac", "-profile:a", "aac_low", "-f", "mpegts",
            FormattableString.Invariant($"{destination.OriginalString}?pkt_size={limit}&localaddr=127.0.0.1")];
        foreach (var argument in arguments) { start.ArgumentList.Add(argument); }
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var process = Process.Start(start) ?? throw new InvalidOperationException("FFmpeg did not start.");
        try
        {
            var stderr = process.StandardError.ReadToEndAsync(deadline.Token);
            await process.WaitForExitAsync(deadline.Token);
            if (process.ExitCode != 0)
            {
                throw new InvalidOperationException($"FFmpeg exited with code {process.ExitCode}: {await stderr}");
            }
            var first = (await receiver.ReceiveAsync(deadline.Token)).Buffer;
            var second = (await receiver.ReceiveAsync(deadline.Token)).Buffer;
            await Assert.That(endpoint.ReadMpegTsPayload(first, limit).Length).IsEqualTo(limit);
            await Assert.That(endpoint.ReadMpegTsPayload(second, limit).Length).IsEqualTo(second.Length);
            await VerifySingleAacProgramAsync(first);
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill();
                await process.WaitForExitAsync();
            }
        }
    }

    private static async Task VerifySingleAacProgramAsync(byte[] bytes)
    {
        // The fixture emits one complete PAT and PMT section per payload-unit start.
        var packets = bytes.Chunk(188).ToArray();
        await Assert.That(packets.All(static packet => packet.Length == 188 && packet[0] == 0x47)).IsTrue();
        var pat = Section(0);
        await Assert.That(pat[0]).IsEqualTo((byte)0);
        await Assert.That(pat.Length).IsEqualTo(16);
        var program = BinaryPrimitives.ReadUInt16BigEndian(pat.AsSpan(8));
        await Assert.That(program).IsNotEqualTo((ushort)0);
        var pmt = Section(BinaryPrimitives.ReadUInt16BigEndian(pat.AsSpan(10)) & 0x1fff);
        await Assert.That(pmt[0]).IsEqualTo((byte)2);
        await Assert.That(BinaryPrimitives.ReadUInt16BigEndian(pmt.AsSpan(3))).IsEqualTo(program);
        var stream = 12 + (BinaryPrimitives.ReadUInt16BigEndian(pmt.AsSpan(10)) & 0xfff);
        await Assert.That(pmt[stream]).IsEqualTo((byte)0x0f);
        var end = stream + 5 + (BinaryPrimitives.ReadUInt16BigEndian(pmt.AsSpan(stream + 3)) & 0xfff);
        await Assert.That(end).IsEqualTo(pmt.Length - 4);
        var audio = Payload(BinaryPrimitives.ReadUInt16BigEndian(pmt.AsSpan(stream + 1)) & 0x1fff);
        await Assert.That(audio.AsSpan(0, 3).SequenceEqual(new byte[] { 0, 0, 1 })).IsTrue();
        var adts = 9 + audio[8];
        await Assert.That(audio.AsSpan(adts, 3).SequenceEqual(new byte[] { 0xff, 0xf1, 0x4c })).IsTrue();

        byte[] Section(int pid)
        {
            var payload = Payload(pid);
            var start = payload[0] + 1;
            var length = 3 + (BinaryPrimitives.ReadUInt16BigEndian(payload.AsSpan(start + 1)) & 0xfff);
            return payload.AsSpan(start, length).ToArray();
        }

        byte[] Payload(int pid)
        {
            var packet = packets.First(p => (p[1] & 0x40) != 0 && (BinaryPrimitives.ReadUInt16BigEndian(p.AsSpan(1)) & 0x1fff) == pid);
            return packet[((packet[3] & 0x20) == 0 ? 4 : 5 + packet[4])..];
        }
    }

    private const string AacParameters =
        "streamtype=5;profile-level-id=41;mode=AAC-hbr;config=1188;SizeLength=13;IndexLength=3;IndexDeltaLength=3";

    [Test]
    [Arguments(1)]
    [Arguments(8191)]
    public async Task AacHighBitRateWritesOneCompleteAccessUnitWithReceiverPayloadType(int size)
    {
        var endpoint = AacProducer();
        var mapping = new MediaRtpPayloadMapping(0, "audio", 5004, "RTP/AVP", true, 107, "mpeg4-generic", 48000, "1", AacParameters);
        var bytes = Enumerable.Repeat((byte)0x43, size).ToArray();
        var packet = new byte[16 + size];
        var written = endpoint.WriteAacRtpPacket(mapping, [0x11, 0x88], bytes, packet, 0x1234, 1024, 42, 41);
        await Assert.That(written).IsEqualTo(packet.Length);
        await Assert.That(Convert.ToHexString(packet.AsSpan(0, 14))).IsEqualTo("80EB1234000004000000002A0010");
        await Assert.That((int)BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(14))).IsEqualTo(size << 3);
        await Assert.That(packet.AsSpan(16).SequenceEqual(bytes)).IsTrue();
        await Assert.That(() => endpoint.WriteAacRtpPacket(mapping, [0x11, 0x88], bytes, packet.AsSpan(1), 1, 2, 3, 41))
            .Throws<ArgumentException>();
    }

    [Test]
    [Arguments("clock")]
    [Arguments("channels")]
    [Arguments("mode")]
    [Arguments("length")]
    [Arguments("duplicate")]
    [Arguments("config")]
    [Arguments("object")]
    [Arguments("level")]
    [Arguments("missing")]
    [Arguments("disabled")]
    [Arguments("protected")]
    [Arguments("latm")]
    [Arguments("empty")]
    [Arguments("oversize")]
    public async Task AacContradictionsRejectBeforeWritingAnyPacket(string scenario)
    {
        var endpoint = AacProducer();
        var parameters = scenario switch
        {
            "mode" => AacParameters.Replace("AAC-hbr", "AAC-lbr", StringComparison.Ordinal),
            "length" => AacParameters.Replace("13", "6", StringComparison.Ordinal),
            "duplicate" => AacParameters + ";CONFIG=1188",
            "object" => AacParameters.Replace("1188", "0988", StringComparison.Ordinal),
            "missing" => null,
            _ => AacParameters
        };
        var mapping = new MediaRtpPayloadMapping(0, "audio", 5004, scenario == "protected" ? "RTP/SAVP" : "RTP/AVP",
            scenario != "disabled", 107, scenario == "latm" ? "MP4A-LATM" : "MPEG4-GENERIC",
            scenario == "clock" ? 44100 : 48000, scenario == "channels" ? "2" : "1", parameters);
        var data = new byte[scenario == "oversize" ? 8192 : scenario == "empty" ? 0 : 5];
        var packet = new byte[8208];
        int Write() => endpoint.WriteAacRtpPacket(mapping, Convert.FromHexString(scenario switch
        {
            "config" => "1190",
            "object" => "0988",
            _ => "1188"
        }), data, packet, 1, 2, 3, scenario == "level" ? (byte)42 : (byte)41);
        if (scenario is "empty" or "oversize") { await Assert.That(Write).Throws<ArgumentOutOfRangeException>(); }
        else if (scenario is "clock" or "disabled" or "protected" or "latm") { await Assert.That(Write).Throws<ArgumentException>(); }
        else { await Assert.That(Write).Throws<RegistryException>(); }
        await Assert.That(packet.All(static b => b == 0)).IsTrue();
    }

    private static EndpointDefinition AacProducer()
    {
        var input = ProducerOptions("RTP/2");
        input["protocoloptions"]!["videocodec"] = "none";
        return EndpointDefinition.MaterializeMedia(RegistryJson.Parse(input.ToJsonString()));
    }

    [Test]
    [NotInParallel]
    [Arguments("MP2T")]
    [Arguments("RTSP-MP2T")]
    [Arguments("H264")]
    [Arguments("opus")]
    [Arguments("AAC")]
    [Arguments("MPEGTS-UDP")]
    [Arguments("MPEGTS-UDP-multicast")]
    [Arguments("SRT")]
    [Arguments("SRT-consumer")]
    public async Task MediaProducerSendsMediaDecodableByFfmpeg(string encoding)
    {
        var executable = Environment.GetEnvironmentVariable("XREGISTRY_TEST_FFMPEG");
        if (string.IsNullOrEmpty(executable))
        {
            throw new TUnit.Core.Exceptions.SkipTestException("Set XREGISTRY_TEST_FFMPEG to run independent RTP interoperability.");
        }
        var h264 = encoding == "H264";
        var opus = encoding == "opus";
        var srt = encoding is "SRT" or "SRT-consumer";
        var aac = encoding == "AAC";
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var media = new MemoryStream();
        string[] encode = encoding switch
        {
            "H264" => ["-f", "lavfi", "-i", "testsrc2=size=64x64:rate=5", "-frames:v", "1", "-c:v", "libx264",
                "-preset", "ultrafast", "-tune", "zerolatency", "-f", "h264", "pipe:1"],
            "opus" => ["-f", "lavfi", "-i", "sine=sample_rate=48000", "-t", "0.5", "-c:a", "libopus",
                "-frame_duration", "20", "-f", "opus", "pipe:1"],
            "AAC" => ["-f", "lavfi", "-i", "sine=sample_rate=48000", "-t", "0.75", "-c:a", "aac",
                "-profile:a", "aac_low", "-f", "adts", "pipe:1"],
            _ => ["-f", "lavfi", "-i", "sine=sample_rate=48000", "-t", "1.5", "-c:a", "aac", "-profile:a", "aac_low",
                "-f", "mpegts", "pipe:1"]
        };
        await RunFfmpegAsync(encode, media);
        var encoded = media.ToArray();
        if (!h264 && !opus && !aac) { await VerifySingleAacProgramAsync(encoded); }
        if (encoding == "RTSP-MP2T")
        {
            await VerifyRtspRecordingAsync(encoded);
            return;
        }
        var nalUnits = h264 ? SplitAnnexBNals(encoded) : [];
        var opusPackets = opus ? ReadOggOpusPackets(encoded) : [];
        if (h264)
        {
            await Assert.That(nalUnits.Any(static unit => unit.Length > 288)).IsTrue();
        }

        var (port, controlPort) = ReserveLoopbackPortPair();
        if (srt)
        {
            await VerifySrtAsync(port, callerConsumes: encoding == "SRT-consumer");
            return;
        }
        if (encoding == "MPEGTS-UDP")
        {
            await VerifyMpegTsUdpAsync(port);
            return;
        }
        if (encoding == "MPEGTS-UDP-multicast")
        {
            await VerifyMulticastAsync();
            return;
        }
        var input = ProducerOptions("RTP/2");
        input["protocoloptions"]!["streamformat"] = h264 || opus || aac ? "rtp" : "rtp-mpegts";
        if (!h264 && !opus) { input["protocoloptions"]!["videocodec"] = "none"; }
        if (h264) { input["protocoloptions"]!["audiocodec"] = "none"; }
        if (opus)
        {
            input["protocoloptions"]!["audiocodec"] = "Opus";
            input["protocoloptions"]!["videocodec"] = "none";
        }
        var endpoint = EndpointDefinition.MaterializeMedia(RegistryJson.Parse(input.ToJsonString()));
        _ = endpoint.ValidateMediaInput(h264 || opus || aac ? "rtp" : "rtp-mpegts", h264 ? ["H264"] : [],
            h264 ? [] : [opus ? "Opus" : "AAC"], static input => input is
            { Protocol: "RTP/2", StreamFormat: "rtp", VideoCodec: "H264", AudioCodec: null } or
            { Protocol: "RTP/2", StreamFormat: "rtp", VideoCodec: null, AudioCodec: "Opus" } or
            { Protocol: "RTP/2", StreamFormat: "rtp", VideoCodec: null, AudioCodec: "AAC" } or
            { Protocol: "RTP/2", StreamFormat: "rtp-mpegts", VideoCodec: null, AudioCodec: "AAC" });
        var payload = opus ? 111 : h264 ? 103 : aac ? 107 : 33;
        var kind = opus || aac ? "audio" : "video";
        var session = FormattableString.Invariant(
            $"v=0\r\no=- 1 1 IN IP4 127.0.0.1\r\ns=Loopback\r\nc=IN IP4 127.0.0.1\r\nt=0 0\r\nm={kind} {port} RTP/AVP {payload}\r\na=recvonly\r\na=rtcp:{controlPort}\r\n");
        if (h264) { session += "a=rtpmap:103 H264/90000\r\na=fmtp:103 packetization-mode=1\r\n"; }
        if (opus) { session += "a=rtpmap:111 opus/48000/2\r\n"; }
        if (aac) { session += "a=rtpmap:107 MPEG4-GENERIC/48000/1\r\na=fmtp:107 " + AacParameters + "\r\n"; }
        var mapping = endpoint.ReadPublicRtpSessionDescription(session).Single();
        using var decoded = new MemoryStream();
        if (h264)
        {
            using var reference = new MemoryStream();
            await RunFfmpegAsync(["-f", "h264", "-i", "pipe:0", "-frames:v", "1", "-pix_fmt", "gray", "-f",
                "rawvideo", "pipe:1"], reference, stdin: encoded);
            await RunFfmpegAsync(["-protocol_whitelist", "pipe,udp,rtp", "-localaddr", "127.0.0.1",
                "-threads", "1", "-analyzeduration", "200000", "-probesize", "4096", "-f", "sdp", "-i", "pipe:0", "-frames:v", "1",
                "-pix_fmt", "gray", "-f", "rawvideo", "pipe:1"], decoded, SendPacketsAsync, Encoding.UTF8.GetBytes(session));
            await Assert.That(decoded.Length).IsEqualTo(4_096L);
            await Assert.That(decoded.ToArray().AsSpan().SequenceEqual(reference.ToArray())).IsTrue();
        }
        else if (opus || aac)
        {
            await RunFfmpegAsync(["-protocol_whitelist", "pipe,udp,rtp", "-localaddr", "127.0.0.1",
                "-threads", "1", "-analyzeduration", "200000", "-probesize", "2048", "-f", "sdp", "-i", "pipe:0",
                "-map", "0:a:0", "-ac", "1", "-frames:a", "3", "-f", "s16le", "pipe:1"], decoded,
                SendPacketsAsync, Encoding.UTF8.GetBytes(session));
            await Assert.That(decoded.Length).IsEqualTo(aac ? 6_144L : 5_760L);
            await Assert.That(decoded.ToArray().Any(static sample => sample != 0)).IsTrue();
        }
        else
        {
            await RunFfmpegAsync(["-f", "rtp", "-analyzeduration", "200000", "-probesize", "8192", "-i",
                FormattableString.Invariant($"rtp://127.0.0.1:{port}?localrtpport={port}&localrtcpport={controlPort}&localaddr=127.0.0.1"),
                "-map", "0:a:0", "-frames:a", "3", "-f", "s16le", "pipe:1"], decoded, SendPacketsAsync);
            await Assert.That(decoded.Length).IsEqualTo(6_144L);
            await Assert.That(decoded.ToArray().Any(static sample => sample != 0)).IsTrue();
        }

        async Task<bool> WaitForUdpListenerAsync(Process process, int listenerPort)
        {
            var network = IPGlobalProperties.GetIPGlobalProperties();
            while (!network.GetActiveUdpListeners().Any(listener => listener.Port == listenerPort &&
                listener.Address.Equals(IPAddress.Loopback)))
            {
                if (process.HasExited) { return false; }
                await Task.Delay(10, deadline.Token);
            }
            return true;
        }

        async Task VerifyMulticastAsync()
        {
            using var receiver = new UdpClient(new IPEndPoint(IPAddress.Any, 0));
            var destinationPort = ((IPEndPoint)receiver.Client.LocalEndPoint!).Port;
            var group = IPAddress.Parse("239.255.17.42");
            var address = FormattableString.Invariant($"udp://{group}:{destinationPort}");
            var consumer = EndpointDefinition.MaterializeMedia(Endpoint("MPEGTS-UDP", "consumer",
                $$$"""{"endpoints":[{"uri":"{{{address}}}"}]}"""));
            var producer = EndpointDefinition.MaterializeMedia(Endpoint("MPEGTS-UDP", "producer",
                $$$"""{"videocodec":"none","endpoints":[{"uri":"{{{address}}}"}]}"""));
            var joins = 0;
            void Join(bool allowed)
            {
                var destination = consumer.GetMpegTsUdpDestination(0, uri => allowed && uri.OriginalString == address);
                receiver.JoinMulticastGroup(IPAddress.Parse(destination.Host), IPAddress.Loopback);
                joins++;
            }
            await Assert.That(() => Join(false)).Throws<UnauthorizedAccessException>();
            await Assert.That(joins).IsZero();
            Join(true);
            await Assert.That(joins).IsEqualTo(1);
            var target = producer.GetMpegTsUdpDestination(0, uri => uri.OriginalString == address);
            _ = producer.ValidateMediaInput("mpegts", [], ["AAC"], static input =>
                input is { VideoCodec: null, AudioCodec: "AAC", Protocol: "MPEGTS-UDP" });
            using var sender = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            sender.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, IPAddress.Loopback.GetAddressBytes());
            sender.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, 0);
            sender.MulticastLoopback = true;
            var sent = producer.SelectMpegTsPayload(encoded, 1000).ToArray();
            await Assert.That(sent.Length).IsEqualTo(5 * 188);
            _ = await sender.SendAsync(sent, new IPEndPoint(IPAddress.Parse(target.Host), target.Port), deadline.Token);
            var received = await receiver.ReceiveAsync(deadline.Token);
            await Assert.That(received.RemoteEndPoint).IsEqualTo((IPEndPoint)sender.Client.LocalEndPoint!);
            await Assert.That(consumer.ReadMpegTsPayload(received.Buffer, 1000).SequenceEqual(sent)).IsTrue();
            await VerifySingleAacProgramAsync(received.Buffer);
        }

        async Task VerifyMpegTsUdpAsync(int listenerPort)
        {
            const int limit = 188 * 4 + 17;
            var input = ProducerOptions("MPEGTS-UDP");
            input["protocoloptions"]!["endpoints"]![0]!["uri"] = FormattableString.Invariant($"udp://127.0.0.1:{listenerPort}");
            input["protocoloptions"]!["videocodec"] = "none";
            var direct = EndpointDefinition.MaterializeMedia(RegistryJson.Parse(input.ToJsonString()));
            _ = direct.ValidateMediaInput("mpegts", [], ["AAC"], static value =>
                value is { Protocol: "MPEGTS-UDP", VideoCodec: null, AudioCodec: "AAC" });
            var approved = direct.GetMpegTsUdpDestination(0, uri => uri.Host == "127.0.0.1" && uri.Port == listenerPort);
            using var samples = new MemoryStream();
            await RunFfmpegAsync(["-f", "mpegts", "-analyzeduration", "200000", "-probesize", "8192", "-i",
                FormattableString.Invariant($"udp://127.0.0.1:{listenerPort}?localaddr=127.0.0.1"),
                "-map", "0:a:0", "-frames:a", "3", "-f", "s16le", "pipe:1"], samples, SendDirectAsync);
            await Assert.That(samples.Length).IsEqualTo(6_144L);
            await Assert.That(samples.ToArray().Any(static sample => sample != 0)).IsTrue();

            async Task SendDirectAsync(Process process)
            {
                if (!await WaitForUdpListenerAsync(process, listenerPort)) { return; }
                using var sender = new UdpClient(AddressFamily.InterNetwork);
                var destination = new IPEndPoint(IPAddress.Parse(approved.Host), approved.Port);
                var offset = 0;
                while (offset < encoded.Length && !process.HasExited)
                {
                    var count = direct.SelectMpegTsPayload(encoded.AsSpan(offset), limit).Length;
                    await Assert.That(count % 188).IsZero();
                    await Assert.That(count).IsLessThanOrEqualTo(188 * 4);
                    _ = await sender.SendAsync(encoded.AsMemory(offset, count), destination, deadline.Token);
                    offset += count;
                    await Task.Delay(2, deadline.Token);
                }
            }
        }

        async Task SendPacketsAsync(Process process)
        {
            if (!await WaitForUdpListenerAsync(process, port)) { return; }
            using var sender = new UdpClient(AddressFamily.InterNetwork);
            var destination = new IPEndPoint(IPAddress.Loopback, port);
            ushort sequence = 1;
            if (aac)
            {
                var packet = new byte[1400];
                uint timestamp = 0;
                for (var start = 0; start < encoded.Length && !process.HasExited;)
                {
                    // FFmpeg emits one raw AAC-LC access unit per unprotected ADTS frame.
                    var header = encoded.AsSpan(start, 7);
                    if (header[0] != 0xff || header[1] != 0xf1 || header[2] != 0x4c ||
                        header[3] >> 6 != 1 || (header[6] & 3) != 0)
                    {
                        throw new InvalidDataException("Expected mono 48 kHz AAC-LC without an ADTS CRC.");
                    }
                    var length = ((header[3] & 3) << 11) | (header[4] << 3) | (header[5] >> 5);
                    var written = endpoint.WriteAacRtpPacket(mapping, [0x11, 0x88], encoded.AsSpan(start + 7, length - 7),
                        packet, sequence++, timestamp, 0x11223344, 41);
                    _ = await sender.SendAsync(packet.AsMemory(0, written), destination, deadline.Token);
                    timestamp += 1024;
                    start += length;
                    await Task.Delay(5, deadline.Token);
                }
                return;
            }
            if (opus)
            {
                var audioPacket = new byte[600];
                uint timestamp = 0;
                foreach (var packet in opusPackets)
                {
                    if (process.HasExited) { break; }
                    var written = endpoint.WriteOpusRtpPacket(mapping, packet, audioPacket, sequence++, timestamp,
                        0x11223344, timestamp == 0);
                    _ = await sender.SendAsync(audioPacket.AsMemory(0, written), destination, deadline.Token);
                    timestamp += 960;
                    await Task.Delay(5, deadline.Token);
                }
                return;
            }
            if (h264)
            {
                var videoPacket = new byte[300];
                for (uint frame = 0; frame < 8 && !process.HasExited; frame++)
                {
                    for (var index = 0; index < nalUnits.Count; index++)
                    {
                        var nal = nalUnits[index];
                        var next = 0;
                        while (next < nal.Length)
                        {
                            var (written, nextOffset) = endpoint.WriteH264RtpPacket(mapping, nal.Span, next, videoPacket,
                                sequence++, frame * 18_000, 0x11223344, index == nalUnits.Count - 1);
                            _ = await sender.SendAsync(videoPacket.AsMemory(0, written), destination, deadline.Token);
                            next = nextOffset;
                        }
                    }
                    await Task.Delay(15, deadline.Token);
                }
                return;
            }
            var wire = new byte[12 + 188 * 7];
            var offset = 0;
            while (offset < encoded.Length && !process.HasExited)
            {
                var written = endpoint.WriteMpegTsRtpPacket(mapping, encoded.AsSpan(offset), wire,
                    sequence++, (uint)offset, 0x11223344, false);
                _ = await sender.SendAsync(wire.AsMemory(0, written), destination, deadline.Token);
                offset += written - 12;
                await Task.Delay(2, deadline.Token);
            }
        }

        async Task VerifySrtAsync(int port, bool callerConsumes)
        {
            const int payloadLimit = 1128;
            var input = ProducerOptions("SRT");
            input["protocoloptions"]!["endpoints"]![0]!["uri"] = FormattableString.Invariant($"srt://127.0.0.1:{port}");
            input["protocoloptions"]!["streamid"] = "public-media";
            if (callerConsumes) { input["usage"] = new JsonArray("consumer"); }
            else { input["protocoloptions"]!["videocodec"] = "none"; }
            var definition = EndpointDefinition.MaterializeMedia(RegistryJson.Parse(input.ToJsonString()));
            if (!callerConsumes)
            {
                _ = definition.ValidateMediaInput("mpegts", [], ["AAC"], static value =>
                    value is { Protocol: "SRT", VideoCodec: null, AudioCodec: "AAC" });
            }
            var route = definition.GetSrtLiveCallerRoute(0, (uri, id) =>
                uri.Host == "127.0.0.1" && uri.Port == port && id == "public-media");
            var options = FormattableString.Invariant($"transtype=live&payload_size={payloadLimit}&latency=20000");
            var listener = FormattableString.Invariant($"srt://127.0.0.1:{port}?mode=listener&{options}");
            var caller = $"{route.Listener.OriginalString}?mode=caller&{options}&streamid={Uri.EscapeDataString(route.StreamId!)}";
            using var samples = new MemoryStream();
            if (callerConsumes)
            {
                var consumed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                await RunFfmpegAsync(SrtSenderArguments(listener), Stream.Null, ReceiveSrtAsync, writeInput: FeedListenerAsync);

                async Task ReceiveSrtAsync(Process process)
                {
                    try
                    {
                        if (!await WaitForUdpListenerAsync(process, port)) { return; }
                        await RunFfmpegAsync(SrtReceiverArguments(caller), samples);
                    }
                    finally
                    {
                        consumed.SetResult();
                    }
                }

                async Task FeedListenerAsync(Stream stdin)
                {
                    await stdin.WriteAsync(encoded, deadline.Token);
                    await stdin.FlushAsync(deadline.Token);
                    await consumed.Task.WaitAsync(deadline.Token);
                }
            }
            else
            {
                await RunFfmpegAsync(SrtReceiverArguments(listener), samples, SendSrtAsync);
            }
            await Assert.That(samples.Length).IsEqualTo(6_144L);
            await Assert.That(samples.ToArray().Any(static sample => sample != 0)).IsTrue();

            static string[] SrtSenderArguments(string address) =>
                ["-f", "data", "-raw_packet_size", "1128", "-i", "pipe:0", "-map", "0:0",
                    "-c", "copy", "-f", "data", "-flush_packets", "1", address];

            static string[] SrtReceiverArguments(string address) =>
                ["-f", "mpegts", "-analyzeduration", "200000", "-probesize", "8192", "-i", address,
                    "-map", "0:a:0", "-frames:a", "3", "-f", "s16le", "pipe:1"];

            async Task SendSrtAsync(Process process)
            {
                if (!await WaitForUdpListenerAsync(process, port)) { return; }
                await RunFfmpegAsync(SrtSenderArguments(caller), Stream.Null,
                    writeInput: stdin => FeedAsync(stdin, process));
            }

            async Task FeedAsync(Stream stdin, Process listenerProcess)
            {
                var offset = 0;
                while (offset < encoded.Length)
                {
                    var count = definition.SelectMpegTsPayload(encoded.AsSpan(offset), payloadLimit).Length;
                    await stdin.WriteAsync(encoded.AsMemory(offset, count), deadline.Token);
                    offset += count;
                }
                await stdin.FlushAsync(deadline.Token);
                await listenerProcess.WaitForExitAsync(deadline.Token);
            }
        }

        async Task RunFfmpegAsync(string[] arguments, Stream output, Func<Process, Task>? feed = null,
            byte[]? stdin = null, Func<Stream, Task>? writeInput = null)
        {
            var start = new ProcessStartInfo(executable)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = stdin is not null || writeInput is not null,
                CreateNoWindow = true
            };
            start.ArgumentList.Add("-nostdin");
            start.ArgumentList.Add("-hide_banner");
            start.ArgumentList.Add("-loglevel");
            start.ArgumentList.Add("error");
            foreach (var argument in arguments)
            {
                start.ArgumentList.Add(argument);
            }
            using var process = Process.Start(start) ?? throw new InvalidOperationException("FFmpeg did not start.");
            try
            {
                var copy = process.StandardOutput.BaseStream.CopyToAsync(output, deadline.Token);
                var stderr = process.StandardError.ReadToEndAsync(deadline.Token);
                if (stdin is not null)
                {
                    await process.StandardInput.BaseStream.WriteAsync(stdin, deadline.Token);
                    process.StandardInput.Close();
                }
                await Task.WhenAll(writeInput is null ? Task.CompletedTask : WriteInputAsync(),
                    feed is null ? Task.CompletedTask : feed(process));
                await process.WaitForExitAsync(deadline.Token);
                await copy;
                var diagnostic = await stderr;
                if (process.ExitCode != 0)
                {
                    throw new InvalidOperationException($"FFmpeg exited with code {process.ExitCode}: {diagnostic}");
                }

                async Task WriteInputAsync()
                {
                    await writeInput!(process.StandardInput.BaseStream);
                    process.StandardInput.Close();
                }
            }
            finally
            {
                if (!process.HasExited)
                {
                    process.Kill();
                    await process.WaitForExitAsync();
                }
            }
        }

        static List<ReadOnlyMemory<byte>> SplitAnnexBNals(byte[] bytes)
        {
            var units = new List<ReadOnlyMemory<byte>>();
            var start = -1;
            for (var i = 0; i + 2 < bytes.Length; i++)
            {
                if (bytes[i] != 0 || bytes[i + 1] != 0 || bytes[i + 2] != 1) { continue; }
                if (start >= 0)
                {
                    var end = i;
                    while (end > start && bytes[end - 1] == 0) { end--; }
                    units.Add(bytes.AsMemory(start, end - start));
                }
                start = i + 3;
                i += 2;
            }
            if (start >= 0) { units.Add(bytes.AsMemory(start)); }
            if (units.Count == 0) { throw new InvalidDataException("FFmpeg emitted no Annex B NAL units."); }
            return units;
        }

        static List<byte[]> ReadOggOpusPackets(byte[] bytes)
        {
            var data = bytes.AsSpan();
            var packets = new List<byte[]>();
            using var incomplete = new MemoryStream();
            while (!data.IsEmpty)
            {
                if (data.Length < 27 || !data[..4].SequenceEqual("OggS"u8) || data[4] != 0)
                {
                    throw new InvalidDataException("FFmpeg emitted an invalid Ogg page.");
                }
                var segmentCount = data[26];
                if (data.Length < 27 + segmentCount) { throw new InvalidDataException("The Ogg lacing table is incomplete."); }
                var segments = data.Slice(27, segmentCount);
                var offset = 27 + segmentCount;
                foreach (var length in segments)
                {
                    if (length > data.Length - offset) { throw new InvalidDataException("An Ogg packet is incomplete."); }
                    incomplete.Write(data.Slice(offset, length));
                    offset += length;
                    if (length == 255) { continue; }
                    packets.Add(incomplete.ToArray());
                    incomplete.SetLength(0);
                }
                data = data[offset..];
            }
            if (incomplete.Length != 0 || packets.Count < 5 || !packets[0].AsSpan().StartsWith("OpusHead"u8) ||
                !packets[1].AsSpan().StartsWith("OpusTags"u8))
            {
                throw new InvalidDataException("FFmpeg did not emit a complete Ogg Opus stream.");
            }
            return packets.GetRange(2, packets.Count - 2);
        }

        static (int Rtp, int Rtcp) ReserveLoopbackPortPair()
        {
            for (var attempt = 0; attempt < 16; attempt++)
            {
                var port = Random.Shared.Next(20_000, 45_000) & ~1;
                try
                {
                    using var rtp = new UdpClient(new IPEndPoint(IPAddress.Loopback, port));
                    using var rtcp = new UdpClient(new IPEndPoint(IPAddress.Loopback, port + 1));
                    return (port, port + 1);
                }
                catch (SocketException exception) when (exception.SocketErrorCode == SocketError.AddressAlreadyInUse)
                {
                }
            }
            throw new IOException("Could not reserve a free loopback RTP and RTCP port pair for FFmpeg.");
        }
    }

    [Test]
    public async Task H264RtpModeOneWritesFuAFragmentsAndMarksOnlyTheEndOfAnAccessUnit()
    {
        var endpoint = EndpointDefinition.MaterializeMedia(ValidEndpoint("RTP/2", "producer"));
        var mapping = new MediaRtpPayloadMapping(0, "video", 5004, "RTP/AVP", true, 103, "H264", 90_000,
            null, "packetization-mode=1");
        var nal = Convert.FromHexString("65AA11BB22CC");
        var packet = new byte[16];
        var first = endpoint.WriteH264RtpPacket(mapping, nal, 0, packet, 0xFFFE, 2400, 0x11223344, true);
        await Assert.That(first).IsEqualTo((16, 3));
        await Assert.That(Convert.ToHexString(packet)).IsEqualTo("8067FFFE00000960112233447C85AA11");
        var second = endpoint.WriteH264RtpPacket(mapping, nal, first.NextOffset, packet, 0xFFFF, 2400, 0x11223344, true);
        await Assert.That(second).IsEqualTo((16, 5));
        await Assert.That(Convert.ToHexString(packet)).IsEqualTo("8067FFFF00000960112233447C05BB22");
        var third = endpoint.WriteH264RtpPacket(mapping, nal, second.NextOffset, packet, 0, 2400, 0x11223344, true);
        await Assert.That(third).IsEqualTo((15, nal.Length));
        await Assert.That(Convert.ToHexString(packet.AsSpan(0, 15))).IsEqualTo("80E7000000000960112233447C45CC");
    }

    [Test]
    public async Task H264RtpDefaultModeWritesASingleNalAndDoesNotFragment()
    {
        var endpoint = EndpointDefinition.MaterializeMedia(ValidEndpoint("RTP/2", "producer"));
        var mapping = new MediaRtpPayloadMapping(0, "video", 5004, "RTP/AVP", true, 96, "H264", 90_000,
            null, "profile-level-id=42e01f");
        var nal = Convert.FromHexString("61AABB");
        var packet = new byte[15];
        var written = endpoint.WriteH264RtpPacket(mapping, nal, 0, packet, 1, 2400, 0x11223344, false);
        await Assert.That(written).IsEqualTo((15, nal.Length));
        await Assert.That(Convert.ToHexString(packet)).IsEqualTo("80600001000009601122334461AABB");
        await Assert.That(() => endpoint.WriteH264RtpPacket(mapping, nal, 0, packet.AsSpan(0, 14), 1, 0, 0, true))
            .Throws<ArgumentException>();
        await Assert.That(() => endpoint.WriteH264RtpPacket(mapping with { FormatParameters = "packetization-mode=2" },
            nal, 0, packet, 1, 0, 0, true)).Throws<NotSupportedException>();
    }

    [Test]
    [Arguments("80E70002000009601122334465AA11", "AA11", true, true, true)]
    [Arguments("8067000200000960112233447C85AA11", "AA11", true, false, false)]
    [Arguments("8067000200000960112233447C25BB22", "BB22", false, false, false)]
    [Arguments("80E7000200000960112233447C45CC", "CC", false, true, true)]
    [Arguments("8067000200000960112233447C05", "", false, false, false)]
    public async Task H264RtpReaderReturnsNalBodyAndOriginalHeader(
        string wire, string expectedBody, bool start, bool end, bool marker)
    {
        var endpoint = EndpointDefinition.MaterializeMedia(ValidEndpoint("RTP/2", "consumer"));
        var mapping = new MediaRtpPayloadMapping(0, "video", 5004, "RTP/AVP", false, 103, "H264", 90_000,
            null, "packetization-mode=1");

        var body = Convert.ToHexString(endpoint.ReadH264RtpPacket(mapping, Convert.FromHexString(wire),
            out var header, out var fragment));
        await Assert.That(body).IsEqualTo(expectedBody);
        await Assert.That(fragment).IsEqualTo(new MediaH264NalFragment(0x65, start, end));
        await Assert.That(header).IsEqualTo(new MediaRtpPacketHeader(2, 2400, 0x11223344, marker));
    }

    [Test]
    [Arguments("packetization-mode=1", "80E7000200000960112233447C85AA", "invalid flags")]
    [Arguments("packetization-mode=1", "8067000200000960112233447CC5AA", "invalid flags")]
    [Arguments(null, "8067000200000960112233447C85AA", "FU-A in mode 1")]
    public async Task H264RtpReaderRejectsInvalidFragmentFlagsAndMode(string? parameters, string wire, string error)
    {
        var endpoint = EndpointDefinition.MaterializeMedia(ValidEndpoint("RTP/2", "consumer"));
        var mapping = new MediaRtpPayloadMapping(0, "video", 5004, "RTP/AVP", false, 103, "H264", 90_000,
            null, parameters);
        var packet = Convert.FromHexString(wire);
        var failure = await Assert.That(() => endpoint.ReadH264RtpPacket(mapping, packet, out _, out _).Length)
            .Throws<ArgumentException>();
        await Assert.That(failure!.Message).Contains(error);
    }

    [Test]
    public async Task H264RtpAssemblyWrapsTheSequenceAndReturnsAnOwnedNal()
    {
        var assembler = new MediaH264NalAssembler(maxNalBytes: 4);
        var body = new byte[] { 0xA1 };
        var first = assembler.Append(new(65_535, 900, 7, false), new(0x65, true, false), body);
        body[0] = 0xB2;
        var second = assembler.Append(new(0, 900, 7, false), new(0x65, false, false), body);
        var complete = assembler.Append(new(1, 900, 7, true), new(0x65, false, true), [0xC3]);
        _ = assembler.Append(new(2, 901, 7, true), new(0x41, true, true), [0xFF]);

        await Assert.That(first).IsNull();
        await Assert.That(second).IsNull();
        await Assert.That(Convert.ToHexString(complete!)).IsEqualTo("65A1B2C3");
    }

    [Test]
    [Arguments("gap")]
    [Arguments("timestamp")]
    [Arguments("source")]
    [Arguments("nal-header")]
    [Arguments("oversized")]
    public async Task H264RtpAssemblyDiscardsIncompleteDataAfterDiscontinuity(string fault)
    {
        var assembler = new MediaH264NalAssembler(maxNalBytes: 3);
        _ = assembler.Append(new(1, 900, 7, false), new(0x65, true, false), [0xA1]);
        var header = new MediaRtpPacketHeader(
            fault == "gap" ? (ushort)3 : (ushort)2, fault == "timestamp" ? 901u : 900u, fault == "source" ? 8u : 7u, true);
        var nalHeader = fault == "nal-header" ? (byte)0x61 : (byte)0x65;
        byte[] body = fault == "oversized" ? [0xB2, 0xC3] : [0xB2];
        await Assert.That(() => assembler.Append(header, new(nalHeader, false, true), body)).Throws<InvalidDataException>();
        await Assert.That(() => assembler.Append(new(2, 900, 7, true), new(0x65, false, true), body))
            .Throws<InvalidDataException>();
        var complete = assembler.Append(new(4, 901, 7, true), new(0x61, true, true), [0xDD]);
        await Assert.That(Convert.ToHexString(complete!)).IsEqualTo("61DD");
    }

    [Test]
    [Arguments("780003674200000268CE", 2, null)]
    [Arguments("780003674200000268CE", 1, "range buffer")]
    [Arguments("780003674200000368CE", 2, "invalid or truncated")]
    [Arguments("780003674200000278CE", 2, "invalid or truncated")]
    [Arguments("180003674200000268CE", 2, null)]
    public async Task H264RtpAggregationReaderChecksAllNalsBeforeReturningPacketRanges(
        string aggregate, int capacity, string? error)
    {
        var endpoint = EndpointDefinition.MaterializeMedia(ValidEndpoint("RTP/2", "consumer"));
        var mapping = new MediaRtpPayloadMapping(0, "video", 5004, "RTP/AVP", false, 103, "H264", 90_000,
            null, "packetization-mode=1");
        var wire = Convert.FromHexString("B1E70002000009601122334455667788BEDE000100000000" + aggregate + "0002");
        var sentinel = 99..100;
        var ranges = Enumerable.Repeat(sentinel, capacity).ToArray();
        if (error is not null)
        {
            var failure = await Assert.That(() => endpoint.ReadH264RtpAggregationPacket(mapping, wire, ranges, out _))
                .Throws<ArgumentException>();
            await Assert.That(failure!.Message).Contains(error);
            await Assert.That(ranges.All(range => range.Equals(sentinel))).IsTrue();
            return;
        }

        var count = endpoint.ReadH264RtpAggregationPacket(mapping, wire, ranges, out var header);
        await Assert.That(count).IsEqualTo(2);
        await Assert.That(header).IsEqualTo(new MediaRtpPacketHeader(2, 2400, 0x11223344, true));
        await Assert.That(Convert.ToHexString(wire.AsSpan()[ranges[0]])).IsEqualTo("674200");
        await Assert.That(Convert.ToHexString(wire.AsSpan()[ranges[1]])).IsEqualTo("68CE");
    }

    [Test]
    [Arguments("F8AA", 960)]
    [Arguments("F9AABBCCDD", 1920)]
    [Arguments("FA02AABBCC", 1920)]
    [Arguments("FBC3020101AABBCC0000", 2880)]
    [Arguments("8330", 5760)]
    [Arguments("83B0", 0)]
    public async Task OpusRtpCarriesOnePacketAndComputesDuration(string encoded, int samples)
    {
        var input = ProducerOptions("RTP/2");
        input["protocoloptions"]!["audiocodec"] = "Opus";
        input["protocoloptions"]!["videocodec"] = "none";
        var producer = EndpointDefinition.MaterializeMedia(RegistryJson.Parse(input.ToJsonString()));
        var consumer = EndpointDefinition.MaterializeMedia(ValidEndpoint("RTP/2", "consumer"));
        var mapping = new MediaRtpPayloadMapping(0, "audio", 5004, "RTP/AVP", true, 111, "opus", 48_000, "2", null);
        var opus = Convert.FromHexString(encoded);
        var wire = new byte[12 + opus.Length];
        if (samples == 0)
        {
            await Assert.That(() => producer.WriteOpusRtpPacket(mapping, opus, wire, 12, 96, 4, true))
                .Throws<InvalidDataException>();
            return;
        }

        var written = producer.WriteOpusRtpPacket(mapping, opus, wire, 12, 96, 4, true);
        await Assert.That(written).IsEqualTo(wire.Length);
        await Assert.That(Convert.ToHexString(wire)).IsEqualTo("80EF000C0000006000000004" + encoded);
        var returned = Convert.ToHexString(consumer.ReadOpusRtpPacket(mapping, wire, out var header, out var duration));
        await Assert.That(returned).IsEqualTo(encoded);
        await Assert.That(header).IsEqualTo(new MediaRtpPacketHeader(12, 96, 4, true));
        await Assert.That(duration).IsEqualTo(samples);
    }

    [Test]
    [Arguments("F900")]
    [Arguments("FAFC")]
    [Arguments("FB00")]
    [Arguments("FB07")]
    [Arguments("FB41FF")]
    public async Task OpusRtpReaderRejectsInvalidFrameLayout(string encoded)
    {
        var consumer = EndpointDefinition.MaterializeMedia(ValidEndpoint("RTP/2", "consumer"));
        var mapping = new MediaRtpPayloadMapping(0, "audio", 5004, "RTP/AVP", false, 111, "opus", 48_000, "2", null);
        var wire = Convert.FromHexString("806F000C0000006000000004" + encoded);
        await Assert.That(() => consumer.ReadOpusRtpPacket(mapping, wire, out _, out _).Length)
            .Throws<InvalidDataException>();
    }

    [Test]
    [Arguments("MPEGTS-UDP", 1316, 7)]
    [Arguments("MPEGTS-UDP", 563, 2)]
    [Arguments("SRT", 1500, 7)]
    [Arguments("SRT", 563, 2)]
    public async Task MpegTsPayloadKeepsPacketsWholeAndInOrder(string protocol, int payloadBudget, int firstCount)
    {
        var endpoint = EndpointDefinition.MaterializeMedia(ValidEndpoint(protocol, "producer"));
        var packets = new byte[188 * 8];
        for (var packet = 0; packet < 8; packet++)
        {
            packets[188 * packet] = 0x47;
            packets[188 * packet + 1] = (byte)packet;
        }

        var first = endpoint.SelectMpegTsPayload(packets, payloadBudget).ToArray();
        var next = endpoint.SelectMpegTsPayload(packets.AsSpan(first.Length), payloadBudget).ToArray();
        var consumer = EndpointDefinition.MaterializeMedia(ValidEndpoint(protocol, "consumer"));
        await Assert.That(consumer.ReadMpegTsPayload(first, payloadBudget).SequenceEqual(first)).IsTrue();
        await Assert.That(consumer.ReadMpegTsPayload(next, payloadBudget).SequenceEqual(next)).IsTrue();
        await Assert.That(() => consumer.ReadMpegTsPayload(packets, payloadBudget).Length).Throws<ArgumentException>();
        await Assert.That(first.AsSpan().SequenceEqual(packets.AsSpan(0, 188 * firstCount))).IsTrue();
        await Assert.That(next[1]).IsEqualTo((byte)firstCount);
        await Assert.That(next.Length).IsEqualTo(188 * Math.Min(firstCount, 8 - firstCount));
    }

    [Test]
    public async Task MpegTsPayloadRejectsABudgetTooSmallForOnePacketAndInvalidFraming()
    {
        var endpoint = EndpointDefinition.MaterializeMedia(ValidEndpoint("MPEGTS-UDP", "producer"));
        var packets = new byte[376];
        packets[0] = 0x47;
        await Assert.That(endpoint.SelectMpegTsPayload(packets, 188).Length).IsEqualTo(188);
        await Assert.That(() => endpoint.SelectMpegTsPayload(packets, 376).Length).Throws<ArgumentException>();
        await Assert.That(() => endpoint.SelectMpegTsPayload(packets.AsSpan(0, 189), 188).Length)
            .Throws<ArgumentException>();
        await Assert.That(() => endpoint.SelectMpegTsPayload(packets, 187).Length).Throws<ArgumentOutOfRangeException>();

        var consumer = EndpointDefinition.MaterializeMedia(ValidEndpoint("MPEGTS-UDP", "consumer"));
        await Assert.That(() => consumer.ReadMpegTsPayload(packets, 376).Length).Throws<ArgumentException>();
        packets[188] = 0x47;
        await Assert.That(() => consumer.ReadMpegTsPayload(packets, 375).Length).Throws<ArgumentException>();
        await Assert.That(() => consumer.ReadMpegTsPayload(packets.AsSpan(0, 189), 376).Length).Throws<ArgumentException>();
        await Assert.That(() => consumer.ReadMpegTsPayload([], 376).Length).Throws<ArgumentException>();
    }

    [Test]
    [Arguments("SRT", "consumer", "/usage")]
    [Arguments("RTP/2", "producer", "/protocol")]
    public async Task MpegTsPayloadDoesNotUseUdpOrSrtFramingForOtherRolesOrCarriages(
        string protocol, string usage, string path)
    {
        var endpoint = EndpointDefinition.MaterializeMedia(ValidEndpoint(protocol, usage));
        var packet = new byte[188];
        packet[0] = 0x47;
        var failure = await Assert.That(() => endpoint.SelectMpegTsPayload(packet, 188).Length).Throws<RegistryException>();
        await Assert.That(failure!.Diagnostic.Path).IsEqualTo(path);

        var receive = EndpointDefinition.MaterializeMedia(ValidEndpoint(protocol, "producer"));
        var receiveFailure = await Assert.That(() => receive.ReadMpegTsPayload(packet, 188).Length).Throws<RegistryException>();
        await Assert.That(receiveFailure!.Diagnostic.Path).IsEqualTo(path);
    }

    [Test]
    [Arguments("producer", "rtmps://[2001:db8::1]:443/", "publish", "live")]
    [Arguments("consumer", "rtmp://media.example.test:1935", "play", null)]
    public async Task RtmpRouteEscapesApplicationSegmentsButPreservesTheCommandArguments(
        string usage, string address, string command, string? publishType)
    {
        var endpoint = RegistryJson.Parse(new JsonObject
        {
            ["protocol"] = "RTMP/1.0",
            ["usage"] = new JsonArray(usage),
            ["protocoloptions"] = new JsonObject
            {
                ["endpoints"] = new JsonArray(new JsonObject { ["uri"] = address }),
                ["application"] = "live/caf\u00e9 %2F/../west",
                ["streamname"] = "studio/main?quality=high"
            }
        }.ToJsonString());
        var route = EndpointDefinition.MaterializeMedia(endpoint).GetRtmpRoute(0);
        await Assert.That(route.TcUrl).IsEqualTo(address.TrimEnd('/') + "/live/caf%C3%A9%20%252F/%2E%2E/west");
        await Assert.That(route.Application).IsEqualTo("live/caf\u00e9 %2F/../west");
        await Assert.That(route.StreamName).IsEqualTo("studio/main?quality=high");
        await Assert.That(route.Command).IsEqualTo(command);
        await Assert.That(route.PublishType).IsEqualTo(publishType);
    }

    [Test]
    [Arguments("/legacy")]
    [Arguments("?region=west")]
    public async Task RtmpRouteDoesNotDiscardAnAuthoredPathOrQuery(string suffix)
    {
        var endpoint = EndpointDefinition.MaterializeMedia(RegistryJson.Parse($$"""
            {"protocol":"RTMP/1.0","usage":["consumer"],"protocoloptions":{
              "endpoints":[{"uri":"rtmp://media.example.test:1935{{suffix}}"}],
              "application":"live","streamname":"studio"}
            }
            """));
        var failure = await Assert.That(() => endpoint.GetRtmpRoute(0)).Throws<RegistryException>();
        await Assert.That(failure!.Diagnostic.Code).IsEqualTo("invalid_endpoint_address");
        await Assert.That(failure.Diagnostic.Path).IsEqualTo("/protocoloptions/endpoints/0/uri");
    }

    [Test]
    [NotInParallel]
    public async Task SrtLiveCallerPublishesAndReadsTheSelectedPublicRoute()
    {
        var executable = Environment.GetEnvironmentVariable("XREGISTRY_TEST_MEDIAMTX");
        var ffmpeg = Environment.GetEnvironmentVariable("XREGISTRY_TEST_FFMPEG");
        if (string.IsNullOrEmpty(executable) || string.IsNullOrEmpty(ffmpeg))
        {
            throw new TUnit.Core.Exceptions.SkipTestException("Set XREGISTRY_TEST_MEDIAMTX and XREGISTRY_TEST_FFMPEG for independent SRT routing.");
        }

        int port;
        using (var reservation = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
        {
            port = ((IPEndPoint)reservation.Client.LocalEndPoint!).Port;
        }
        var listener = FormattableString.Invariant($"srt://127.0.0.1:{port}");
        var directory = Directory.CreateTempSubdirectory("xregistry-srt-");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        {
            var config = Path.Combine(directory.FullName, "mediamtx.yml");
            await File.WriteAllTextAsync(config, FormattableString.Invariant($"""
                logDestinations: [stdout]
                rtsp: false
                rtmp: false
                hls: false
                webrtc: false
                moq: false
                srt: true
                srtAddress: 127.0.0.1:{port}
                paths:
                  studio-main:
                    source: publisher
                """), deadline.Token);
            using var server = StartPeer(executable, [config], redirectOutput: true);
            var serverError = server.StandardError.ReadToEndAsync();
            try
            {
                await AwaitLogAsync("[SRT] started with listener on");
                foreach (var invalid in new string?[] { null, "", "studio-main", "#!::r=studio-main,m=request", "#!::r=other,m=publish" })
                {
                    var denied = await Assert.That(() => Route("producer", invalid)).Throws<UnauthorizedAccessException>();
                    await Assert.That(denied!.Message).DoesNotContain("studio-main");
                }
                var producer = Route("producer", "#!::r=studio-main,m=publish");
                using var sender = StartPeer(ffmpeg, ["-nostdin", "-hide_banner", "-loglevel", "error", "-re",
                    "-f", "lavfi", "-i", "sine=sample_rate=48000", "-c:a", "aac", "-f", "mpegts",
                    "-srt_streamid", producer.StreamId!, producer.Listener.OriginalString + "?mode=caller&transtype=live"],
                    redirectOutput: false);
                var senderError = sender.StandardError.ReadToEndAsync();
                try
                {
                    await AwaitLogAsync("is publishing to path 'studio-main'");
                    var consumer = Route("consumer", "#!::r=studio-main,m=request");
                    using var receiver = StartPeer(ffmpeg, ["-nostdin", "-hide_banner", "-loglevel", "error",
                        "-srt_streamid", consumer.StreamId!, "-f", "mpegts", "-analyzeduration", "200000",
                        "-probesize", "8192", "-i", consumer.Listener.OriginalString + "?mode=caller&transtype=live",
                        "-map", "0:a:0", "-frames:a", "3", "-ac", "1", "-f", "s16le", "pipe:1"], redirectOutput: true);
                    try
                    {
                        var error = receiver.StandardError.ReadToEndAsync();
                        var samples = new byte[3 * 1024 * 2];
                        await receiver.StandardOutput.BaseStream.ReadExactlyAsync(samples, deadline.Token);
                        await receiver.WaitForExitAsync(deadline.Token);
                        await Assert.That(receiver.ExitCode).IsZero().Because(await error);
                        await Assert.That(samples.AsSpan().IndexOfAnyExcept((byte)0)).IsGreaterThanOrEqualTo(0);
                        await AwaitLogAsync("is reading from path 'studio-main'");
                    }
                    finally { await StopAsync(receiver); }
                }
                finally
                {
                    await StopAsync(sender);
                    _ = await senderError;
                }
            }
            finally
            {
                await StopAsync(server);
                _ = await serverError;
            }

            async Task AwaitLogAsync(string marker)
            {
                while (await server.StandardOutput.ReadLineAsync(deadline.Token) is { } line)
                {
                    if (line.Contains(marker, StringComparison.Ordinal)) { return; }
                }
                throw new InvalidOperationException("MediaMTX exited before reporting " + marker + ": " + await serverError);
            }
        }
        finally { directory.Delete(recursive: true); }

        (Uri Listener, string? StreamId) Route(string role, string? streamId)
        {
            var options = new JsonObject
            {
                ["endpoints"] = new JsonArray(new JsonObject { ["uri"] = listener })
            };
            if (streamId is not null) { options["streamid"] = streamId; }
            if (role == "producer") { options["videocodec"] = "none"; }
            var endpoint = EndpointDefinition.MaterializeMedia(Endpoint("SRT", role, options.ToJsonString()));
            var allowed = role == "producer" ? "#!::r=studio-main,m=publish" : "#!::r=studio-main,m=request";
            return endpoint.GetSrtLiveCallerRoute(0, (uri, id) => uri.OriginalString == listener && id == allowed);
        }

        static async Task StopAsync(Process process)
        {
            if (!process.HasExited) { process.Kill(); }
            await process.WaitForExitAsync();
        }
    }

    [Test]
    [Arguments("producer", null)]
    [Arguments("consumer", "")]
    [Arguments("consumer", "#!::r=caf\u00e9/main,m=request")]
    public async Task SrtLiveCallerRoutePreservesTheSelectedListenerAndStreamId(string usage, string? streamId)
    {
        var input = JsonNode.Parse(ValidEndpoint("SRT", usage).RootElement.GetRawText())!;
        var options = input["protocoloptions"]!;
        options["channel"] = "not-a-stream-id";
        options["endpoints"]!.AsArray().Add((JsonNode)new JsonObject { ["uri"] = "srt://[2001:db8::1]:9001/" });
        if (streamId is not null) { options["streamid"] = streamId; }

        var endpoint = EndpointDefinition.MaterializeMedia(RegistryJson.Parse(input.ToJsonString()));
        var route = endpoint.GetSrtLiveCallerRoute(1, (uri, id) =>
            uri.OriginalString == "srt://[2001:db8::1]:9001" && id == streamId);
        await Assert.That(route.Listener.OriginalString).IsEqualTo("srt://[2001:db8::1]:9001");
        await Assert.That(route.StreamId).IsEqualTo(streamId);
    }

    [Test]
    public async Task SrtLiveCallerRouteDoesNotReadNativeSetupFromUriQuery()
    {
        var input = Endpoint("SRT", "consumer",
            """{"endpoints":[{"uri":"srt://media.example.test:9000?mode=listener"}],"streamid":"public"}""");
        var endpoint = EndpointDefinition.MaterializeMedia(input);
        var failure = await Assert.That(() => endpoint.GetSrtLiveCallerRoute(0,
            static (_, _) => throw new InvalidOperationException("Invalid listener reached authorization."))).Throws<RegistryException>();
        await Assert.That(failure!.Diagnostic.Path).IsEqualTo("/protocoloptions/endpoints/0/uri");
    }

    [Test]
    [Arguments(null)]
    [Arguments("")]
    [Arguments("other-route")]
    public async Task SrtRoutePolicyCanRequireAPublicStreamIdWithoutUsingTheChannel(string? id)
    {
        var input = JsonNode.Parse(ValidEndpoint("SRT", "producer").RootElement.GetRawText())!;
        input["channel"] = "approved-route";
        if (id is not null) { input["protocoloptions"]!["streamid"] = id; }
        var endpoint = EndpointDefinition.MaterializeMedia(RegistryJson.Parse(input.ToJsonString()));
        var calls = 0;
        var failure = await Assert.That(() => endpoint.GetSrtLiveCallerRoute(0, (listener, value) =>
        {
            calls++;
            return listener.Host == "media.example.test" && value == "approved-route";
        })).Throws<UnauthorizedAccessException>();
        await Assert.That(calls).IsEqualTo(1);
        await Assert.That(failure!.Message).DoesNotContain("other-route");
        await Assert.That(failure.Message).DoesNotContain("media.example.test");
    }

    [Test]
    [Arguments("SRT", "streamformat", "{value}", "mpegts", "mpegts", "flv")]
    [Arguments("SRT", "videocodec", "{value}", "H264", "H264", "AAC")]
    [Arguments("SRT", "audiocodec", "{value}", "AAC", "AAC", "H264")]
    [Arguments("RTP/2", "sessiondescription", "{value}://media.example.test/session.sdp",
        "https", "https://media.example.test/session.sdp", "http")]
    [Arguments("RTMP/1.0", "application", "{value}", "live", "live", "")]
    [Arguments("RTMP/1.0", "streamname", "{value}", "camera", "camera", "")]
    [Arguments("WebRTC", "signaling", "{value}/RFC9725", "WHIP", "WHIP/RFC9725", "unknown")]
    [Arguments("WebRTC", "signalingreference", "{value}://media.example.test/signaling",
        "https", "https://media.example.test/signaling", "http")]
    public async Task MediaOptionTemplatesAreCheckedAfterBinding(string protocol, string name, string template,
        string valid, string expected, string invalid)
    {
        var input = ProducerOptions(protocol);
        if (name == "signalingreference")
        {
            input["protocoloptions"]!["signaling"] = "external";
        }
        input["protocoloptions"]![name] = template;
        var authored = RegistryJson.Parse(input.ToJsonString());
        await Assert.That(() => RegistryDomainRules.ValidateMediaEndpointMetadata(authored.RootElement)).ThrowsNothing();
        var arguments = RegistryJson.Parse(new JsonObject { ["value"] = valid }.ToJsonString());
        var result = EndpointDefinition.MaterializeMedia(authored, arguments);
        await Assert.That(result.GetProtocolOption(name).GetString()).IsEqualTo(expected);
        await Assert.That(result.Authored.RootElement.GetProperty("protocoloptions").GetProperty(name).GetString())
            .IsEqualTo(template);
        arguments = RegistryJson.Parse(new JsonObject { ["value"] = invalid }.ToJsonString());
        var failure = await Assert.That(() => EndpointDefinition.MaterializeMedia(authored, arguments))
            .Throws<RegistryException>() ?? throw new InvalidOperationException("The invalid resolved Media option was accepted.");
        await Assert.That(failure.Diagnostic.Code).IsEqualTo("invalid_attribute");
        await Assert.That(failure.Diagnostic.Path).IsEqualTo("/protocoloptions/" + name);
    }

    [Test]
    [Arguments("SRT")]
    [Arguments("WebRTC")]
    [Arguments("RTSP/1.0")]
    [Arguments("RTSP/2.0")]
    [Arguments("RTP/2")]
    [Arguments("MPEGTS-UDP")]
    [Arguments("RTMP/1.0")]
    [Arguments("HLS")]
    [Arguments("DASH")]
    [Arguments("RIST-Simple/2020")]
    [Arguments("RIST-Main/2024")]
    public async Task InheritedMediaOptionShapesRejectInvalidJsonKindsAtExactPaths(string protocol)
    {
        var definitions = BuiltInRegistryModels.Compile(RegistryModelKind.Media).Groups["endpoints"]
            .Attributes["protocol"].IfValues[protocol]["protocoloptions"].Attributes;
        await Assert.That(definitions["deployed"].Type).IsEqualTo(RegistryValueType.Boolean);
        await Assert.That(definitions["authorization"].Type).IsEqualTo(RegistryValueType.Array);
        foreach (var name in new[] { "type", "mechanism", "resourceuri", "authorityuri" })
        {
            await Assert.That(definitions["authorization"].Item!.Attributes[name].Type)
                .IsEqualTo(name.EndsWith("uri", StringComparison.Ordinal) ? RegistryValueType.Uri : RegistryValueType.String);
        }
        foreach (var invalid in new[] { "null", "\"true\"", "0", "[]", "{}" })
        {
            await RejectOption("deployed", invalid, "/protocoloptions/deployed");
        }
        foreach (var name in new[] { "endpoints", "authorization" })
        {
            foreach (var invalid in new[] { "null", "true", "false", "42", "\"value\"", "{}" })
            {
                await RejectOption(name, invalid, "/protocoloptions/" + name);
            }
            foreach (var invalid in new[] { "null", "true", "false", "42", "\"value\"", "[]" })
            {
                await RejectOption(name, "[" + invalid + "]", "/protocoloptions/" + name + "/0");
            }
        }
        foreach (var invalid in new[] { "null", "true", "false", "42", "[]", "{}" })
        {
            await RejectOption("endpoints", "[{\"uri\":" + invalid + "}]", "/protocoloptions/endpoints/0/uri");
            foreach (var name in new[] { "type", "mechanism", "resourceuri", "authorityuri" })
            {
                await RejectOption("authorization", "[{\"" + name + "\":" + invalid + "}]",
                    "/protocoloptions/authorization/0/" + name);
            }
        }

        async Task RejectOption(string name, string json, string path)
        {
            var input = JsonNode.Parse(ValidEndpoint(protocol, "consumer").RootElement.GetRawText())!.AsObject();
            input["protocoloptions"]![name] = JsonNode.Parse(json);
            var metadata = RegistryJson.Parse(input.ToJsonString());
            await Rejects(metadata, path);
            await RejectsCanonicalMediaMetadata(metadata, path);
        }
    }

    [Test]
    [Arguments("SRT")]
    [Arguments("WebRTC")]
    [Arguments("RTSP/1.0")]
    [Arguments("RTSP/2.0")]
    [Arguments("RTP/2")]
    [Arguments("MPEGTS-UDP")]
    [Arguments("RTMP/1.0")]
    [Arguments("HLS")]
    [Arguments("DASH")]
    [Arguments("RIST-Simple/2020")]
    [Arguments("RIST-Main/2024")]
    public async Task InheritedMediaOptionsPreservePreferenceAndDeferAuthorizationWithoutLivenessClaims(string protocol)
    {
        var original = ValidEndpoint(protocol, "consumer");
        var defaults = EndpointDefinition.MaterializeMedia(original);
        await Assert.That(defaults.IsDeployed).IsTrue();
        await Assert.That(defaults.Authored.RootElement.GetProperty("protocoloptions").TryGetProperty("deployed", out _)).IsFalse();
        foreach (var deployed in new[] { false, true })
        {
            var input = JsonNode.Parse(original.RootElement.GetRawText())!.AsObject();
            var options = input["protocoloptions"]!.AsObject();
            options["deployed"] = deployed;
            var first = options["endpoints"]![0]!.DeepClone().AsObject();
            first["vendor-rank"] = new JsonObject { ["preferred"] = true };
            var second = first.DeepClone().AsObject();
            second["uri"] = first["uri"]!.GetValue<string>().Replace("media.example.test", "backup.example.test", StringComparison.Ordinal);
            options["endpoints"] = new JsonArray(first, second);
            options["authorization"] = JsonNode.Parse("""
                [{"type":"SASL","mechanism":"VendorMechanism","resourceuri":"urn:media:camera","authorityuri":"../authorization",
                  "vendor-metadata":{"rank":1}},
                 {"type":"VendorAuthorization","authorityuri":"/custom/authorization"}]
                """);
            options["vendor-metadata"] = new JsonArray(1, "extension", false);
            var metadata = RegistryJson.Parse(input.ToJsonString());
            await Assert.That(() => RegistryDomainRules.ValidateMediaEndpointMetadata(metadata.RootElement)).ThrowsNothing();
            var result = EndpointDefinition.MaterializeMedia(metadata);
            await Assert.That(result.IsDeployed).IsEqualTo(deployed);
            foreach (var name in new[] { "endpoints", "authorization", "vendor-metadata" })
            {
                await Assert.That(result.GetProtocolOption(name).GetRawText())
                    .IsEqualTo(metadata.RootElement.GetProperty("protocoloptions").GetProperty(name).GetRawText());
            }
            await Assert.That(string.Join(",", result.DeferredChecks.Where(static check => check.Code == "authorization_configuration")
                .Select(static check => check.Path)))
                .IsEqualTo("/protocoloptions/authorization/0,/protocoloptions/authorization/1");
            await Assert.That(result.DeferredChecks.Any(static check => check.Code == "extension_option" &&
                check.Path == "/protocoloptions/vendor-metadata")).IsTrue();
        }
        var empty = JsonNode.Parse(original.RootElement.GetRawText())!.AsObject();
        empty["protocoloptions"]!["endpoints"] = new JsonArray();
        empty["protocoloptions"]!["authorization"] = new JsonArray();
        var emptyMetadata = RegistryJson.Parse(empty.ToJsonString());
        await Assert.That(() => RegistryDomainRules.ValidateMediaEndpointMetadata(emptyMetadata.RootElement)).ThrowsNothing();
        var emptyResult = EndpointDefinition.MaterializeMedia(emptyMetadata);
        await Assert.That(emptyResult.DeferredChecks.Any(static check => check.Code == "endpoint_address")).IsTrue();
        await Assert.That(emptyResult.DeferredChecks.Any(static check => check.Code == "authorization_configuration")).IsFalse();
        empty["protocoloptions"]!.AsObject().Remove("endpoints");
        empty["protocoloptions"]!.AsObject().Remove("authorization");
        var absentMetadata = RegistryJson.Parse(empty.ToJsonString());
        await Assert.That(() => RegistryDomainRules.ValidateMediaEndpointMetadata(absentMetadata.RootElement)).ThrowsNothing();
        var absentResult = EndpointDefinition.MaterializeMedia(absentMetadata);
        await Assert.That(absentResult.GetProtocolOption("endpoints").ValueKind).IsEqualTo(JsonValueKind.Undefined);
        await Assert.That(absentResult.GetProtocolOption("authorization").ValueKind).IsEqualTo(JsonValueKind.Undefined);
        await Assert.That(absentResult.DeferredChecks.Any(static check => check.Code == "endpoint_address")).IsTrue();
        await Assert.That(absentResult.DeferredChecks.Any(static check => check.Code == "authorization_configuration")).IsFalse();
        empty["protocoloptions"]!["endpoints"] = new JsonArray(new JsonObject { ["vendor-address"] = "not-a-network-uri" });
        var missingUri = RegistryJson.Parse(empty.ToJsonString());
        await Assert.That(() => RegistryDomainRules.ValidateMediaEndpointMetadata(missingUri.RootElement)).ThrowsNothing();
        await Rejects(missingUri, "/protocoloptions/endpoints/0/uri");
    }

    [Test]
    [Arguments("null")]
    [Arguments("true")]
    [Arguments("false")]
    [Arguments("42")]
    [Arguments("\"text\"")]
    [Arguments("[]")]
    public async Task EndpointDeprecationRejectsNonObjectValuesWithoutTreatingNullAsADeclaration(string json)
    {
        var input = ProducerOptions("SRT");
        input["deprecated"] = JsonNode.Parse(json);
        var metadata = RegistryJson.Parse(input.ToJsonString());
        if (json == "null")
        {
            await Assert.That(() => RegistryDomainRules.ValidateMediaEndpointMetadata(metadata.RootElement)).ThrowsNothing();
            await Assert.That(EndpointDefinition.MaterializeMedia(metadata).Authored.RootElement.GetProperty("deprecated").ValueKind)
                .IsEqualTo(JsonValueKind.Null);
        }
        else
        {
            await Rejects(metadata, "/deprecated");
            await RejectsCanonicalMediaMetadata(metadata, "/deprecated");
            await Assert.That(() => EndpointDefinition.ValidateAuthored(metadata)).Throws<RegistryException>();
        }
    }

    [Test]
    [Arguments("effective")]
    [Arguments("removal")]
    [Arguments("alternative")]
    [Arguments("docs")]
    [Arguments("documentation")]
    public async Task EndpointDeprecationRejectsInvalidKnownMemberKindsAndSyntax(string name)
    {
        foreach (var invalid in new[] { "true", "false", "42", "[]", "{}", "\"not a timestamp or URI\"" })
        {
            var input = ProducerOptions("SRT");
            input["deprecated"] = new JsonObject { [name] = JsonNode.Parse(invalid) };
            var metadata = RegistryJson.Parse(input.ToJsonString());
            await Rejects(metadata, "/deprecated/" + name);
            await RejectsCanonicalMediaMetadata(metadata, "/deprecated/" + name);
            var failure = await Assert.That(() => EndpointDefinition.Materialize(metadata)).Throws<RegistryException>()
                ?? throw new InvalidOperationException("The ordinary Endpoint path accepted invalid deprecation metadata.");
            await Assert.That(failure.Diagnostic.Code).IsEqualTo("invalid_attribute");
            await Assert.That(failure.Diagnostic.Path).IsEqualTo("/deprecated/" + name);
        }
    }

    [Test]
    [Arguments("effective", "2026-02-29T00:00:00Z")]
    [Arguments("removal", "2026-10-30T25:00:00Z")]
    [Arguments("effective", "2026-10-30T12:00:00")]
    [Arguments("alternative", "https://media.example.test/%ZZ")]
    [Arguments("docs", "https://docs.example.test/has space")]
    [Arguments("documentation", "https://docs.example.test/\n")]
    public async Task EndpointDeprecationUsesCoreTimestampAndUrlSyntax(string name, string value)
    {
        var input = ProducerOptions("SRT");
        input["deprecated"] = new JsonObject { [name] = value };
        var metadata = RegistryJson.Parse(input.ToJsonString());
        await Rejects(metadata, "/deprecated/" + name);
        await RejectsCanonicalMediaMetadata(metadata, "/deprecated/" + name);
    }

    [Test]
    [Arguments("{}")]
    [Arguments("""{"effective":null,"removal":null,"alternative":null,"docs":null,"documentation":null}""")]
    [Arguments("""{"effective":"2026-10-30T20:00:00+02:00","removal":"2026-10-30T23:59:59.123456789Z","alternative":"../replacement","docs":"/docs/deprecation","documentation":"https://docs.example.test/deprecation","vendor-metadata":{"reason":["maintenance",2,false]}}""")]
    public async Task EndpointDeprecationPreservesOptionalValuesExtensionsAndOrderedDates(string declaration)
    {
        var input = ProducerOptions("SRT");
        input["deprecated"] = JsonNode.Parse(declaration);
        var metadata = RegistryJson.Parse(input.ToJsonString());
        await Assert.That(() => RegistryDomainRules.ValidateMediaEndpointMetadata(metadata.RootElement)).ThrowsNothing();
        await Assert.That(() => EndpointDefinition.ValidateAuthored(metadata)).ThrowsNothing();
        foreach (var result in new[] { EndpointDefinition.MaterializeMedia(metadata), EndpointDefinition.Materialize(metadata) })
        {
            await Assert.That(result.Authored.RootElement.GetProperty("deprecated").GetRawText())
                .IsEqualTo(metadata.RootElement.GetProperty("deprecated").GetRawText());
            await Assert.That(result.Resolved.RootElement.GetProperty("deprecated").GetRawText())
                .IsEqualTo(metadata.RootElement.GetProperty("deprecated").GetRawText());
        }
    }

    [Test]
    [Arguments("2030-01-02T00:00:00Z", "2030-01-01T00:00:00Z", false)]
    [Arguments("2030-01-01T02:00:00+02:00", "2030-01-01T00:00:00Z", true)]
    [Arguments("2030-01-01T02:00:00+02:00", "2029-12-31T23:59:59Z", false)]
    [Arguments("2030-01-01T00:00:00.123456788Z", "2030-01-01T00:00:00.123456789Z", true)]
    [Arguments("2030-01-01T00:00:00.123456789Z", "2030-01-01T00:00:00.123456788Z", false)]
    public async Task EndpointDeprecationChecksBothInstantsOnEveryValidationPath(
        string effective, string removal, bool valid)
    {
        var input = ProducerOptions("SRT");
        input["deprecated"] = new JsonObject { ["effective"] = effective, ["removal"] = removal };
        var metadata = RegistryJson.Parse(input.ToJsonString());
        Action[] validations =
        [
            () => EndpointDefinition.ValidateAuthored(metadata),
            () => EndpointDefinition.ValidateMediaAuthored(metadata),
            () => EndpointDefinition.Materialize(metadata),
            () => EndpointDefinition.MaterializeMedia(metadata),
            () => RegistryDomainRules.ValidateEndpointMetadata(metadata.RootElement),
            () => RegistryDomainRules.ValidateMediaEndpointMetadata(metadata.RootElement)
        ];

        foreach (var validate in validations)
        {
            if (valid)
            {
                validate();
                continue;
            }

            var failure = await Assert.That(validate).Throws<RegistryException>()
                ?? throw new InvalidOperationException("The invalid Endpoint deprecation range was accepted.");
            await Assert.That(failure.Diagnostic.Code).IsEqualTo("invalid_attribute");
            await Assert.That(failure.Diagnostic.Path).IsEqualTo("/deprecated/removal");
        }
    }

    private static JsonDocument CanonicalMediaVectors() => ReadCanonicalMediaSource("MediaValidationVectors",
        "F140A1F1F38190ED87E83579E7207A2492DB44CE1B7C9934081E85C25484B260", 2270);

    private static JsonDocument ReadCanonicalMediaSource(string name, string hash, int length)
    {
        using var stream = typeof(MediaEndpointDefinitionTests).Assembly.GetManifestResourceStream(
            "XRegistry.Models.Tests." + name + ".json")
            ?? throw new InvalidDataException("The pinned Media validation source is missing: " + name);
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        var bytes = buffer.ToArray();
        if (bytes.Length != length || Convert.ToHexString(SHA256.HashData(bytes)) != hash)
        {
            throw new InvalidDataException("The pinned Media validation source has changed: " + name);
        }
        return JsonDocument.Parse(bytes);
    }

    private static async Task RejectsCanonicalMediaMetadata(RegistryJson metadata, string path)
    {
        var failure = await Assert.That(() => RegistryDomainRules.ValidateMediaEndpointMetadata(metadata.RootElement))
            .Throws<RegistryException>() ?? throw new InvalidOperationException("The canonical invalid Media metadata was accepted.");
        await Assert.That(failure.Diagnostic.Code).IsEqualTo("invalid_attribute");
        await Assert.That(failure.Diagnostic.Path).IsEqualTo(path);
    }

    [Test]
    [Arguments("SRT", "producer")]
    [Arguments("SRT", "consumer")]
    [Arguments("WebRTC", "producer")]
    [Arguments("WebRTC", "consumer")]
    [Arguments("RTSP/1.0", "producer")]
    [Arguments("RTSP/1.0", "consumer")]
    [Arguments("RTSP/2.0", "consumer")]
    [Arguments("RTP/2", "producer")]
    [Arguments("RTP/2", "consumer")]
    [Arguments("MPEGTS-UDP", "producer")]
    [Arguments("MPEGTS-UDP", "consumer")]
    [Arguments("RTMP/1.0", "producer")]
    [Arguments("RTMP/1.0", "consumer")]
    [Arguments("HLS", "consumer")]
    [Arguments("DASH", "consumer")]
    [Arguments("RIST-Simple/2020", "producer")]
    [Arguments("RIST-Simple/2020", "consumer")]
    [Arguments("RIST-Main/2024", "producer")]
    [Arguments("RIST-Main/2024", "consumer")]
    public async Task MediaMaterializationDefersNativeSetupAndProducerCompatibility(string protocol, string usage)
    {
        var metadata = ValidEndpoint(protocol, usage);
        var expected = "media_session_setup:/protocol" +
            (usage == "producer" ? ",media_input_compatibility:/protocoloptions" : "") +
            (protocol == "RTP/2" && usage == "producer"
                ? ",media_description:/protocoloptions/sessiondescription" : "");

        foreach (var result in new[]
        {
            EndpointDefinition.MaterializeMedia(metadata),
            EndpointDefinition.Materialize(metadata)
        })
        {
            await Assert.That(string.Join(",", result.DeferredChecks.Select(check => check.Code + ":" + check.Path)))
                .IsEqualTo(expected);
            var setup = result.DeferredChecks.Single(check => check.Code == "media_session_setup");
            var whep = protocol == "WebRTC" && usage == "consumer";
            await Assert.That(setup.Message.Contains("WHEP/draft-ietf-wish-whep-03", StringComparison.Ordinal))
                .IsEqualTo(whep);
            if (whep)
            {
                await Assert.That(setup.Message).Contains("expired on 19 February 2026");
            }
            await Assert.That(result.Authored.RootElement.GetRawText()).IsEqualTo(metadata.RootElement.GetRawText());
            await Assert.That(result.Resolved.RootElement.GetRawText()).IsEqualTo(metadata.RootElement.GetRawText());
        }
        if (protocol == "WebRTC" && usage == "consumer")
        {
            var insecure = Endpoint(protocol, usage,
                """{"endpoints":[{"uri":"http://media.example.test/whep"}],"signaling":"WHEP/draft-ietf-wish-whep-03"}""");
            await Rejects(insecure, "/protocoloptions/endpoints/0/uri", "invalid_endpoint_address");
        }
    }

    [Test]
    [Arguments("WebRTC", "producer", "signalingreference")]
    [Arguments("WebRTC", "consumer", "signalingreference")]
    [Arguments("RTP/2", "producer", "sessiondescription")]
    [Arguments("RTP/2", "consumer", "sessiondescription")]
    public async Task ReferencedMediaDescriptionsRemainDeferredAfterSuccessfulTemplateBinding(
        string protocol, string usage, string name)
    {
        var input = JsonNode.Parse(ValidEndpoint(protocol, usage).RootElement.GetRawText())!.AsObject();
        if (protocol == "WebRTC") { input["protocoloptions"]!["signaling"] = "external"; }
        input["protocoloptions"]![name] = "{scheme}://media.example.test/description";
        var metadata = RegistryJson.Parse(input.ToJsonString());

        var result = EndpointDefinition.MaterializeMedia(metadata, RegistryJson.Parse("""{"scheme":"https"}"""));

        await Assert.That(result.DeferredChecks.Count(check => check.Code == "media_description" &&
            check.Path == "/protocoloptions/" + name)).IsEqualTo(1);
        await Assert.That(result.GetProtocolOption(name).GetString())
            .IsEqualTo("https://media.example.test/description");
        await Assert.That(result.Authored.RootElement.GetProperty("protocoloptions")
            .GetProperty(name).GetString()).IsEqualTo("{scheme}://media.example.test/description");
    }

    [Test]
    [Arguments("producer", false)]
    [Arguments("consumer", false)]
    [Arguments("producer", true)]
    [Arguments("consumer", true)]
    public async Task MissingAddressesAndUndeployedFlagsDoNotDischargeMediaRuntimeObligations(string usage, bool absentOptions)
    {
        var metadata = Endpoint("SRT", usage, absentOptions ? "{}" : """{"deployed":false,"endpoints":[]}""");
        if (absentOptions)
        {
            var input = JsonNode.Parse(metadata.RootElement.GetRawText())!.AsObject();
            input.Remove("protocoloptions");
            metadata = RegistryJson.Parse(input.ToJsonString());
        }

        var result = EndpointDefinition.MaterializeMedia(metadata);

        await Assert.That(string.Join(",", result.DeferredChecks.Select(check => check.Code + ":" + check.Path)))
            .IsEqualTo("endpoint_address:/protocoloptions/endpoints,media_session_setup:/protocol" +
                (usage == "producer" ? ",media_input_compatibility:/protocoloptions" : ""));
        await Assert.That(result.IsDeployed).IsEqualTo(absentOptions);
    }

    [Test]
    public async Task SharedHttpSelectorDefersMediaSetupOnlyWhenExplicitlyMaterializedAsMedia()
    {
        var metadata = Endpoint("HTTP", "consumer", """{"endpoints":[{"uri":"https://media.example.test/live"}]}""");
        var messaging = EndpointDefinition.Materialize(metadata);
        var media = EndpointDefinition.MaterializeMedia(metadata);

        await Assert.That(messaging.DeferredChecks).IsEmpty();
        await Assert.That(string.Join(",", media.DeferredChecks.Select(check => check.Code + ":" + check.Path)))
            .IsEqualTo("media_session_setup:/protocol");
        await Assert.That(media.GetProtocolOption("videocodec").ValueKind).IsEqualTo(JsonValueKind.Undefined);
    }

    [Test]
    [Arguments("SRT", "producer")]
    [Arguments("SRT", "consumer")]
    [Arguments("RTP/2", "producer")]
    public async Task MediaRuntimeObligationsRespectExactDeferredCountAndByteBudgets(string protocol, string usage)
    {
        var metadata = ValidEndpoint(protocol, usage);
        var baseline = EndpointDefinition.MaterializeMedia(metadata);
        var count = baseline.DeferredChecks.Count;
        var bytes = baseline.DeferredChecks.Sum(check =>
            System.Text.Encoding.UTF8.GetByteCount(check.Code) +
            System.Text.Encoding.UTF8.GetByteCount(check.Path) +
            System.Text.Encoding.UTF8.GetByteCount(check.Message));
        var exact = new EndpointTemplateOptions { MaxDeferredChecks = count, MaxDeferredBytes = bytes };
        var result = EndpointDefinition.MaterializeMedia(metadata, options: exact);
        await Assert.That(result.DeferredChecks.Count).IsEqualTo(count);

        foreach (var limits in new[]
        {
            exact with { MaxDeferredChecks = count - 1 },
            exact with { MaxDeferredBytes = bytes - 1 }
        })
        {
            var failure = await Assert.That(() => EndpointDefinition.MaterializeMedia(metadata, options: limits))
                .Throws<RegistryException>();
            await Assert.That(failure!.Diagnostic.Code).IsEqualTo("endpoint_deferred_limit");
            await Assert.That(failure.Diagnostic.Path).IsEqualTo(baseline.DeferredChecks[^1].Path);
        }
    }

    private static RegistryJson ValidEndpoint(string protocol, string usage)
    {
        var options = protocol switch
        {
            "SRT" => """{"endpoints":[{"uri":"srt://media.example.test:9000"}]}""",
            "WebRTC" => $$"""{"endpoints":[{"uri":"https://media.example.test/whip"}],"signaling":"{{(usage == "producer" ? "WHIP/RFC9725" : "WHEP/draft-ietf-wish-whep-03")}}"}""",
            "RTSP/1.0" => """{"endpoints":[{"uri":"rtsp://media.example.test/live"}]}""",
            "RTSP/2.0" => """{"endpoints":[{"uri":"rtsp://media.example.test/live"}]}""",
            "RTP/2" => usage == "producer"
                ? """{"endpoints":[{"uri":"udp://media.example.test:5004"}],"sessiondescription":"https://media.example.test/session.sdp"}"""
                : """{"endpoints":[{"uri":"udp://media.example.test:5004"}]}""",
            "MPEGTS-UDP" => """{"endpoints":[{"uri":"udp://media.example.test:5004"}]}""",
            "RTMP/1.0" => """{"endpoints":[{"uri":"rtmp://media.example.test:1935"}],"application":"live","streamname":"camera"}""",
            "HLS" => """{"endpoints":[{"uri":"https://media.example.test/master.m3u8"}]}""",
            "DASH" => """{"endpoints":[{"uri":"https://media.example.test/manifest.mpd"}]}""",
            "RIST-Simple/2020" or "RIST-Main/2024" => """{"endpoints":[{"uri":"rist://media.example.test:9000"}]}""",
            _ => throw new ArgumentOutOfRangeException(nameof(protocol))
        };
        return Endpoint(protocol, usage, options);
    }

    private static RegistryJson Endpoint(string protocol, string usage, string options) =>
        RegistryJson.Parse($$"""{"usage":["{{usage}}"],"protocol":"{{protocol}}","protocoloptions":{{options}}}""");

    private static async Task Rejects(RegistryJson input, string path, string code = "invalid_attribute")
    {
        var exception = await Assert.That(() => EndpointDefinition.MaterializeMedia(input)).Throws<RegistryException>()
            ?? throw new InvalidOperationException("The invalid Media Endpoint was accepted.");
        await Assert.That(exception.Diagnostic.Code).IsEqualTo(code);
        await Assert.That(exception.Diagnostic.Path).IsEqualTo(path);
    }
}
