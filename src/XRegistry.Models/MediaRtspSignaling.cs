// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using XRegistry.Http;

namespace XRegistry.Models;

/// <summary>Selected RTSP playback transport and the peer's advertised range and media information.</summary>
public sealed record MediaRtspPlaybackSetup(string SessionId, byte RtpChannel, byte RtcpChannel,
    IReadOnlyList<string> AcceptRanges, string? MediaProperties, string? MediaRange)
{
    /// <summary>Gets the server's advertised inactivity timeout, or the protocol default of 60 seconds.</summary>
    public TimeSpan SessionTimeout { get; internal init; } = TimeSpan.FromSeconds(60);
}

/// <summary>Range and synchronization headers from an acknowledged RTSP playback operation.</summary>
public sealed record MediaRtspPlaybackResponse(string? Range, string? MediaProperties, string? MediaRange, string? RtpInfo)
{
    /// <summary>Gets the actual RTSP/2.0 playback scale as authored, if the peer supplied it.</summary>
    public string? Scale { get; internal init; }

    /// <summary>Gets the known RTSP/2.0 seek policy applied by the peer, if any.</summary>
    public string? SeekStyle { get; internal init; }

    internal bool DisallowsRangedResume { get; init; }
    internal (string SessionId, string Range)? CheckedPause { get; init; }
}

/// <summary>Initial packet coordinates for one RTSP/1.0 playback track.</summary>
public sealed record MediaRtspTrackStart(Uri TrackUri, ushort? SequenceNumber, uint? RtpTimestamp);

/// <summary>Prepares native RTSP discovery and publishing requests without opening a connection.</summary>
public static partial class MediaRtspSignaling
{
    private const int MaxResponseHeaderBytes = 16_384;

    /// <summary>Prepares a DESCRIBE request for the selected RTSP consumer address.</summary>
    /// <remarks>The caller owns the connection, authentication, and sequence state.</remarks>
    public static byte[] CreateDescribeRequest(EndpointDefinition endpoint, int addressIndex, int cseq,
        Func<Uri, bool> authorizeDestination) =>
        CreateRequest(endpoint, addressIndex, cseq, authorizeDestination, "DESCRIBE", default);

    /// <summary>Prepares an RTSP/1.0 ANNOUNCE request with the exact caller-generated SDP bytes.</summary>
    /// <remarks>The caller owns SDP agreement, authenticated connection setup, and subsequent SETUP and RECORD.</remarks>
    public static byte[] CreateAnnounceRequest(EndpointDefinition endpoint, int addressIndex, int cseq,
        ReadOnlyMemory<byte> sdp, Func<Uri, bool> authorizeDestination)
    {
        if (sdp.IsEmpty) { throw new ArgumentException("ANNOUNCE requires an SDP body.", nameof(sdp)); }
        ArgumentOutOfRangeException.ThrowIfGreaterThan(sdp.Length, MediaRtpSessionDescription.MaximumDescriptionLength, nameof(sdp));
        return CreateRequest(endpoint, addressIndex, cseq, authorizeDestination, "ANNOUNCE", sdp);
    }

