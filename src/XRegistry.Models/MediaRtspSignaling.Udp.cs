// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Net;
using XRegistry.Http;

namespace XRegistry.Models;

/// <summary>Separate server RTP and RTCP ports selected for unicast RTSP/1.0 playback.</summary>
/// <remarks>Addresses are untrusted transport hints. No hostname resolution or endpoint authorization has occurred.</remarks>
public sealed record MediaRtspLegacyUdpSetup(string SessionId, ushort ServerRtpPort, ushort ServerRtcpPort,
    string? SourceAddress, string? DestinationAddress, TimeSpan SessionTimeout);

/// <summary>One advertised media address and port. A null host means the peer supplied only a port.</summary>
public sealed record MediaRtspUdpAddress(string? Host, ushort Port);

/// <summary>Selected RTSP/2.0 unicast RTP/UDP transport and playback media information.</summary>
/// <remarks>Addresses are untrusted transport hints. No hostname resolution or endpoint authorization has occurred.</remarks>
public sealed record MediaRtspUdpPlaybackSetup(string SessionId, MediaRtspUdpAddress SourceRtp,
    MediaRtspUdpAddress SourceRtcp, MediaRtspUdpAddress DestinationRtp, MediaRtspUdpAddress DestinationRtcp,
    IReadOnlyList<string> AcceptRanges, string MediaProperties, string? MediaRange, TimeSpan SessionTimeout)
{
    /// <summary>Whether RTP and RTCP share the selected source and destination endpoints.</summary>
    public bool RtcpMultiplexed { get; init; }
}

public static partial class MediaRtspSignaling
{
    /// <summary>Prepares RTSP/2.0 SETUP with one UDP port for multiplexed RTP and RTCP.</summary>
    /// <remarks>Use after confirming multiplexing support for the selected media. The caller owns
    /// the receive port and must verify that the media payload types permit demultiplexing.</remarks>
    public static byte[] CreatePlaybackMultiplexedUdpSetupRequest(EndpointDefinition endpoint, Uri trackUri, int cseq,
        ushort port, string? sessionId, Func<Uri, bool> authorizeDestination)
    {
        RequireModernUdpPlayback(endpoint);
        ArgumentOutOfRangeException.ThrowIfZero(port);
        var transport = FormattableString.Invariant(
            $"Transport: RTP/AVP/UDP;unicast;dest_addr=\":{port}\";RTCP-mux\r\nAccept-Ranges: npt\r\n");
        return CreateSessionRequest(endpoint, trackUri, cseq, sessionId, authorizeDestination, "SETUP", transport, producer: false);
    }

    /// <summary>Offers RTCP multiplexing while allowing the peer to select separate UDP ports.</summary>
    /// <remarks>Reserve both ports until the peer selects a transport. If selected, multiplexing
    /// uses <paramref name="rtpPort"/> for both flows.</remarks>
    public static byte[] CreatePlaybackMultiplexedUdpSetupRequest(EndpointDefinition endpoint, Uri trackUri, int cseq,
        ushort rtpPort, ushort rtcpPort, string? sessionId, Func<Uri, bool> authorizeDestination)
    {
        RequireModernUdpPlayback(endpoint);
        ValidateUdpOfferPorts(rtpPort, rtcpPort);
        var transport = FormattableString.Invariant(
            $"Transport: RTP/AVP/UDP;unicast;dest_addr=\":{rtpPort}\"/\":{rtcpPort}\";RTCP-mux\r\nAccept-Ranges: npt\r\n");
        return CreateSessionRequest(endpoint, trackUri, cseq, sessionId, authorizeDestination, "SETUP", transport, producer: false);
    }

    /// <summary>Checks an RTSP/2.0 SETUP response for separate unicast RTP and RTCP flows.</summary>
    /// <remarks>The caller must authorize the source addresses and check the destinations against
    /// its own receive sockets. Port-only addresses are not resolved against the control connection.</remarks>
    public static MediaRtspUdpPlaybackSetup ReadPlaybackUdpSetupDetails(EndpointDefinition endpoint, int cseq,
        ushort offeredRtpPort, ushort offeredRtcpPort, ReadOnlyMemory<byte> response, string? expectedSessionId = null)
    {
        RequireModernUdpPlayback(endpoint);
        ValidateUdpOfferPorts(offeredRtpPort, offeredRtcpPort);
        return ReadModernUdpSetup(cseq, offeredRtpPort, offeredRtcpPort, response, expectedSessionId, allowMultiplexing: false);
    }