    /// <summary>Reads the exact SDP bytes and control URI base from one complete RTSP DESCRIBE response.</summary>
    /// <remarks>The transport supplies a single bounded message from the authorized connection.
    /// No redirect or subsequent control URI is authorized or followed by this method.</remarks>
    public static (Uri ContentBase, ReadOnlyMemory<byte> Sdp) ReadDescribeResponse(EndpointDefinition endpoint,
        int addressIndex, int cseq, ReadOnlyMemory<byte> response)
    {
        var (requestUri, _) = RequireRequestTarget(endpoint, addressIndex, cseq, announce: false);
        var headers = ReadSuccessHeaders(endpoint.Protocol == "RTSP/2.0" ? "RTSP/2.0" : "RTSP/1.0", cseq, response, out var sdp);
        if (!headers.TryGetValue("Content-Length", out var value) ||
            !int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var length) ||
            length != sdp.Length || length is <= 0 or > MediaRtpSessionDescription.MaximumDescriptionLength ||
            !headers.TryGetValue("Content-Type", out value) ||
            !MediaWhipSignaling.IsSdpMediaType(value, MediaWhipSignaling.SdpMediaType) ||
            headers.ContainsKey("Content-Encoding"))
        {
            throw new InvalidDataException("The DESCRIBE response must contain one complete, unencoded application/sdp body.");
        }
        if (headers.TryGetValue("Content-Base", out value))
        {
            requestUri = RequireRtspUri(value);
        }
        else if (headers.TryGetValue("Content-Location", out value))
        {
            if (value.Length == 0 || !UriSyntax.IsReference(value, out var absolute))
            {
                throw new InvalidDataException("The RTSP Content-Location is not a valid URI reference.");
            }
            if (absolute) { requestUri = RequireRtspUri(value); }
            else if (endpoint.Protocol == "RTSP/2.0")
            {
                requestUri = ResolveControlUri(requestUri, value, allowWildcard: false);
            }
        }
        return (requestUri, sdp.ToArray());
    }

    /// <summary>Prepares RTSP/1.0 SETUP for one producer track using interleaved RTP/AVP over TCP.</summary>
    /// <remarks>The caller owns the connection, channel allocation, session and destination policy.</remarks>
    public static byte[] CreatePublisherInterleavedSetupRequest(EndpointDefinition endpoint, Uri trackUri, int cseq,
        byte rtpChannel, byte rtcpChannel, string? sessionId, Func<Uri, bool> authorizeDestination)
    {
        if (rtpChannel == rtcpChannel) { throw new ArgumentException("RTP and RTCP must use distinct channels.", nameof(rtcpChannel)); }
        var transport = FormattableString.Invariant($"Transport: RTP/AVP/TCP;unicast;interleaved={rtpChannel}-{rtcpChannel};mode=record\r\n");
        return CreateSessionRequest(endpoint, trackUri, cseq, sessionId, authorizeDestination, "SETUP", transport, producer: true);
    }

    /// <summary>Prepares SETUP for one consumer track using interleaved RTP/AVP over TCP.</summary>
    /// <remarks>RTSP/2.0 advertises normal play time. The caller must handle the peer's advertised range and media properties.</remarks>
    public static byte[] CreatePlaybackInterleavedSetupRequest(EndpointDefinition endpoint, Uri trackUri, int cseq,
        byte rtpChannel, byte rtcpChannel, string? sessionId, Func<Uri, bool> authorizeDestination)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        if (rtpChannel == rtcpChannel) { throw new ArgumentException("RTP and RTCP must use distinct channels.", nameof(rtcpChannel)); }
        var modern = endpoint.Protocol == "RTSP/2.0";
        if (modern && rtcpChannel < rtpChannel)
        {
            throw new ArgumentException("The RTSP/2.0 RTCP channel must be higher than the RTP channel.", nameof(rtcpChannel));
        }
        var transport = FormattableString.Invariant($"Transport: RTP/AVP/TCP;unicast;interleaved={rtpChannel}-{rtcpChannel}\r\n");
        if (modern) { transport += "Accept-Ranges: npt\r\n"; }
        return CreateSessionRequest(endpoint, trackUri, cseq, sessionId, authorizeDestination, "SETUP", transport, producer: false);
    }

    /// <summary>Prepares unicast playback SETUP for separate RTP and RTCP UDP ports.</summary>
    /// <remarks>The caller owns the receive ports and validates the server's transport selection before
    /// using it. The offer does not specify another host, negotiate multiplexing or open sockets.</remarks>
    public static byte[] CreatePlaybackUdpSetupRequest(EndpointDefinition endpoint, Uri trackUri, int cseq,
        ushort rtpPort, ushort rtcpPort, string? sessionId, Func<Uri, bool> authorizeDestination)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        ValidateUdpOfferPorts(rtpPort, rtcpPort);
        var transport = endpoint.Protocol == "RTSP/2.0"
            ? FormattableString.Invariant($"Transport: RTP/AVP/UDP;unicast;dest_addr=\":{rtpPort}\"/\":{rtcpPort}\"\r\nAccept-Ranges: npt\r\n")
            : FormattableString.Invariant($"Transport: RTP/AVP;unicast;client_port={rtpPort}-{rtcpPort}\r\n");
        return CreateSessionRequest(endpoint, trackUri, cseq, sessionId, authorizeDestination, "SETUP", transport, producer: false);
    }

    /// <summary>Reads the session identifier and channels selected by an RTSP/1.0 interleaved SETUP response.</summary>
    /// <remarks>Only the RTP/AVP/TCP unicast transport is supported. The caller must check channel
    /// allocation across tracks and keep the returned session on the authorized connection.</remarks>
    public static (string SessionId, byte RtpChannel, byte RtcpChannel) ReadPublisherInterleavedSetupResponse(
        int cseq, ReadOnlyMemory<byte> response, string? expectedSessionId = null)
    {
        var (session, rtp, rtcp, _) = ReadInterleavedSetupResponse(
            ReadEmptyResponse("RTSP/1.0", cseq, response), "record", expectedSessionId, modern: false);
        return (session, rtp, rtcp);
    }

    /// <summary>Reads the session and selected channels from a consumer SETUP response.</summary>
    /// <remarks>Use <see cref="ReadPlaybackInterleavedSetupDetails"/> to retain RTSP/2.0 media properties and range information.</remarks>
    public static (string SessionId, byte RtpChannel, byte RtcpChannel) ReadPlaybackInterleavedSetupResponse(
        EndpointDefinition endpoint, int cseq, ReadOnlyMemory<byte> response, string? expectedSessionId = null)
    {
        var result = ReadPlaybackInterleavedSetupDetails(endpoint, cseq, response, expectedSessionId);
        return (result.SessionId, result.RtpChannel, result.RtcpChannel);
    }

    /// <summary>Reads playback SETUP transport, supported range units and authored media headers.</summary>
    /// <remarks>RTSP/2.0 requires normal play time for this playback profile. Media properties and
    /// range values are retained for the caller; this method does not choose a seek position.</remarks>
    public static MediaRtspPlaybackSetup ReadPlaybackInterleavedSetupDetails(EndpointDefinition endpoint, int cseq,
        ReadOnlyMemory<byte> response, string? expectedSessionId = null)
    {
        RequireRequestRole(endpoint, announce: false);
        var modern = endpoint.Protocol == "RTSP/2.0";
        var headers = ReadEmptyResponse(modern ? "RTSP/2.0" : "RTSP/1.0", cseq, response);
        var (session, rtp, rtcp, timeout) = ReadInterleavedSetupResponse(headers, "play", expectedSessionId, modern);
        var (ranges, properties, mediaRange) = ReadPlaybackSetupMedia(headers, modern);
        return new(session, rtp, rtcp, ranges, properties, mediaRange)
        {
            SessionTimeout = timeout
        };
    }

    private static (IReadOnlyList<string> Ranges, string? Properties, string? MediaRange) ReadPlaybackSetupMedia(
        Dictionary<string, string> headers, bool modern)
    {
        var ranges = headers.TryGetValue("Accept-Ranges", out var rangeUnits)
            ? rangeUnits.Split(',', StringSplitOptions.TrimEntries) : [];
        headers.TryGetValue("Media-Properties", out var properties);
        headers.TryGetValue("Media-Range", out var mediaRange);
        if (modern)
        {
            if (ranges.Any(static unit => unit.Length == 0 || !unit.All(RegistryHeaderEncoding.IsTokenCharacter)) ||
                !ranges.Contains("npt", StringComparer.OrdinalIgnoreCase) || properties is null)
            {
                throw new InvalidDataException("RTSP/2.0 SETUP requires Accept-Ranges with npt and Media-Properties.");
            }
            ValidatePlaybackMediaRange(mediaRange, ReadPlaybackProperties(properties).TimeProgressing, ranges, "SETUP");
        }
        return (Array.AsReadOnly(ranges), properties, mediaRange);
    }

    private static (string SessionId, byte RtpChannel, byte RtcpChannel, TimeSpan Timeout) ReadInterleavedSetupResponse(
        Dictionary<string, string> headers, string expectedMode, string? expectedSessionId, bool modern)
    {
        if (!headers.TryGetValue("Session", out var session) || !headers.TryGetValue("Transport", out var transport))
        {
            throw new InvalidDataException("The RTSP SETUP response requires Session and Transport headers.");
        }

        var (sessionId, timeout) = ReadSession(session);
        if (expectedSessionId is not null && sessionId != expectedSessionId)
        {
            throw new InvalidDataException("The RTSP SETUP response did not identify the expected session.");
        }
        var parameters = ReadSelectedTransportParameters(transport);
        if (!parameters[0].Equals("RTP/AVP/TCP", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("The RTSP SETUP response did not select interleaved unicast RTP/AVP over TCP.");
        }
        string? channels = null;
        var hasMode = false;
        for (var index = 1; index < parameters.Count; index++)
        {
            var parameter = parameters[index];
            var equals = parameter.IndexOf('=');
            var name = equals < 0 ? parameter : parameter[..equals].TrimEnd(' ', '\t');
            var value = equals < 0 ? null : parameter[(equals + 1)..].TrimStart(' ', '\t');
            if (name.Equals("interleaved", StringComparison.OrdinalIgnoreCase))
            {
                if (channels is not null || value is null)
                {
                    throw new InvalidDataException("The RTSP SETUP response has a missing or repeated channel assignment.");
                }
                channels = value;
            }
            else if (name.Equals("mode", StringComparison.OrdinalIgnoreCase))
            {
                if (hasMode || !string.Equals(value, expectedMode, StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(value, "\"" + expectedMode + "\"", StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException("The RTSP SETUP response must not select a different or repeated mode.");
                }
                hasMode = true;
            }
            else if (name.Equals("multicast", StringComparison.OrdinalIgnoreCase) ||
                value is not null && name.Equals("unicast", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("The RTSP SETUP response did not select interleaved unicast RTP/AVP over TCP.");
            }
            else if (modern && (name.Equals("src_addr", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("dest_addr", StringComparison.OrdinalIgnoreCase)))
            {
                throw new InvalidDataException("RTSP/2.0 interleaved transport must not advertise separate media addresses.");
            }
            else if (name.Equals("rtcp-mux", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("The RTSP SETUP response selected RTCP multiplexing without an offer.");
            }
        }
        if (channels?.Split('-', StringSplitOptions.TrimEntries) is not [var rtp, var rtcp] ||
            !byte.TryParse(rtp, NumberStyles.None, CultureInfo.InvariantCulture, out var rtpChannel) ||
            !byte.TryParse(rtcp, NumberStyles.None, CultureInfo.InvariantCulture, out var rtcpChannel) ||
            rtpChannel == rtcpChannel)
        {
            throw new InvalidDataException("The RTSP SETUP response requires distinct RTP and RTCP channels.");
        }
        if (modern && rtcpChannel < rtpChannel)
        {
            throw new InvalidDataException("The RTSP/2.0 RTCP channel must be higher than the RTP channel.");
        }
        return (sessionId, rtpChannel, rtcpChannel, timeout);
    }

    private static List<string> ReadSelectedTransportParameters(string transport)
    {
        var parts = new List<string>();
        var quoted = false;
        var start = 0;
        for (var index = 0; index < transport.Length; index++)
        {
            var character = transport[index];
            if (quoted && character == '\\') { index++; continue; }
            if (character == '"') { quoted = !quoted; }
            if (quoted) { continue; }
            if (character == ',')
            {
                throw new InvalidDataException("The RTSP SETUP response must select a single transport.");
            }
            if (character != ';') { continue; }
            parts.Add(transport[start..index].Trim(' ', '\t'));
            start = index + 1;
        }
        if (quoted) { throw new InvalidDataException("The RTSP Transport header has an unterminated quoted value."); }
        parts.Add(transport[start..].Trim(' ', '\t'));
        return parts;
    }

    private static (bool TimeProgressing, bool LiveWithoutRetention, bool RandomAccess, bool DisallowsRangedResume)
        ReadPlaybackProperties(string properties)
    {
        if (properties.Length == 0) { return default; }
        var quoted = false;
        var escaped = false;
        var progressing = false;
        var randomAccess = false;
        var noSeeking = false;
        var beginningOnly = false;
        var zeroRetention = false;
        var start = 0;
        for (var index = 0; index < properties.Length; index++)
        {
            var value = properties[index];
            if (escaped) { escaped = false; continue; }
            if (quoted && value == '\\') { escaped = true; continue; }
            if (value == '"') { quoted = !quoted; }
            if (quoted || value != ',') { continue; }
            ReadProperty(properties.AsSpan(start, index - start).Trim());
            start = index + 1;
        }
        if (quoted) { throw new InvalidDataException("The RTSP Media-Properties header has an unterminated quoted value."); }
        ReadProperty(properties.AsSpan(start).Trim());
        return (progressing, progressing && noSeeking && zeroRetention, randomAccess,
            noSeeking || beginningOnly || progressing && zeroRetention);

        void ReadProperty(ReadOnlySpan<char> property)
        {
            var equals = property.IndexOf('=');
            var name = equals < 0 ? property : property[..equals].TrimEnd();
            var value = equals < 0 ? default : property[(equals + 1)..].TrimStart();
            var timeProgressing = name.Equals("Time-Progressing", StringComparison.OrdinalIgnoreCase);
            var forbidsSeeking = name.Equals("No-Seeking", StringComparison.OrdinalIgnoreCase);
            var beginningOnlySeeking = name.Equals("Beginning-Only", StringComparison.OrdinalIgnoreCase);
            var supportsRandomAccess = name.Equals("Random-Access", StringComparison.OrdinalIgnoreCase);
            var retentionDuration = name.Equals("Time-Duration", StringComparison.OrdinalIgnoreCase);
            var valid = IsRtspToken(name) && (name switch
            {
                _ when timeProgressing || forbidsSeeking || beginningOnlySeeking ||
                    name.Equals("Immutable", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("Dynamic", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("Unlimited", StringComparison.OrdinalIgnoreCase) => equals < 0,
                _ when supportsRandomAccess =>
                    equals < 0 || IsUnsignedRtspDecimal(value),
                _ when retentionDuration => IsUnsignedRtspDecimal(value),
                _ when name.Equals("Time-Limited", StringComparison.OrdinalIgnoreCase) => IsUtcCoordinate(value),
                _ when name.Equals("Scales", StringComparison.OrdinalIgnoreCase) => ArePlaybackScales(value),
                _ => equals < 0 || IsMediaPropertyExtensionValue(value)
            });
            if (!valid)
            {
                throw new InvalidDataException($"The RTSP Media-Properties {name} property has an invalid value.");
            }
            progressing |= timeProgressing;
            randomAccess |= supportsRandomAccess;
            noSeeking |= forbidsSeeking;
            beginningOnly |= beginningOnlySeeking;
            if (retentionDuration) { zeroRetention = !value.ContainsAnyInRange('1', '9'); }
        }

        static bool IsMediaPropertyExtensionValue(ReadOnlySpan<char> value)
        {
            if (value.IsEmpty) { return false; }
            if (value[0] != '"')
            {
                foreach (var character in value)
                {
                    if (!IsRtspUnreserved(character)) { return false; }
                }
                return true;
            }
            for (var index = 1; index < value.Length; index++)
            {
                var character = value[index];
                if (character == '"') { return index == value.Length - 1; }
                if (character == '\\')
                {
                    if (++index == value.Length || value[index] is not ('\\' or '"')) { return false; }
                }
                else if (character is < ' ' or '\x7f') { return false; }
            }
            return false;
        }

        static bool ArePlaybackScales(ReadOnlySpan<char> scales)
        {
            if (scales.Length < 3 || scales[0] != '"' || scales[^1] != '"') { return false; }
            scales = scales[1..^1];
            while (true)
            {
                var comma = scales.IndexOf(',');
                var entry = comma < 0 ? scales.Trim() : scales[..comma].Trim();
                var colon = entry.IndexOf(':');
                if (colon < 0 ? !IsScale(entry) : !IsScale(entry[..colon].TrimEnd()) || !IsScale(entry[(colon + 1)..].TrimStart()))
                {
                    return false;
                }
                if (comma < 0) { return true; }
                scales = scales[(comma + 1)..];
            }
        }
    }

    private static bool IsScale(ReadOnlySpan<char> value)
    {
        if (!value.IsEmpty && value[0] == '-') { value = value[1..]; }
        return IsUnsignedRtspDecimal(value) && value.ContainsAnyInRange('1', '9');
    }

    private static bool IsUnsignedRtspDecimal(ReadOnlySpan<char> value)
    {
        var dot = value.IndexOf('.');
        return dot < 0 ? AreDigits(value, 12) : AreDigits(value[..dot], 12) && AreDigits(value[(dot + 1)..], 9);
    }

    /// <summary>Prepares RTSP/1.0 RECORD for the caller's established producer session.</summary>
    public static byte[] CreatePublisherRecordRequest(EndpointDefinition endpoint, Uri controlUri, int cseq,
        string sessionId, Func<Uri, bool> authorizeDestination)
    {
        ArgumentNullException.ThrowIfNull(sessionId);
        return CreateSessionRequest(endpoint, controlUri, cseq, sessionId, authorizeDestination, "RECORD", "", producer: true);
    }

    /// <summary>Prepares PLAY at the current position of an established consumer session.</summary>
    public static byte[] CreatePlaybackPlayRequest(EndpointDefinition endpoint, Uri controlUri, int cseq,
        string sessionId, Func<Uri, bool> authorizeDestination)
    {
        ArgumentNullException.ThrowIfNull(sessionId);
        return CreateSessionRequest(endpoint, controlUri, cseq, sessionId, authorizeDestination, "PLAY", "", producer: false);
    }

    /// <summary>Prepares PLAY with a caller-selected normal play time range.</summary>
    /// <remarks>The caller must select a range the peer supports. This does not choose a seek position.</remarks>
    public static byte[] CreatePlaybackPlayRequest(EndpointDefinition endpoint, Uri controlUri, int cseq,
        string sessionId, string normalPlayTimeRange, Func<Uri, bool> authorizeDestination) =>
        CreateRangedPlayRequest(endpoint, controlUri, cseq, sessionId, normalPlayTimeRange, null, authorizeDestination);

    /// <summary>Prepares RTSP/2.0 PLAY with a caller-selected normal play time range and viewing rate.</summary>
    /// <remarks>The caller determines whether the peer supports scaling. Reverse playback requires two decreasing numeric bounds.</remarks>
    public static byte[] CreatePlaybackPlayRequest(EndpointDefinition endpoint, Uri controlUri, int cseq,
        string sessionId, string normalPlayTimeRange, string scale, Func<Uri, bool> authorizeDestination)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        ArgumentNullException.ThrowIfNull(scale);
        if (endpoint.Protocol != "RTSP/2.0")
        {
            throw new ArgumentException("Scaled PLAY requires RTSP/2.0.", nameof(endpoint));
        }
        if (!IsScale(scale)) { throw new ArgumentException("PLAY requires a valid nonzero scale.", nameof(scale)); }
        return CreateRangedPlayRequest(endpoint, controlUri, cseq, sessionId, normalPlayTimeRange, scale, authorizeDestination);
    }

    /// <summary>Resumes a seekable RTSP/2.0 range from the pause point using Seek-Style: Next.</summary>
    /// <remarks>Use the checked PAUSE details for the same session. For time-progressing media without
    /// retention, use a ranged PLAY request with npt=now- instead.</remarks>
    public static byte[] CreatePlaybackResumeRequest(EndpointDefinition endpoint, Uri controlUri, int cseq,
        string sessionId, MediaRtspPlaybackResponse pause, Func<Uri, bool> authorizeDestination)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        ArgumentNullException.ThrowIfNull(sessionId);
        ArgumentNullException.ThrowIfNull(pause);
        if (endpoint.Protocol != "RTSP/2.0")
        {
            throw new ArgumentException("Resuming a range with Seek-Style requires RTSP/2.0.", nameof(endpoint));
        }
        if (pause.CheckedPause is not { } checkedPause ||
            checkedPause.SessionId != sessionId || checkedPause.Range != pause.Range)
        {
            throw new ArgumentException("Ranged resume requires an unchanged PAUSE acknowledgment for the selected session.", nameof(pause));
        }
        if (pause.Range is not { Length: <= 128 } range || !IsNormalPlayTimeRange(range) ||
            ReadNumericNptBounds(range).Start is null)
        {
            throw new ArgumentException("The PAUSE details must include an explicit numeric NPT pause point.", nameof(pause));
        }
        if (pause.DisallowsRangedResume)
        {
            throw new ArgumentException("The selected media properties do not allow resuming a range with Seek-Style: Next.", nameof(pause));
        }
        return CreateRangedPlayRequest(endpoint, controlUri, cseq, sessionId, range, pause.Scale,
            authorizeDestination, resume: true);
    }

    private static byte[] CreateRangedPlayRequest(EndpointDefinition endpoint, Uri controlUri, int cseq,
        string sessionId, string normalPlayTimeRange, string? scale, Func<Uri, bool> authorizeDestination, bool resume = false)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        ArgumentNullException.ThrowIfNull(sessionId);
        ArgumentNullException.ThrowIfNull(normalPlayTimeRange);
        if (normalPlayTimeRange.Length > 128 ||
            normalPlayTimeRange.Any(static value => value is < ' ' or > '~') || !IsNormalPlayTimeRange(normalPlayTimeRange))
        {
            throw new ArgumentException("PLAY requires a valid normal play time range.", nameof(normalPlayTimeRange));
        }
        if (endpoint.Protocol == "RTSP/2.0")
        {
            var (start, end) = ReadNumericNptBounds(normalPlayTimeRange);
            if (scale?.StartsWith('-') == true ? start is null || end is null || end >= start : end < start)
            {
                throw new ArgumentException("The PLAY request Range direction does not agree with Scale.", nameof(normalPlayTimeRange));
            }
        }
        return CreateSessionRequest(endpoint, controlUri, cseq, sessionId, authorizeDestination, "PLAY",
            $"Range: {normalPlayTimeRange}\r\n" + (scale is null ? "" : $"Scale: {scale}\r\n") +
            (resume ? "Seek-Style: Next\r\n" : ""), producer: false);
    }

    /// <summary>Prepares PAUSE for an existing consumer session.</summary>
    public static byte[] CreatePlaybackPauseRequest(EndpointDefinition endpoint, Uri controlUri, int cseq,
        string sessionId, Func<Uri, bool> authorizeDestination)
    {
        ArgumentNullException.ThrowIfNull(sessionId);
        return CreateSessionRequest(endpoint, controlUri, cseq, sessionId, authorizeDestination, "PAUSE", "", producer: false);
    }

    /// <summary>Checks a PLAY acknowledgment and returns its authored Range value, if present.</summary>
    /// <remarks>RTSP/2.0 requires the selected session and a normal play time range for this
    /// playback profile. This does not schedule, seek, or interpret RTP-Info.</remarks>
    public static string? ReadPlaybackPlayResponse(EndpointDefinition endpoint, int cseq,
        string sessionId, ReadOnlyMemory<byte> response) =>
        ReadPlaybackPlayDetails(endpoint, cseq, sessionId, response).Range;

    /// <summary>Checks PLAY and retains the peer's range, media properties, and RTP synchronization headers.</summary>
    /// <remarks>Values are retained after header unfolding, not interpreted as timing information or authorized destinations.</remarks>
    public static MediaRtspPlaybackResponse ReadPlaybackPlayDetails(EndpointDefinition endpoint, int cseq,
        string sessionId, ReadOnlyMemory<byte> response) =>
        ReadPlaybackAcknowledgment(endpoint, cseq, sessionId, response, "PLAY");

    /// <summary>Reads RTP-Info track coordinates from a checked RTSP/1.0 PLAY response.</summary>
    /// <remarks>An absent header supplies no coordinates. This does not open track URLs or synchronize streams.</remarks>
    public static IReadOnlyList<MediaRtspTrackStart> ReadLegacyPlaybackTrackStarts(EndpointDefinition endpoint,
        int cseq, string sessionId, ReadOnlyMemory<byte> response)
    {
        RequireRequestRole(endpoint, announce: false);
        if (endpoint.Protocol != "RTSP/1.0")
        {
            throw new ArgumentException("Legacy RTP-Info track coordinates require RTSP/1.0.", nameof(endpoint));
        }
        var details = ReadPlaybackPlayDetails(endpoint, cseq, sessionId, response);
        if (details.RtpInfo is not { } information) { return []; }

        var result = new List<MediaRtspTrackStart>();
        var tracks = new HashSet<Uri>(DocumentUriReference.DocumentIdentityComparer);
        foreach (var stream in information.Split(',', StringSplitOptions.TrimEntries))
        {
            if (!stream.StartsWith("url=", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("An RTSP/1.0 RTP-Info entry must start with its track URL.");
            }
            var target = stream.AsSpan(4);
            ushort? sequence = null;
            uint? timestamp = null;
            for (var separator = target.LastIndexOf(';'); separator >= 0; separator = target.LastIndexOf(';'))
            {
                var parameter = target[(separator + 1)..].Trim();
                if (parameter.StartsWith("seq=", StringComparison.OrdinalIgnoreCase))
                {
                    if (sequence is not null || !ushort.TryParse(parameter[4..], NumberStyles.None,
                        CultureInfo.InvariantCulture, out var value))
                    {
                        throw new InvalidDataException("An RTP-Info sequence must be a single unsigned 16-bit value.");
                    }
                    sequence = value;
                }
                else if (parameter.StartsWith("rtptime=", StringComparison.OrdinalIgnoreCase))
                {
                    if (timestamp is not null || !uint.TryParse(parameter[8..], NumberStyles.None,
                        CultureInfo.InvariantCulture, out var value))
                    {
                        throw new InvalidDataException("An RTP-Info timestamp must be a single unsigned 32-bit value.");
                    }
                    timestamp = value;
                }
                else { break; }
                target = target[..separator];
            }
            if (sequence is null && timestamp is null)
            {
                throw new InvalidDataException("An RTP-Info entry requires a sequence number or RTP timestamp.");
            }
            var uri = RequireRtspUri(target.Trim().ToString());
            if (!tracks.Add(uri)) { throw new InvalidDataException("An RTP-Info response repeats a track URL."); }
            result.Add(new(uri, sequence, timestamp));
        }
        return result.AsReadOnly();
    }

    /// <summary>Checks PLAY against the selected SETUP session and its media properties.</summary>
    /// <remarks>Set <paramref name="dynamicMediaChanged"/> when the caller knows the RTSP/2.0
    /// Dynamic media has changed. The response must then include the current media ranges.</remarks>
    public static MediaRtspPlaybackResponse ReadPlaybackPlayDetails(EndpointDefinition endpoint, int cseq,
        MediaRtspPlaybackSetup setup, ReadOnlyMemory<byte> response, bool dynamicMediaChanged = false)
    {
        ArgumentNullException.ThrowIfNull(setup);
        return ReadPlaybackAcknowledgment(endpoint, cseq, setup.SessionId, response, "PLAY",
            setup.MediaProperties, setup.AcceptRanges, dynamicMediaChanged);
    }

    /// <summary>Checks a PAUSE acknowledgment and returns its authored Range value, if present.</summary>
    /// <remarks>RTSP/2.0 requires the selected session and a normal play time range for this playback profile.</remarks>
    public static string? ReadPlaybackPauseResponse(EndpointDefinition endpoint, int cseq,
        string sessionId, ReadOnlyMemory<byte> response) =>
        ReadPlaybackPauseDetails(endpoint, cseq, sessionId, response).Range;

    /// <summary>Checks PAUSE and retains the pause range and the peer's current media headers.</summary>
    public static MediaRtspPlaybackResponse ReadPlaybackPauseDetails(EndpointDefinition endpoint, int cseq,
        string sessionId, ReadOnlyMemory<byte> response) =>
        ReadPlaybackAcknowledgment(endpoint, cseq, sessionId, response, "PAUSE");

    /// <summary>Checks PAUSE against the selected SETUP session and its media properties.</summary>
    /// <remarks>Set <paramref name="dynamicMediaChanged"/> when the caller knows the RTSP/2.0
    /// Dynamic media has changed. The response must then include the current media ranges.</remarks>
    public static MediaRtspPlaybackResponse ReadPlaybackPauseDetails(EndpointDefinition endpoint, int cseq,
        MediaRtspPlaybackSetup setup, ReadOnlyMemory<byte> response, bool dynamicMediaChanged = false)
    {
        ArgumentNullException.ThrowIfNull(setup);
        return ReadPlaybackAcknowledgment(endpoint, cseq, setup.SessionId, response, "PAUSE",
            setup.MediaProperties, setup.AcceptRanges, dynamicMediaChanged);
    }

    private static MediaRtspPlaybackResponse ReadPlaybackAcknowledgment(EndpointDefinition endpoint, int cseq,
        string sessionId, ReadOnlyMemory<byte> response, string method, string? setupProperties = null,
        IReadOnlyList<string>? setupRanges = null, bool dynamicMediaChanged = false)
    {
        RequireRequestRole(endpoint, announce: false);
        ArgumentNullException.ThrowIfNull(sessionId);
        if (!IsSessionId(sessionId)) { throw new ArgumentException("The RTSP session ID is not a valid token.", nameof(sessionId)); }

        var modern = endpoint.Protocol == "RTSP/2.0";
        var headers = ReadEmptyResponse(modern ? "RTSP/2.0" : "RTSP/1.0", cseq, response);
        var present = headers.TryGetValue("Session", out var session);
        if (present ? ReadSessionId(session!) != sessionId : modern)
        {
            throw new InvalidDataException($"The RTSP {method} response does not confirm the selected session.");
        }
        headers.TryGetValue("Range", out var range);
        if (modern && (range is null || !IsNormalPlayTimeRange(range)))
        {
            throw new InvalidDataException($"The RTSP/2.0 {method} response requires a normal play time range.");
        }
        if (modern && method == "PAUSE" && range is not null && ReadNumericNptBounds(range).Start is null)
        {
            throw new InvalidDataException("A successful RTSP/2.0 PAUSE response requires an explicit numeric NPT pause point.");
        }
        headers.TryGetValue("Media-Properties", out var properties);
        headers.TryGetValue("Media-Range", out var mediaRange);
        headers.TryGetValue("RTP-Info", out var rtpInfo);
        var effectiveProperties = properties ?? setupProperties;
        string? scale = null;
        string? seekStyle = null;
        var disallowsRangedResume = false;
        if (modern)
        {
            if (headers.TryGetValue("Scale", out scale) && !IsScale(scale))
            {
                throw new InvalidDataException($"The RTSP/2.0 {method} response contains an invalid Scale value.");
            }
            var playback = effectiveProperties is null ? default : ReadPlaybackProperties(effectiveProperties);
            disallowsRangedResume = playback.DisallowsRangedResume;
            if (method == "PLAY" && range is not null)
            {
                if (headers.TryGetValue("Seek-Style", out var selectedSeekStyle))
                {
                    if (!IsRtspToken(selectedSeekStyle))
                    {
                        throw new InvalidDataException("The RTSP/2.0 PLAY response contains an invalid Seek-Style value.");
                    }
                    if (selectedSeekStyle.Equals("RAP", StringComparison.OrdinalIgnoreCase) ||
                        selectedSeekStyle.Equals("CoRAP", StringComparison.OrdinalIgnoreCase) ||
                        selectedSeekStyle.Equals("First-Prior", StringComparison.OrdinalIgnoreCase) ||
                        selectedSeekStyle.Equals("Next", StringComparison.OrdinalIgnoreCase))
                    {
                        seekStyle = selectedSeekStyle;
                    }
                }
                else if (playback.RandomAccess)
                {
                    throw new InvalidDataException("The RTSP/2.0 PLAY response for random-access media requires Seek-Style.");
                }
                var (start, end) = ReadNumericNptBounds(range);
                if (playback.LiveWithoutRetention && start is null)
                {
                    throw new InvalidDataException("An RTSP/2.0 live PLAY response requires an explicit numeric NPT start.");
                }
                if (start is { } first && end is { } last &&
                    (scale?.StartsWith('-') == true ? last >= first : last < first))
                {
                    throw new InvalidDataException("The RTSP/2.0 PLAY response Range direction does not agree with Scale.");
                }
            }
            ValidatePlaybackMediaRange(mediaRange, playback.TimeProgressing || dynamicMediaChanged, setupRanges, method);
        }
        return new(range, properties, mediaRange, rtpInfo)
        {
            Scale = scale,
            SeekStyle = seekStyle,
            DisallowsRangedResume = disallowsRangedResume,
            CheckedPause = modern && method == "PAUSE" && range is not null ? (sessionId, range) : null
        };
    }

    private static void ValidatePlaybackMediaRange(string? mediaRange, bool required,
        IReadOnlyList<string>? advertisedUnits, string method)
    {
        if (mediaRange is null && !required) { return; }
        var units = new Dictionary<string, UInt128?>(StringComparer.OrdinalIgnoreCase);
        var text = mediaRange.AsSpan();
        var quoted = false;
        var start = 0;
        for (var index = 0; index <= text.Length; index++)
        {
            if (index < text.Length)
            {
                var character = text[index];
                if (quoted && character == '\\') { index++; continue; }
                if (character == '"') { quoted = !quoted; }
                if (quoted || character != ',') { continue; }
            }
            if (quoted) { break; }

            var entry = text[start..index].Trim();
            var equals = entry.IndexOf('=');
            if (equals < 0) { throw Invalid(); }
            var unit = entry[..equals].TrimEnd();
            if (!IsRtspToken(unit) ||
                unit.Equals("npt", StringComparison.OrdinalIgnoreCase) && !IsNormalPlayTimeRange(entry))
            {
                throw Invalid();
            }
            var coordinates = entry[(equals + 1)..].Trim();
            if (coordinates.IsEmpty || !IsMediaRangeCoordinates(unit, coordinates, out var numericStart)) { throw Invalid(); }
            var name = unit.ToString();
            var previous = units.GetValueOrDefault(name);
            if (numericStart is { } current && previous is { } last && current <= last)
            {
                var label = name.Equals("npt", StringComparison.OrdinalIgnoreCase) ? "NPT" : name.ToLowerInvariant();
                throw new InvalidDataException($"The RTSP/2.0 {method} response must order Media-Range {label} starts from earliest to latest.");
            }
            units[name] = numericStart ?? previous;
            start = index + 1;
        }
        if (quoted || !units.ContainsKey("npt") || advertisedUnits?.Any(unit => !units.ContainsKey(unit)) == true)
        {
            throw Invalid();
        }

        static bool IsMediaRangeCoordinates(ReadOnlySpan<char> unit, ReadOnlySpan<char> coordinates, out UInt128? numericStart)
        {
            numericStart = null;
            var clock = unit.Equals("clock", StringComparison.OrdinalIgnoreCase);
            var frames = unit.Equals("smpte-25", StringComparison.OrdinalIgnoreCase) ? 25 :
                unit.Equals("smpte", StringComparison.OrdinalIgnoreCase) ||
                unit.Equals("smpte-30-drop", StringComparison.OrdinalIgnoreCase) ? 30 : 0;
            if (unit.Equals("npt", StringComparison.OrdinalIgnoreCase))
            {
                numericStart = ReadNumericNptCoordinate(coordinates[..coordinates.IndexOf('-')]);
                return true;
            }
            if (!clock && frames == 0) { return IsExtensionRangeValue(coordinates); }
            var separator = coordinates.IndexOf('-');
            if (separator < 0 || coordinates.Length == 1) { return false; }
            var start = coordinates[..separator];
            var end = coordinates[(separator + 1)..];
            if (clock)
            {
                if (!start.IsEmpty)
                {
                    if (!TryReadUtcCoordinate(start, out var timestamp)) { return false; }
                    numericStart = timestamp;
                }
                return end.IsEmpty || IsUtcCoordinate(end);
            }
            if (!start.IsEmpty)
            {
                if (!TryReadSmpteCoordinate(start, frames, out var timecode)) { return false; }
                numericStart = timecode;
            }
            return end.IsEmpty || TryReadSmpteCoordinate(end, frames, out _);

            static bool TryReadSmpteCoordinate(ReadOnlySpan<char> value, int frames, out uint timecode)
            {
                timecode = 0;
                Span<Range> fields = stackalloc Range[5];
                var count = value.Split(fields, ':');
                if (count is not (3 or 4) || !AreDigits(value[fields[0]], 2) ||
                    !IsMinuteOrSecond(value[fields[1]]) || !IsMinuteOrSecond(value[fields[2]]))
                {
                    return false;
                }
                var minute = ReadOneOrTwoDigits(value[fields[1]]);
                var second = ReadOneOrTwoDigits(value[fields[2]]);
                var dropsFrameIndices = frames == 30 && minute % 10 != 0 && second == 0;
                timecode = (uint)((ReadOneOrTwoDigits(value[fields[0]]) * 3600 +
                    minute * 60 + second) * frames * 100);
                if (count == 3) { return !dropsFrameIndices; }
                var frame = value[fields[3]];
                var dot = frame.IndexOf('.');
                if (dot >= 0)
                {
                    var subframe = frame[(dot + 1)..];
                    if (!AreDigits(subframe, 2)) { return false; }
                    timecode += (uint)ReadOneOrTwoDigits(subframe);
                    frame = frame[..dot];
                }
                if (!AreDigits(frame, 2)) { return false; }
                var frameNumber = ReadOneOrTwoDigits(frame);
                if (frameNumber >= frames || dropsFrameIndices && frameNumber < 2) { return false; }
                timecode += (uint)frameNumber * 100;
                return true;
            }

        }

        static bool IsExtensionRangeValue(ReadOnlySpan<char> value)
        {
            var quoted = false;
            for (var index = 0; index < value.Length; index++)
            {
                var character = value[index];
                if (character == '"')
                {
                    quoted = !quoted;
                }
                else if (quoted)
                {
                    if (character == '\\')
                    {
                        if (++index == value.Length || value[index] is not ('\\' or '"')) { return false; }
                    }
                    else if (character < ' ' || character == '\x7f') { return false; }
                }
                else if (!IsRtspUnreserved(character) && character != ':')
                {
                    return false;
                }
            }
            return !quoted;
        }

        InvalidDataException Invalid() =>
            new($"The RTSP/2.0 {method} response requires a valid Media-Range for normal play time and every known advertised unit.");

    }

    private static bool IsRtspUnreserved(char character) =>
        char.IsAsciiLetterOrDigit(character) || character is '$' or '-' or '_' or '.' or '+' or '!' or '*' or '\'' or '(' or ')';

    private static bool IsRtspToken(ReadOnlySpan<char> value)
    {
        if (value.IsEmpty) { return false; }
        foreach (var character in value)
        {
            if (!RegistryHeaderEncoding.IsTokenCharacter(character)) { return false; }
        }
        return true;
    }

    private static bool IsUtcCoordinate(ReadOnlySpan<char> value) => TryReadUtcCoordinate(value, out _);

    private static bool TryReadUtcCoordinate(ReadOnlySpan<char> value, out UInt128 timestamp)
    {
        timestamp = 0;
        if (value.Length < 16 || value[8] is not ('T' or 't') || value[^1] is not ('Z' or 'z') ||
            !AreDigits(value.Slice(9, 6), 6) ||
            !DateOnly.TryParseExact(value[..8], "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
        {
            return false;
        }
        var fractional = value[15..^1];
        if (!fractional.IsEmpty && (fractional[0] != '.' || !AreDigits(fractional[1..], 9))) { return false; }
        var hour = ReadOneOrTwoDigits(value.Slice(9, 2));
        var minute = ReadOneOrTwoDigits(value.Slice(11, 2));
        var second = ReadOneOrTwoDigits(value.Slice(13, 2));
        if (hour < 24 && minute < 60 && (second < 60 || hour == 23 && minute == 59 && second == 60))
        {
            // Leave room for 23:59:60 without making it equal to midnight.
            timestamp = ((UInt128)(uint)date.DayNumber * 86_401 + (uint)(hour * 3600 + minute * 60 + second)) *
                1_000_000_000 + (fractional.IsEmpty ? 0 : ReadFractionalNanoseconds(fractional[1..]));
            return true;
        }
        if (hour != 24 || minute != 0 || second != 0 ||
            !fractional.IsEmpty && fractional[1..].ContainsAnyExcept('0'))
        {
            return false;
        }
        timestamp = (UInt128)(uint)(date.DayNumber + 1) * 86_401 * 1_000_000_000;
        return true;
    }

    private static int ReadOneOrTwoDigits(ReadOnlySpan<char> digits) =>
        digits.Length == 1 ? digits[0] - '0' : (digits[0] - '0') * 10 + digits[1] - '0';

    private static (UInt128? Start, UInt128? End) ReadNumericNptBounds(string range)
    {
        var coordinates = range.AsSpan((range.IndexOf('=') + 1)..).Trim();
        var separator = coordinates.IndexOf('-');
        return (ReadNumericNptCoordinate(coordinates[..separator]), ReadNumericNptCoordinate(coordinates[(separator + 1)..]));
    }

    private static UInt128? ReadNumericNptCoordinate(ReadOnlySpan<char> start)
    {
        if (start.IsEmpty || start.Equals("now", StringComparison.OrdinalIgnoreCase)) { return null; }
        var dot = start.IndexOf('.');
        var whole = dot < 0 ? start : start[..dot];
        Span<Range> fields = stackalloc Range[3];
        var count = whole.Split(fields, ':');
        var seconds = (UInt128)ulong.Parse(whole[fields[0]], NumberStyles.None, CultureInfo.InvariantCulture);
        if (count == 3)
        {
            seconds = seconds * 3600 + (uint)ReadOneOrTwoDigits(whole[fields[1]]) * 60 +
                (uint)ReadOneOrTwoDigits(whole[fields[2]]);
        }
        if (dot < 0) { return seconds * 1_000_000_000; }
        return seconds * 1_000_000_000 + ReadFractionalNanoseconds(start[(dot + 1)..]);
    }

    private static uint ReadFractionalNanoseconds(ReadOnlySpan<char> digits)
    {
        var fraction = uint.Parse(digits, NumberStyles.None, CultureInfo.InvariantCulture);
        for (var scale = digits.Length; scale < 9; scale++) { fraction *= 10; }
        return fraction;
    }

    private static bool IsNormalPlayTimeRange(ReadOnlySpan<char> value)
    {
        var equals = value.IndexOf('=');
        if (equals < 0 || !value[..equals].Trim().Equals("npt", StringComparison.OrdinalIgnoreCase)) { return false; }
        var range = value[(equals + 1)..].Trim();
        var separator = range.IndexOf('-');
        if (separator < 0 || range.Length == 1) { return false; }
        var start = range[..separator];
        var end = range[(separator + 1)..];
        return (start.IsEmpty || IsTime(start)) && (end.IsEmpty || IsTime(end));

        static bool IsTime(ReadOnlySpan<char> time)
        {
            if (time.Equals("now", StringComparison.OrdinalIgnoreCase)) { return true; }
            var dot = time.IndexOf('.');
            if (dot >= 0)
            {
                if (!AreDigits(time[(dot + 1)..], 9)) { return false; }
                time = time[..dot];
            }
            var colon = time.IndexOf(':');
            if (colon < 0) { return AreDigits(time, 19); }
            var tail = time[(colon + 1)..];
            var secondColon = tail.IndexOf(':');
            return AreDigits(time[..colon], 19) && secondColon >= 0 &&
                IsMinuteOrSecond(tail[..secondColon]) && IsMinuteOrSecond(tail[(secondColon + 1)..]);
        }
    }

    private static bool IsMinuteOrSecond(ReadOnlySpan<char> value) =>
        AreDigits(value, 2) && (value.Length == 1 || value[0] <= '5');

    private static bool AreDigits(ReadOnlySpan<char> value, int maxLength) =>
        value.Length >= 1 && value.Length <= maxLength && !value.ContainsAnyExceptInRange('0', '9');

    /// <summary>Requests the current media range for an RTSP/2.0 playback session.</summary>
    public static byte[] CreatePlaybackMediaRangeRequest(EndpointDefinition endpoint, Uri controlUri, int cseq,
        string sessionId, Func<Uri, bool> authorizeDestination)
    {
        RequireModernPlaybackQuery(endpoint);
        ArgumentNullException.ThrowIfNull(sessionId);
        return CreateSessionRequest(endpoint, controlUri, cseq, sessionId, authorizeDestination,
            "GET_PARAMETER", "Media-Range:\r\n", producer: false);
    }

    /// <summary>Reads the current media range against the interleaved SETUP session and advertised units.</summary>
    public static string ReadPlaybackMediaRangeResponse(EndpointDefinition endpoint, int cseq,
        MediaRtspPlaybackSetup setup, ReadOnlyMemory<byte> response)
    {
        ArgumentNullException.ThrowIfNull(setup);
        return ReadPlaybackMediaRangeResponse(endpoint, cseq, setup.SessionId, setup.AcceptRanges, response);
    }

    /// <summary>Reads the current media range against the UDP SETUP session and advertised units.</summary>
    public static string ReadPlaybackMediaRangeResponse(EndpointDefinition endpoint, int cseq,
        MediaRtspUdpPlaybackSetup setup, ReadOnlyMemory<byte> response)
    {
        ArgumentNullException.ThrowIfNull(setup);
        return ReadPlaybackMediaRangeResponse(endpoint, cseq, setup.SessionId, setup.AcceptRanges, response);
    }

    private static string ReadPlaybackMediaRangeResponse(EndpointDefinition endpoint, int cseq, string sessionId,
        IReadOnlyList<string> advertisedUnits, ReadOnlyMemory<byte> response)
    {
        var headers = ReadPlaybackQueryHeaders(endpoint, cseq, sessionId, response);
        if (!headers.TryGetValue("Media-Range", out var mediaRange))
        {
            throw new InvalidDataException("The RTSP GET_PARAMETER response requires a Media-Range header.");
        }
        ValidatePlaybackMediaRange(mediaRange, required: true, advertisedUnits, "GET_PARAMETER");
        return mediaRange;
    }

    private static Dictionary<string, string> ReadPlaybackQueryHeaders(EndpointDefinition endpoint, int cseq,
        string sessionId, ReadOnlyMemory<byte> response)
    {
        RequireModernPlaybackQuery(endpoint);
        ArgumentNullException.ThrowIfNull(sessionId);
        if (!IsSessionId(sessionId)) { throw new ArgumentException("The RTSP session ID is not a valid token.", nameof(sessionId)); }
        var headers = ReadEmptyResponse("RTSP/2.0", cseq, response);
        if (!headers.TryGetValue("Session", out var session) || ReadSessionId(session) != sessionId)
        {
            throw new InvalidDataException("The RTSP GET_PARAMETER response does not confirm the selected session.");
        }
        return headers;
    }

    private static void RequireModernPlaybackQuery(EndpointDefinition endpoint)
    {
        RequireRequestRole(endpoint, announce: false);
        if (endpoint.Protocol != "RTSP/2.0")
        {
            throw new ArgumentException("Querying playback parameters requires RTSP/2.0.", nameof(endpoint));
        }
    }

    /// <summary>Prepares TEARDOWN for an existing RTSP session on an authorized control URI.</summary>
    public static byte[] CreateTeardownRequest(EndpointDefinition endpoint, Uri controlUri, int cseq,
        string sessionId, Func<Uri, bool> authorizeDestination)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        ArgumentNullException.ThrowIfNull(sessionId);
        return CreateSessionRequest(endpoint, controlUri, cseq, sessionId, authorizeDestination, "TEARDOWN", "",
            producer: MediaEndpointSemantics.IsProducer(endpoint.Resolved.RootElement));
    }

    /// <summary>Prepares a session-bound OPTIONS request to signal liveness on an existing RTSP connection.</summary>
    /// <remarks>The caller schedules requests before the server's inactivity timeout.</remarks>
    public static byte[] CreateKeepAliveRequest(EndpointDefinition endpoint, Uri controlUri, int cseq,
        string sessionId, Func<Uri, bool> authorizeDestination)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        ArgumentNullException.ThrowIfNull(sessionId);
        return CreateSessionRequest(endpoint, controlUri, cseq, sessionId, authorizeDestination, "OPTIONS", "",
            producer: MediaEndpointSemantics.IsProducer(endpoint.Resolved.RootElement));
    }

    /// <summary>Checks an OPTIONS keep-alive acknowledgment on the selected session.</summary>
    public static void ValidateKeepAliveResponse(EndpointDefinition endpoint, int cseq, string sessionId,
        ReadOnlyMemory<byte> response)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        ArgumentNullException.ThrowIfNull(sessionId);
        RequireRequestRole(endpoint, announce: MediaEndpointSemantics.IsProducer(endpoint.Resolved.RootElement));
        if (!IsSessionId(sessionId)) { throw new ArgumentException("The RTSP session ID is not a valid token.", nameof(sessionId)); }

        var modern = endpoint.Protocol == "RTSP/2.0";
        var headers = ReadEmptyResponse(modern ? "RTSP/2.0" : "RTSP/1.0", cseq, response);
        if (headers.TryGetValue("Session", out var session) ? ReadSessionId(session) != sessionId : modern)
        {
            throw new InvalidDataException("The RTSP keep-alive response does not confirm the selected session.");
        }
    }

    /// <summary>Checks an RTSP TEARDOWN acknowledgment for the selected session and request sequence.</summary>
    /// <remarks>In RTSP/2.0, require Session to be absent for whole-session termination and present
    /// for a track teardown that leaves the session active. RTSP/1.0 does not use this distinction.</remarks>
    public static void ValidateTeardownResponse(EndpointDefinition endpoint, int cseq, string sessionId,
        ReadOnlyMemory<byte> response, bool entireSession = true)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        ArgumentNullException.ThrowIfNull(sessionId);
        RequireRequestRole(endpoint, announce: MediaEndpointSemantics.IsProducer(endpoint.Resolved.RootElement));
        if (!IsSessionId(sessionId)) { throw new ArgumentException("The RTSP session ID is not a valid token.", nameof(sessionId)); }

        var revision = endpoint.Protocol == "RTSP/2.0" ? "RTSP/2.0" : "RTSP/1.0";
        var headers = ReadEmptyResponse(revision, cseq, response);
        var present = headers.TryGetValue("Session", out var session);
        if (present && ReadSessionId(session!) != sessionId || revision == "RTSP/2.0" && present == entireSession)
        {
            throw new InvalidDataException("The RTSP TEARDOWN response does not confirm the requested session state.");
        }
    }

    /// <summary>Frames one native RTP or RTCP packet for its negotiated interleaved RTSP channel.</summary>
    /// <remarks>The caller owns transport and channel selection. This does not inspect or send the packet.</remarks>
    public static int WriteInterleavedPacket(byte channel, ReadOnlySpan<byte> packet, Span<byte> destination)
    {
        const int headerLength = 4;
        if (packet.IsEmpty) { throw new ArgumentException("An RTSP interleaved packet cannot be empty.", nameof(packet)); }
        ArgumentOutOfRangeException.ThrowIfGreaterThan(packet.Length, (int)ushort.MaxValue, nameof(packet));
        if (destination.Length < packet.Length + headerLength)
        {
            throw new ArgumentException("The destination is too short for the RTSP interleaved frame.", nameof(destination));
        }
        packet.CopyTo(destination[headerLength..]);
        destination[0] = (byte)'$';
        destination[1] = channel;
        BinaryPrimitives.WriteUInt16BigEndian(destination[2..], (ushort)packet.Length);
        return packet.Length + headerLength;
    }

    /// <summary>Reads one complete interleaved frame at the start of the supplied buffer.</summary>
    /// <returns>False when more bytes are needed. Any trailing bytes belong to later frames or RTSP messages.</returns>
    /// <remarks>The returned packet borrows the caller's buffer.</remarks>
    public static bool TryReadInterleavedPacket(ReadOnlyMemory<byte> buffer,
        out byte channel, out ReadOnlyMemory<byte> packet, out int consumed)
    {
        channel = 0;
        packet = default;
        consumed = 0;
        var bytes = buffer.Span;
        if (!bytes.IsEmpty && bytes[0] != (byte)'$')
        {
            throw new InvalidDataException("The RTSP interleaved frame must start with the '$' marker.");
        }
        if (bytes.Length < 4) { return false; }
        var length = BinaryPrimitives.ReadUInt16BigEndian(bytes[2..]);
        if (length == 0) { throw new InvalidDataException("An RTSP interleaved packet cannot be empty."); }
        if (bytes.Length < length + 4) { return false; }
        channel = bytes[1];
        packet = buffer.Slice(4, length);
        consumed = length + 4;
        return true;
    }

    private static byte[] CreateSessionRequest(EndpointDefinition endpoint, Uri uri, int cseq,
        string? sessionId, Func<Uri, bool> authorizeDestination, string method, string transport, bool producer)
    {
        RequireRequestRole(endpoint, announce: producer);
        ArgumentNullException.ThrowIfNull(uri);
        ArgumentNullException.ThrowIfNull(authorizeDestination);
        ArgumentOutOfRangeException.ThrowIfNegative(cseq);
        if (endpoint.Protocol == "RTSP/2.0") { ArgumentOutOfRangeException.ThrowIfGreaterThan(cseq, 999_999_999); }
        if (sessionId is not null && !IsSessionId(sessionId))
        {
            throw new ArgumentException("The RTSP session ID is not a valid token.", nameof(sessionId));
        }
        var target = RequireRtspUri(uri.OriginalString);
        if (!authorizeDestination(target)) { throw new UnauthorizedAccessException("The RTSP request destination is not authorized."); }
        var session = sessionId is null ? "" : $"Session: {sessionId}\r\n";
        return Encoding.ASCII.GetBytes(FormattableString.Invariant(
            $"{method} {target.OriginalString} {endpoint.Protocol}\r\nCSeq: {cseq}\r\n{session}{transport}\r\n"));
    }

    private static bool IsSessionId(string value) =>
        value.Length is > 0 and <= 256 && value.All(static character => char.IsAsciiLetterOrDigit(character) ||
            character is '$' or '-' or '_' or '.' or '+');

    private static string ReadSessionId(string field) => ReadSession(field).Id;

    private static (string Id, TimeSpan Timeout) ReadSession(string field)
    {
        uint? seconds = null;
        var parameters = field.Split(';', StringSplitOptions.TrimEntries);
        var id = parameters[0];
        if (!IsSessionId(id)) { throw new InvalidDataException("The RTSP response has an invalid session ID."); }
        foreach (var parameter in parameters.AsSpan(1))
        {
            var equals = parameter.IndexOf('=');
            var name = (equals < 0 ? parameter.AsSpan() : parameter.AsSpan(0, equals)).Trim();
            if (!name.Equals("timeout", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("The RTSP Session header contains an unexpected parameter.");
            }
            if (seconds.HasValue || equals < 0 ||
                !uint.TryParse(parameter.AsSpan(equals + 1).Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var value) ||
                value == 0)
            {
                throw new InvalidDataException("An RTSP session timeout must be a single positive number of seconds.");
            }
            seconds = value;
        }
        return (id, TimeSpan.FromSeconds(seconds ?? 60));
    }

    private static Dictionary<string, string> ReadEmptyResponse(string revision, int cseq, ReadOnlyMemory<byte> response)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(cseq);
        if (revision == "RTSP/2.0") { ArgumentOutOfRangeException.ThrowIfGreaterThan(cseq, 999_999_999); }
        var headers = ReadSuccessHeaders(revision, cseq, response, out var body);
        if (!body.IsEmpty || headers.TryGetValue("Content-Length", out var length) &&
            (!int.TryParse(length, NumberStyles.None, CultureInfo.InvariantCulture, out var size) || size != 0))
        {
            throw new InvalidDataException("The RTSP response must not carry a body.");
        }
        return headers;
    }

    private static Dictionary<string, string> ReadSuccessHeaders(string revision, int cseq, ReadOnlyMemory<byte> response,
        out ReadOnlyMemory<byte> body)
    {
        var separator = response.Span[..Math.Min(response.Length, MaxResponseHeaderBytes)].IndexOf("\r\n\r\n"u8);
        if (separator < 0)
        {
            throw new InvalidDataException("A complete RTSP response requires bounded CRLF-terminated headers.");
        }
        var headerBytes = response.Span[..separator];
        var modern = revision == "RTSP/2.0";
        foreach (var character in headerBytes)
        {
            if (character is not (>= 0x20 and <= 0x7e or 9 or 10 or 13) &&
                !(modern && character >= 0x80))
            {
                throw new InvalidDataException("The RTSP response contains an invalid header character.");
            }
        }
        string headerText;
        try
        {
            headerText = modern ? StrictRtspUtf8.GetString(headerBytes) : Encoding.ASCII.GetString(headerBytes);
        }
        catch (DecoderFallbackException exception)
        {
            throw new InvalidDataException("The RTSP/2.0 response headers are not valid UTF-8.", exception);
        }
        var fields = headerText.Split("\r\n");
        var status = fields[0].Split(' ', 3);
        if (status.Length < 2 || status[0] != revision || status[1] != "200" ||
            fields[0].AsSpan().ContainsAny('\r', '\n'))
        {
            throw new InvalidDataException("The response must return status 200 for the selected RTSP version.");
        }
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var index = 1; index < fields.Length; index++)
        {
            var field = fields[index];
            var colon = field.IndexOf(':');
            if (colon < 1 || field.AsSpan().ContainsAny('\r', '\n'))
            {
                throw new InvalidDataException("The RTSP response contains a malformed header field.");
            }
            var name = field[..colon].TrimEnd(' ', '\t');
            if (name.Length == 0 || !name.All(RegistryHeaderEncoding.IsTokenCharacter))
            {
                throw new InvalidDataException("The RTSP response contains a malformed header name.");
            }
            var lowerName = name.ToLowerInvariant();
            if (lowerName == "transfer-encoding")
            {
                throw new InvalidDataException("RTSP does not use HTTP transfer coding.");
            }
            var list = lowerName is "accept-ranges" or "media-properties" or "media-range" or "rtp-info";
            var retain = list || lowerName is "cseq" or "content-length" or "content-type" or "content-base" or
                "content-location" or "content-encoding" or "range" or "session" or "transport" ||
                modern && lowerName is ("scale" or "seek-style");
            var fieldValue = field.AsSpan(colon + 1).Trim(" \t");
            StringBuilder? unfolded = null;
            while (index + 1 < fields.Length && fields[index + 1].Length > 0 && fields[index + 1][0] is ' ' or '\t')
            {
                var continuation = fields[++index].AsSpan();
                if (continuation.ContainsAny('\r', '\n'))
                {
                    throw new InvalidDataException("The RTSP response contains a malformed header continuation.");
                }
                if (!retain) { continue; }
                unfolded ??= new StringBuilder().Append(fieldValue);
                unfolded.Append(' ').Append(continuation.Trim(" \t"));
            }
            if (!retain) { continue; }
            var text = unfolded?.ToString().Trim(' ', '\t') ?? fieldValue.ToString();
            if (lowerName is not ("media-properties" or "media-range" or "rtp-info") &&
                text.AsSpan().ContainsAnyExceptInRange('\0', '\x7f'))
            {
                throw new InvalidDataException($"The RTSP {name} field requires ASCII syntax.");
            }
            if (headers.TryAdd(name, text)) { continue; }
            if (!list)
            {
                throw new InvalidDataException("The RTSP response repeats a singleton header field.");
            }
            headers[name] += ", " + text;
        }
        if (!headers.TryGetValue("CSeq", out var value) || revision == "RTSP/2.0" && value.Length > 9 ||
            !int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var actual) || actual != cseq)
        {
            throw new InvalidDataException("The RTSP response CSeq does not match the request.");
        }
        body = response[(separator + 4)..];
        return headers;
    }

    private static readonly UTF8Encoding StrictRtspUtf8 = new(false, true);

    /// <summary>Reads aggregate and media control URIs from a DESCRIBE response's SDP.</summary>
    /// <remarks>Track entries are in authored media-section order. A missing legacy RTSP/1.0
    /// media control remains null. Authorize every resulting destination before sending a request.
    /// This does not validate codecs or negotiate RTP transports.</remarks>
    public static (Uri? AggregateUri, IReadOnlyList<Uri?> TrackUris) ReadDescribeControls(EndpointDefinition endpoint,
        Uri contentBase, ReadOnlyMemory<byte> sdp, CancellationToken cancellationToken = default)
    {
        RequireRequestRole(endpoint, announce: false);
        ArgumentNullException.ThrowIfNull(contentBase);
        _ = RequireRtspUri(contentBase.OriginalString);
        var remaining = MediaWhipSignaling.DecodeSdp(sdp, cancellationToken).AsSpan();
        Uri? aggregate = null;
        var tracks = new List<Uri?>();
        var firstLine = true;
        while (!remaining.IsEmpty)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var newline = remaining.IndexOf('\n');
            var line = newline < 0 ? remaining : remaining[..newline];
            remaining = newline < 0 ? [] : remaining[(newline + 1)..];
            if (newline >= 0 && line.EndsWith("\r")) { line = line[..^1]; }
            if (line.Length < 2 || line[1] != '=' || line.ContainsAny('\0', '\r') ||
                firstLine && !line.SequenceEqual("v=0"))
            {
                throw new InvalidDataException("The RTSP SDP contains a malformed field or session version.");
            }
            firstLine = false;
            if (line.StartsWith("m=", StringComparison.Ordinal))
            {
                tracks.Add(null);
            }
            else if (line.StartsWith("a=control:", StringComparison.Ordinal))
            {
                var control = ResolveControlUri(contentBase, line[10..].ToString());
                if (tracks.Count == 0 ? aggregate is not null : tracks[^1] is not null)
                {
                    throw new InvalidDataException("The RTSP SDP repeats a control attribute in one scope.");
                }
                if (tracks.Count == 0) { aggregate = control; }
                else { tracks[^1] = control; }
            }
        }
        if (tracks.Count == 0) { throw new InvalidDataException("The RTSP SDP requires at least one media section."); }
        if (endpoint.Protocol == "RTSP/2.0")
        {
            if (tracks.Count == 1 && tracks[0] is null && aggregate is not null)
            {
                tracks[0] = aggregate;
            }
            else if (tracks.Any(track => track is null || track == aggregate))
            {
                throw new InvalidDataException("RTSP/2.0 requires each media control URI to be present and distinct from aggregate control.");
            }
        }
        return (aggregate, tracks.AsReadOnly());
    }

    private static Uri ResolveControlUri(Uri contentBase, string reference, bool allowWildcard = true)
    {
        if (allowWildcard && reference == "*") { return contentBase; }
        if (reference.Length == 0 || !UriSyntax.IsReference(reference, out var absolute) ||
            reference.Contains('#') || EndpointDefinitionSemantics.ReferenceHasUserInfo(reference))
        {
            throw new InvalidDataException("The RTSP SDP contains an invalid control URI reference.");
        }
        if (absolute) { return RequireRtspUri(reference); }
        if (!Uri.TryCreate(contentBase, reference, out var resolved) ||
            DocumentUriReference.ReinterpretsIpv4Host(reference, resolved) || DocumentUriReference.HasIpv6Scope(resolved))
        {
            throw new InvalidDataException("The RTSP SDP control URI cannot be resolved against its base.");
        }
        return RequireRtspUri(resolved.AbsoluteUri);
    }

    private static byte[] CreateRequest(EndpointDefinition endpoint, int addressIndex, int cseq,
        Func<Uri, bool> authorizeDestination, string method, ReadOnlyMemory<byte> sdp)
    {
        ArgumentNullException.ThrowIfNull(authorizeDestination);
        var announce = method == "ANNOUNCE";
        var (uri, target) = RequireRequestTarget(endpoint, addressIndex, cseq, announce);
        if (!authorizeDestination(uri))
        {
            throw new UnauthorizedAccessException("The RTSP request destination is not authorized.");
        }
        var start = FormattableString.Invariant($"{method} {target} {endpoint.Protocol}\r\nCSeq: {cseq}\r\n");
        var headers = announce
            ? FormattableString.Invariant($"Content-Type: application/sdp\r\nContent-Length: {sdp.Length}\r\n\r\n")
            : "Accept: application/sdp\r\n\r\n";
        var request = new byte[start.Length + headers.Length + sdp.Length];
        var count = Encoding.ASCII.GetBytes(start, request);
        count += Encoding.ASCII.GetBytes(headers, request.AsSpan(count));
        sdp.Span.CopyTo(request.AsSpan(count));
        return request;
    }

    private static (Uri Uri, string Target) RequireRequestTarget(EndpointDefinition endpoint, int addressIndex, int cseq, bool announce)
    {
        RequireRequestRole(endpoint, announce);
        ArgumentOutOfRangeException.ThrowIfNegative(cseq);
        if (endpoint.Protocol == "RTSP/2.0") { ArgumentOutOfRangeException.ThrowIfGreaterThan(cseq, 999_999_999); }

        var target = endpoint.GetMediaEntryUri(addressIndex);
        return (RequireRtspUri(target), target);
    }

    private static void RequireRequestRole(EndpointDefinition endpoint, bool announce)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        if (endpoint.Protocol is not ("RTSP/1.0" or "RTSP/2.0") ||
            announce && endpoint.Protocol != "RTSP/1.0" ||
            announce != MediaEndpointSemantics.IsProducer(endpoint.Resolved.RootElement))
        {
            throw new RegistryException(new("invalid_attribute", "/protocol",
                "Playback requires an RTSP consumer; publishing requires an RTSP/1.0 producer."));
        }
    }

    private static Uri RequireRtspUri(string target)
    {
        if (!UriSyntax.IsReference(target, out _) ||
            !Uri.TryCreate(target, UriKind.Absolute, out var uri) || uri.Scheme is not ("rtsp" or "rtsps") ||
            uri.Host.Length == 0 || target.Contains('#') || EndpointDefinitionSemantics.ReferenceHasUserInfo(target) ||
            DocumentUriReference.ReinterpretsIpv4Host(target, uri) || DocumentUriReference.HasIpv6Scope(uri) ||
            target.Any(static character => character is < '!' or > '~'))
        {
            throw new InvalidDataException("An RTSP control base or target requires an ASCII RTSP URI without credentials or a fragment.");
        }
        return uri;
    }
}