    /// <summary>Checks an RTSP/2.0 SETUP response to a single-port RTP and RTCP offer.</summary>
    /// <remarks>Requires explicit confirmation of RTCP multiplexing. Only the first address of each
    /// list is used; the caller must authorize the source and verify the destination socket.</remarks>
    public static MediaRtspUdpPlaybackSetup ReadPlaybackMultiplexedUdpSetupDetails(EndpointDefinition endpoint, int cseq,
        ushort offeredPort, ReadOnlyMemory<byte> response, string? expectedSessionId = null)
    {
        RequireModernUdpPlayback(endpoint);
        ArgumentOutOfRangeException.ThrowIfZero(offeredPort);
        return ReadModernUdpSetup(cseq, offeredPort, null, response, expectedSessionId, allowMultiplexing: true);
    }

    /// <summary>Checks an RTSP/2.0 SETUP response to a two-port offer of RTCP multiplexing.</summary>
    /// <remarks>Without explicit multiplexing confirmation, each destination port must match
    /// the corresponding offered port. The caller authorizes the selected endpoints.</remarks>
    public static MediaRtspUdpPlaybackSetup ReadPlaybackMultiplexedUdpSetupDetails(EndpointDefinition endpoint, int cseq,
        ushort offeredRtpPort, ushort offeredRtcpPort, ReadOnlyMemory<byte> response, string? expectedSessionId = null)
    {
        RequireModernUdpPlayback(endpoint);
        ValidateUdpOfferPorts(offeredRtpPort, offeredRtcpPort);
        return ReadModernUdpSetup(cseq, offeredRtpPort, offeredRtcpPort, response, expectedSessionId, allowMultiplexing: true);
    }

    private static MediaRtspUdpPlaybackSetup ReadModernUdpSetup(int cseq, ushort offeredRtpPort, ushort? offeredRtcpPort,
        ReadOnlyMemory<byte> response, string? expectedSessionId, bool allowMultiplexing)
    {
        var headers = ReadEmptyResponse("RTSP/2.0", cseq, response);
        if (!headers.TryGetValue("Session", out var session) || !headers.TryGetValue("Transport", out var transport))
        {
            throw InvalidModernUdpSelection();
        }
        var (sessionId, timeout) = ReadSession(session);
        var parameters = ReadSelectedTransportParameters(transport);
        if (expectedSessionId is not null && sessionId != expectedSessionId ||
            !parameters[0].Equals("RTP/AVP/UDP", StringComparison.OrdinalIgnoreCase))
        {
            throw InvalidModernUdpSelection();
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string? source = null;
        string? destination = null;
        for (var index = 1; index < parameters.Count; index++)
        {
            var parameter = parameters[index];
            var equals = parameter.IndexOf('=');
            var name = (equals < 0 ? parameter : parameter[..equals].TrimEnd()).ToLowerInvariant();
            if (name.Length == 0 || !name.All(RegistryHeaderEncoding.IsTokenCharacter) || !seen.Add(name))
            {
                throw InvalidModernUdpSelection();
            }
            var value = equals < 0 ? null : parameter[(equals + 1)..].TrimStart();
            switch (name)
            {
                case "unicast" when value is null: break;
                case "src_addr": source = value; break;
                case "dest_addr": destination = value; break;
                case "mode" when string.Equals(value, "\"play\"", StringComparison.OrdinalIgnoreCase): break;
                case "rtcp-mux" when allowMultiplexing && value is null: break;
                case "unicast" or "multicast" or "interleaved" or "rtcp-mux" or "mode" or "port" or "client_port" or
                    "server_port" or "source" or "destination":
                    throw InvalidModernUdpSelection();
            }
        }
        var multiplexed = seen.Contains("rtcp-mux");
        if (!seen.Contains("unicast") || !multiplexed && offeredRtcpPort is null)
        {
            throw InvalidModernUdpSelection();
        }
        var sender = ReadUdpAddresses(source, multiplexed);
        var receiver = ReadUdpAddresses(destination, multiplexed);
        if (receiver.Rtp.Port != offeredRtpPort || !multiplexed && receiver.Rtcp.Port != offeredRtcpPort)
        {
            throw InvalidModernUdpSelection();
        }

        var (ranges, properties, mediaRange) = ReadPlaybackSetupMedia(headers, modern: true);
        return new(sessionId, sender.Rtp, sender.Rtcp, receiver.Rtp, receiver.Rtcp,
            ranges, properties!, mediaRange, timeout)
        { RtcpMultiplexed = multiplexed };
    }

    /// <summary>Checks a PLAY response against the selected RTSP/2.0 UDP session and media properties.</summary>
    /// <remarks>Set <paramref name="dynamicMediaChanged"/> when the caller knows the Dynamic media has
    /// changed. The response must then include the current media ranges.</remarks>
    public static MediaRtspPlaybackResponse ReadUdpPlaybackPlayDetails(EndpointDefinition endpoint, int cseq,
        MediaRtspUdpPlaybackSetup setup, ReadOnlyMemory<byte> response, bool dynamicMediaChanged = false)
    {
        RequireModernUdpPlayback(endpoint);
        ArgumentNullException.ThrowIfNull(setup);
        return ReadPlaybackAcknowledgment(endpoint, cseq, setup.SessionId, response, "PLAY",
            setup.MediaProperties, setup.AcceptRanges, dynamicMediaChanged);
    }

    /// <summary>Checks a PAUSE response against the selected RTSP/2.0 UDP session and media properties.</summary>
    /// <remarks>Set <paramref name="dynamicMediaChanged"/> when the caller knows the Dynamic media has
    /// changed. The response must then include the current media ranges.</remarks>
    public static MediaRtspPlaybackResponse ReadUdpPlaybackPauseDetails(EndpointDefinition endpoint, int cseq,
        MediaRtspUdpPlaybackSetup setup, ReadOnlyMemory<byte> response, bool dynamicMediaChanged = false)
    {
        RequireModernUdpPlayback(endpoint);
        ArgumentNullException.ThrowIfNull(setup);
        return ReadPlaybackAcknowledgment(endpoint, cseq, setup.SessionId, response, "PAUSE",
            setup.MediaProperties, setup.AcceptRanges, dynamicMediaChanged);
    }

    /// <summary>Checks an RTSP/1.0 SETUP response against the offered RTP and RTCP ports.</summary>
    /// <remarks>The caller must authorize the media addresses and verify that the destination matches
    /// its own receive sockets. This method does not open sockets or send packets.</remarks>
    public static MediaRtspLegacyUdpSetup ReadLegacyPlaybackUdpSetupResponse(EndpointDefinition endpoint, int cseq,
        ushort offeredRtpPort, ushort offeredRtcpPort, ReadOnlyMemory<byte> response, string? expectedSessionId = null)
    {
        RequireRequestRole(endpoint, announce: false);
        if (endpoint.Protocol != "RTSP/1.0")
        {
            throw new ArgumentException("Legacy UDP transport selection requires RTSP/1.0.", nameof(endpoint));
        }
        ValidateUdpOfferPorts(offeredRtpPort, offeredRtcpPort);
        var headers = ReadEmptyResponse("RTSP/1.0", cseq, response);
        if (!headers.TryGetValue("Session", out var session) || !headers.TryGetValue("Transport", out var transport))
        {
            throw InvalidUdpSelection();
        }
        var (sessionId, timeout) = ReadSession(session);
        var parameters = ReadSelectedTransportParameters(transport);
        if (expectedSessionId is not null && sessionId != expectedSessionId ||
            !(parameters[0].Equals("RTP/AVP", StringComparison.OrdinalIgnoreCase) ||
                parameters[0].Equals("RTP/AVP/UDP", StringComparison.OrdinalIgnoreCase)))
        {
            throw InvalidUdpSelection();
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string? source = null;
        string? destination = null;
        (ushort Rtp, ushort Rtcp)? client = null;
        (ushort Rtp, ushort Rtcp)? server = null;
        for (var index = 1; index < parameters.Count; index++)
        {
            var parameter = parameters[index];
            var equals = parameter.IndexOf('=');
            var name = (equals < 0 ? parameter : parameter[..equals].TrimEnd()).ToLowerInvariant();
            if (name.Length == 0 || !seen.Add(name)) { throw InvalidUdpSelection(); }
            var value = equals < 0 ? null : parameter[(equals + 1)..].TrimStart();
            switch (name)
            {
                case "unicast" when value is null: break;
                case "client_port": client = ReadUdpPortPair(value); break;
                case "server_port": server = ReadUdpPortPair(value); break;
                case "source": source = ReadAddress(value); break;
                case "destination": destination = ReadAddress(value); break;
                case "mode" when string.Equals(value, "play", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(value, "\"play\"", StringComparison.OrdinalIgnoreCase):
                    break;
                case "unicast" or "multicast" or "interleaved" or "rtcp-mux" or "mode" or "port" or "dest_addr" or "src_addr":
                    throw InvalidUdpSelection();
            }
        }

        if (!seen.Contains("unicast") || client != (offeredRtpPort, offeredRtcpPort) || server is not { } ports)
        {
            throw InvalidUdpSelection();
        }
        return new(sessionId, ports.Rtp, ports.Rtcp, source, destination, timeout);

        static string ReadAddress(string? address) =>
            address is not null && !address.Contains('%') && Uri.CheckHostName(address) != UriHostNameType.Unknown
                ? address : throw InvalidUdpSelection();
    }

    private static void ValidateUdpOfferPorts(ushort rtpPort, ushort rtcpPort)
    {
        ArgumentOutOfRangeException.ThrowIfZero(rtpPort);
        ArgumentOutOfRangeException.ThrowIfZero(rtcpPort);
        if (rtpPort == rtcpPort) { throw new ArgumentException("RTP and RTCP must use distinct ports.", nameof(rtcpPort)); }
    }

    private static void RequireModernUdpPlayback(EndpointDefinition endpoint)
    {
        RequireRequestRole(endpoint, announce: false);
        if (endpoint.Protocol != "RTSP/2.0")
        {
            throw new ArgumentException("This UDP playback helper requires RTSP/2.0.", nameof(endpoint));
        }
    }

    private static (MediaRtspUdpAddress Rtp, MediaRtspUdpAddress Rtcp) ReadUdpAddresses(string? value, bool multiplexed)
    {
        var addresses = value?.Split('/', StringSplitOptions.TrimEntries);
        if (addresses is null || addresses.Length is < 1 or > 2 || !multiplexed && addresses.Length != 2)
        {
            throw InvalidModernUdpSelection();
        }
        var rtp = ReadAddress(addresses[0].AsSpan());
        var rtcp = addresses.Length == 2 ? ReadAddress(addresses[1].AsSpan()) : rtp;
        if (multiplexed) { return (rtp, rtp); }
        if (rtp.Port == rtcp.Port && (rtp.Host is null || rtcp.Host is null || SameHost(rtp.Host, rtcp.Host)))
        {
            throw InvalidModernUdpSelection();
        }
        return (rtp, rtcp);

        static bool SameHost(string first, string second) =>
            string.Equals(first, second, StringComparison.OrdinalIgnoreCase) ||
            IPAddress.TryParse(first, out var left) && IPAddress.TryParse(second, out var right) && left.Equals(right);

        static MediaRtspUdpAddress ReadAddress(ReadOnlySpan<char> field)
        {
            if (field.Length < 4 || field[0] != '"' || field[^1] != '"') { throw InvalidModernUdpSelection(); }
            field = field[1..^1];
            var colon = field.LastIndexOf(':');
            if (colon < 0 || !ushort.TryParse(field[(colon + 1)..], NumberStyles.None, CultureInfo.InvariantCulture,
                out var port) || port == 0)
            {
                throw InvalidModernUdpSelection();
            }
            var host = field[..colon];
            if (host.IsEmpty) { return new(null, port); }
            var address = host.ToString();
            var kind = Uri.CheckHostName(address);
            if (host.Contains('%') || (host[0] == '['
                ? host[^1] != ']' || kind != UriHostNameType.IPv6
                : host.Contains(':') || kind is not (UriHostNameType.Dns or UriHostNameType.IPv4)))
            {
                throw InvalidModernUdpSelection();
            }
            return new(address, port);
        }
    }

    private static (ushort Rtp, ushort Rtcp) ReadUdpPortPair(string? value)
    {
        if (value?.Split('-') is not [var first, var second] ||
            !ushort.TryParse(first, NumberStyles.None, CultureInfo.InvariantCulture, out var rtp) || rtp == 0 ||
            !ushort.TryParse(second, NumberStyles.None, CultureInfo.InvariantCulture, out var rtcp) || rtcp == 0 ||
            rtp == rtcp)
        {
            throw InvalidUdpSelection();
        }
        return (rtp, rtcp);
    }

    private static InvalidDataException InvalidUdpSelection() =>
        new("The RTSP/1.0 SETUP response did not confirm the offered unicast RTP and RTCP UDP ports and selected session.");

    private static InvalidDataException InvalidModernUdpSelection() =>
        new("The RTSP/2.0 SETUP response did not confirm the offered unicast RTP and RTCP UDP ports and selected session.");
}
