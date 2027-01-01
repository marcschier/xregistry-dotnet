// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Collections.ObjectModel;
using System.Globalization;
using System.Net;
using System.Net.Sockets;

namespace XRegistry.Models;

/// <summary>One recognized static or explicitly mapped RTP payload from caller-supplied SDP.</summary>
/// <param name="MediaSectionIndex">Zero-based index of the authored media section.</param>
/// <param name="MediaKind">The authored media type.</param>
/// <param name="Port">The first advertised media port, or zero for a disabled section.</param>
/// <param name="Profile">The authored RTP transport profile.</param>
/// <param name="CanReceive">Whether the section is enabled and permits receiving RTP.</param>
/// <param name="PayloadType">The payload number in this section.</param>
/// <param name="Encoding">The explicit or recognized static RTP encoding name.</param>
/// <param name="ClockRate">The RTP clock rate in hertz.</param>
/// <param name="EncodingParameters">The optional encoding-specific portion of the RTP mapping.</param>
/// <param name="FormatParameters">The authored format-parameter text, when present.</param>
public sealed record MediaRtpPayloadMapping(int MediaSectionIndex, string MediaKind, ushort Port, string Profile,
    bool CanReceive, int PayloadType, string Encoding, int ClockRate, string? EncodingParameters, string? FormatParameters)
{
    /// <summary>Gets the optional authored media port-count suffix, which counts RTP sessions rather than individual ports.</summary>
    public int? RtpSessionCount { get; internal init; }

    /// <summary>Gets the effective media connections in authored order, with the session connection as fallback.</summary>
    public IReadOnlyList<MediaRtpConnection> Connections { get; internal init; } = [];

    /// <summary>Gets the effective RFC 4570 source filters for this media section.</summary>
    public IReadOnlyList<MediaRtpSourceFilter> SourceFilters { get; internal init; } = [];

    /// <summary>Gets the optional authored SDP media identifier.</summary>
    public string? Mid { get; internal init; }

    /// <summary>Gets whether the section is enabled and permits sending RTP.</summary>
    public bool CanSend { get; internal init; }

    /// <summary>Gets whether this zero-port section advertises media on a shared BUNDLE transport.</summary>
    public bool IsBundleOnly { get; internal init; }

    /// <summary>Gets the explicitly advertised RTCP port and optional separate connection, if any.</summary>
    public MediaRtcpEndpoint? Rtcp { get; internal init; }

    /// <summary>Gets whether the media section advertises RTCP multiplexing, not whether it is negotiated.</summary>
    public bool AdvertisesRtcpMultiplexing { get; internal init; }

    /// <summary>Gets whether the media section requires RTP and RTCP multiplexing.</summary>
    public bool RequiresRtcpMultiplexing { get; internal init; }

    /// <summary>Gets the media identifier of the section providing the shared BUNDLE transport, if any.</summary>
    public string? BundleTransportMid { get; internal init; }

    internal int BundleMemberOrder { get; init; }
    internal (int? Plain, int? Encrypted) BundleMidExtensions { get; init; }
}

/// <summary>An SDP Internet connection address. No name resolution has been performed.</summary>
/// <param name="AddressType">IP4 or IP6 as authored in the SDP connection field.</param>
/// <param name="Host">The authored IP address or DNS name, without multicast suffixes.</param>
/// <param name="TimeToLive">The IPv4 multicast TTL, when present.</param>
/// <param name="AddressCount">The optional multicast address count.</param>
public sealed record MediaRtpConnection(string AddressType, string Host, byte? TimeToLive, int? AddressCount);

/// <summary>An SDP source filter. Addresses are retained as authored; no name resolution has been performed.</summary>
/// <param name="Include">Whether the filter includes rather than excludes its listed sources.</param>
/// <param name="AddressType">IP4, IP6, or the wildcard for both families.</param>
/// <param name="Destination">A connection address or the destination wildcard.</param>
/// <param name="Sources">The authored source addresses in order.</param>
public sealed record MediaRtpSourceFilter(bool Include, string AddressType, string Destination, IReadOnlyList<string> Sources);

/// <summary>An explicit SDP RTCP endpoint. A null connection leaves addressing to the media section.</summary>
public sealed record MediaRtcpEndpoint(ushort Port, MediaRtpConnection? Connection);

/// <summary>The sender's fixed RTP header fields. Marker interpretation depends on the payload mapping.</summary>
public readonly record struct MediaRtpPacketHeader(ushort SequenceNumber, uint Timestamp, uint SynchronizationSource,
    bool Marker);

/// <summary>The original NAL header and boundaries of a single NAL unit or FU-A fragment.</summary>
public readonly record struct MediaH264NalFragment(byte NalHeader, bool IsStart, bool IsEnd);

internal static class MediaRtpSessionDescription
{
    internal const int MaximumDescriptionLength = 65_536;

    internal enum Mode { Rtp, Srtp, WhipOffer, WhipAnswer, WhepCounterOffer, WhepAnswer, WhepPlayerOffer, WhepPlayerAnswer }

    internal static void CheckAnswerMappings(IReadOnlyList<MediaRtpPayloadMapping> offer,
        IReadOnlyList<MediaRtpPayloadMapping> answer, bool offerSends, CancellationToken cancellationToken)
    {
        var available = new HashSet<(int Section, string? Mid, string Kind, string Profile, string Encoding,
            int Clock, string? Parameters, int H264Mode)>();
        var muxOnlySections = new HashSet<int>();
        var bundleOnlySections = new HashSet<int>();
        var offeredBundleByMid = new Dictionary<string,
            (string Tag, int Order, bool HasPort, (int? Plain, int? Encrypted) MidExtensions)>(StringComparer.Ordinal);
        foreach (var mapping in offer)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (offerSends ? mapping.CanSend : mapping.CanReceive) { available.Add(CompatibilityKey(mapping)); }
            if (mapping.RequiresRtcpMultiplexing) { muxOnlySections.Add(mapping.MediaSectionIndex); }
            if (mapping.IsBundleOnly) { bundleOnlySections.Add(mapping.MediaSectionIndex); }
            if (mapping.Mid is { } mid && mapping.BundleTransportMid is { } tag)
            {
                offeredBundleByMid.TryAdd(mid, (tag, mapping.BundleMemberOrder, mapping.Port != 0, mapping.BundleMidExtensions));
            }
        }
        var answerTagsByOfferedBundle = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var mapping in answer)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var enabled = mapping.Port != 0 || mapping.IsBundleOnly;
            if (enabled && bundleOnlySections.Contains(mapping.MediaSectionIndex) && mapping.BundleTransportMid is null)
            {
                throw new InvalidDataException("An SDP answer cannot move offered bundle-only media out of its group.");
            }
            if (enabled && mapping.BundleTransportMid is { } answerTag)
            {
                if (mapping.Mid is not { } mid || !offeredBundleByMid.TryGetValue(mid, out var offeredMember) ||
                    !offeredBundleByMid.TryGetValue(answerTag, out var offeredTransport) || offeredTransport.Tag != offeredMember.Tag)
                {
                    throw new InvalidDataException("An SDP answer cannot bundle media that did not share a BUNDLE group in the offer.");
                }
                if (!answerTagsByOfferedBundle.TryAdd(offeredMember.Tag, answerTag) &&
                    answerTagsByOfferedBundle[offeredMember.Tag] != answerTag)
                {
                    throw new InvalidDataException("An SDP answer cannot split one offered BUNDLE group into several groups.");
                }
                if (!offeredTransport.HasPort)
                {
                    throw new InvalidDataException("An SDP answer cannot select a zero-port offered section as its BUNDLE transport.");
                }
                if (offeredMember.HasPort && offeredMember.Order < offeredTransport.Order)
                {
                    throw new InvalidDataException("An SDP answer must select the first eligible offered media section as its BUNDLE transport.");
                }
                if (mapping.BundleMidExtensions.Plain is { } plain && plain != offeredMember.MidExtensions.Plain ||
                    mapping.BundleMidExtensions.Encrypted is { } encrypted && encrypted != offeredMember.MidExtensions.Encrypted)
                {
                    throw new InvalidDataException("An SDP answer must preserve the offered RTP MID header extension identifier and encryption.");
                }
            }
            if (enabled && muxOnlySections.Contains(mapping.MediaSectionIndex))
            {
                if (!mapping.AdvertisesRtcpMultiplexing && mapping.BundleTransportMid is null)
                {
                    throw new InvalidDataException("An enabled SDP answer must accept RTP/RTCP multiplexing for a mux-only offer section.");
                }
                if (mapping.BundleTransportMid is { } transportMid && mapping.Mid == transportMid &&
                    !mapping.RequiresRtcpMultiplexing)
                {
                    throw new InvalidDataException("The selected BUNDLE transport in the answer must preserve the offer's RTCP mux-only attribute.");
                }
            }
            if ((offerSends ? mapping.CanReceive : mapping.CanSend) && !available.Contains(CompatibilityKey(mapping)))
            {
                throw new InvalidDataException("The SDP answer contains an RTP mapping not offered for that media section.");
            }
        }

        static (int, string?, string, string, string, int, string?, int) CompatibilityKey(MediaRtpPayloadMapping mapping)
        {
            var encoding = mapping.Encoding.ToUpperInvariant();
            return (mapping.MediaSectionIndex, mapping.Mid, mapping.MediaKind, mapping.Profile, encoding, mapping.ClockRate,
                mapping.EncodingParameters, H264PacketizationMode(mapping));
        }
    }

    internal static IReadOnlyList<MediaRtpPayloadMapping> Read(string description, string? streamFormat,
        string? videoCodec, string? audioCodec, Mode mode, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (description.Length > MaximumDescriptionLength)
        {
            throw Invalid("The SDP description exceeds the supported size.");
        }

        var advertised = new HashSet<int>();
        var advertisedOrder = new List<int>();
        var mapped = new Dictionary<int, PayloadMapping>();
        var formatParameters = new Dictionary<int, string>();
        Dictionary<int, HashSet<string>>? feedbackByPayload = null;
        const int allPayloads = -1;
        var result = new List<MediaRtpPayloadMapping>();
        var mediaConnections = new List<MediaRtpConnection>();
        var sessionFilters = new List<MediaRtpSourceFilter>();
        Dictionary<(string AddressType, string Host), int>? sessionFilterIndex = null;
        var mediaFilters = new List<MediaRtpSourceFilter>();
        var allConnections = new HashSet<(string AddressType, string Host)>();
        MediaRtpConnection? sessionConnection = null;
        var remaining = description.AsSpan();
        var hasMedia = false;
        var firstLine = true;
        string? mediaKind = null;
        string? profile = null;
        (bool Sends, bool Receives) direction = (true, true);
        ushort mediaPort = 0;
        int? mediaSessionCount = null;
        var mediaSectionIndex = -1;
        (bool Sends, bool Receives)? sessionDirection = null;
        var mediaIds = new HashSet<string>(StringComparer.Ordinal);
        var activeMediaIds = new HashSet<string>(StringComparer.Ordinal);
        var bundleTagsByMember = new Dictionary<string, (string? Tag, int Order)>(StringComparer.Ordinal);
        var bundleProfiles = new Dictionary<string, string>(StringComparer.Ordinal);
        var bundleMidExtensions = new Dictionary<string, (int? Plain, int? Encrypted)>(StringComparer.Ordinal);
        var bundleExtensionUris = new Dictionary<(string Tag, int Id), (string Uri, bool Encrypted)>();
        var bundlePayloads = new Dictionary<(string Tag, int PayloadType),
            (MediaRtpPayloadMapping Mapping, HashSet<string>? WildcardFeedback, HashSet<string>? SpecificFeedback,
                (string? PacketTime, string? MaxPacketTime, string? FrameRate) Timing)>();
        var bundleOnlyIds = new HashSet<string>(StringComparer.Ordinal);
        var nativeRtp = mode is Mode.Rtp or Mode.Srtp;
        var readBundle = !nativeRtp;
        var sessionExtensionUris = new Dictionary<int, (string Uri, bool Encrypted)>();
        var mediaExtensionUris = new Dictionary<int, (string Uri, bool Encrypted)>();
        var hasSessionExtensions = false;
        ((int Id, string? Direction)? Plain, (int Id, string? Direction)? Encrypted) sessionMidExtensions = default;
        ((int Id, string? Direction)? Plain, (int Id, string? Direction)? Encrypted) mediaMidExtensions = default;
        var isAnswer = mode is Mode.WhipAnswer or Mode.WhepAnswer or Mode.WhepPlayerAnswer;
        var requiredBundleMuxTags = new HashSet<string>(StringComparer.Ordinal);
        var activeMuxMids = new HashSet<string>(StringComparer.Ordinal);
        string? mid = null;
        var bundleOnly = false;
        var explicitMediaDirection = false;
        MediaRtcpEndpoint? rtcp = null;
        var rtcpMux = false;
        var rtcpMuxOnly = false;
        (string? PacketTime, string? MaxPacketTime, string? FrameRate) timing = default;
        var requiredVideo = CodecEncoding(videoCodec);
        var requiredAudio = CodecEncoding(audioCodec);
        if (streamFormat == "rtp" && (videoCodec is not (null or "none") && requiredVideo is null ||
            audioCodec is not (null or "none") && requiredAudio is null))
        {
            throw new RegistryException(new("unsupported_operation", "/protocoloptions/sessiondescription",
                "The built-in SDP reader has no RTP mapping for a required codec."));
        }
        var hasVideo = false;
        var hasAudio = false;
        var hasTransportStream = false;
        while (!remaining.IsEmpty)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var newline = remaining.IndexOf('\n');
            var line = newline < 0 ? remaining : remaining[..newline];
            remaining = newline < 0 ? [] : remaining[(newline + 1)..];
            if (newline >= 0 && line.EndsWith("\r")) { line = line[..^1]; }
            if (line.Length < 2 || line[1] != '=' || line.ContainsAny('\0', '\r'))
            {
                throw Invalid("The SDP description contains a malformed field.");
            }
            if (firstLine && !line.SequenceEqual("v=0"))
            {
                throw Invalid("The SDP description must begin with v=0.");
            }
            firstLine = false;

            if (line.StartsWith("k=", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("a=key-mgmt:", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("a=crypto:", StringComparison.OrdinalIgnoreCase))
            {
                throw Invalid("A public SDP description must not contain SDP key or inline crypto fields.");
            }
            if (line.StartsWith("m=", StringComparison.Ordinal))
            {
                if (!hasMedia && sessionFilters.Count != 0)
                {
                    sessionFilterIndex = IndexSourceFilters(sessionFilters, cancellationToken);
                }
                CheckMappings();
                advertised.Clear();
                advertisedOrder.Clear();
                mapped.Clear();
                formatParameters.Clear();
                feedbackByPayload = null;
                timing = default;
                mediaExtensionUris.Clear();
                mediaMidExtensions = default;
                mediaConnections.Clear();
                mediaFilters.Clear();
                hasMedia = true;
                var fields = line[2..].ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (fields.Length < 4 || !TryPort(fields[1], out var port, out mediaSessionCount) ||
                    !fields[2].Split('/').Contains("RTP", StringComparer.Ordinal))
                {
                    throw Invalid("An RTP media section requires a media type, port, RTP profile and payload types.");
                }
                mediaKind = fields[0];
                profile = fields[2];
                mediaPort = port;
                mediaSectionIndex++;
                direction = sessionDirection ?? (true, true);
                mid = null;
                bundleOnly = false;
                explicitMediaDirection = false;
                rtcp = null;
                rtcpMux = false;
                rtcpMuxOnly = false;
                foreach (var field in fields.AsSpan(3))
                {
                    if (!TryPayloadType(field, out var payloadType) || !advertised.Add(payloadType))
                    {
                        throw Invalid("An RTP media section contains an invalid or duplicate payload type.");
                    }
                    advertisedOrder.Add(payloadType);
                }
            }
            else if (line.StartsWith("c=", StringComparison.Ordinal))
            {
                var connection = ParseConnection(line[2..]);
                if (nativeRtp) { allConnections.Add((connection.AddressType, AddressKey(connection.Host))); }
                if (hasMedia)
                {
                    mediaConnections.Add(connection);
                }
                else if (sessionConnection is not null)
                {
                    throw Invalid("The SDP session declares more than one connection field.");
                }
                else
                {
                    sessionConnection = connection;
                }
            }
            else if (nativeRtp && line.StartsWith("a=source-filter:", StringComparison.Ordinal))
            {
                (hasMedia ? mediaFilters : sessionFilters).Add(ParseSourceFilter(line[16..]));
            }
            else if (line.SequenceEqual("a=recvonly") || line.SequenceEqual("a=sendrecv") ||
                line.SequenceEqual("a=sendonly") || line.SequenceEqual("a=inactive"))
            {
                var send = line.SequenceEqual("a=sendonly") || line.SequenceEqual("a=sendrecv");
                var receive = line.SequenceEqual("a=recvonly") || line.SequenceEqual("a=sendrecv");
                if (hasMedia)
                {
                    if (explicitMediaDirection) { throw Invalid("The RTP media section repeats its direction."); }
                    direction = (send, receive);
                    explicitMediaDirection = true;
                }
                else
                {
                    if (sessionDirection.HasValue) { throw Invalid("The SDP session repeats its direction."); }
                    sessionDirection = (send, receive);
                }
            }
            else if (readBundle && line.StartsWith("a=group:BUNDLE", StringComparison.Ordinal) &&
                (line.Length == 14 || line[14] == ' '))
            {
                var members = line[14..].ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (hasMedia || members.Length == 0)
                {
                    throw Invalid("An SDP BUNDLE group requires unique session-level media identifiers.");
                }
                for (var index = 0; index < members.Length; index++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!bundleTagsByMember.TryAdd(members[index], (members[0], index)))
                    {
                        throw Invalid("An SDP BUNDLE group requires unique session-level media identifiers.");
                    }
                }
            }
            else if (readBundle && line.SequenceEqual("a=bundle-only"))
            {
                if (!hasMedia || bundleOnly) { throw Invalid("The bundle-only attribute may appear once per media section."); }
                bundleOnly = true;
            }
            else if (line.StartsWith("a=mid:", StringComparison.Ordinal))
            {
                var identifier = line[6..].ToString();
                if (!hasMedia || mid is not null || !IsMediaIdentifier(identifier) ||
                    !mediaIds.Add(identifier))
                {
                    throw Invalid("An SDP media identifier must be a unique nonempty media-level token.");
                }
                mid = identifier;
            }
            else if (line.StartsWith("a=rtcp:", StringComparison.Ordinal))
            {
                if (!hasMedia || rtcp is not null)
                {
                    throw Invalid("An explicit RTCP endpoint may appear once per media section.");
                }
                var text = line[7..];
                var separator = text.IndexOf(' ');
                if (!ushort.TryParse(separator < 0 ? text : text[..separator],
                        NumberStyles.None, CultureInfo.InvariantCulture, out var port) || port == 0)
                {
                    throw Invalid("An explicit RTCP endpoint requires a port between 1 and 65535.");
                }
                var connection = separator < 0 ? null : ParseConnection(text[(separator + 1)..], isRtcp: true);
                rtcp = new(port, connection);
            }
            else if (line.SequenceEqual("a=rtcp-mux"))
            {
                if (!hasMedia || rtcpMux)
                {
                    throw Invalid("The RTCP multiplexing attribute may appear once per media section.");
                }
                rtcpMux = true;
            }
            else if (line.SequenceEqual("a=rtcp-mux-only"))
            {
                if (!hasMedia || rtcpMuxOnly)
                {
                    throw Invalid("The RTCP mux-only attribute may appear once per media section.");
                }
                rtcpMuxOnly = true;
            }
            else if (line.StartsWith("a=rtpmap:", StringComparison.Ordinal))
            {
                var value = line[9..];
                var separator = value.IndexOf(' ');
                if (separator <= 0 || !TryPayloadType(value[..separator], out var payloadType) ||
                    !advertised.Contains(payloadType) || mapped.ContainsKey(payloadType))
                {
                    throw Invalid("An RTP mapping must name one advertised payload type exactly once in its media section.");
                }
                var mapping = value[(separator + 1)..].ToString().Split('/');
                if (mapping.Length is < 2 or > 3 || mapping[0].Length == 0 ||
                    mapping[0].Any(static c => char.IsWhiteSpace(c) || char.IsControl(c)) ||
                    !TryPositive(mapping[1], out var clock) || mapping.Length == 3 &&
                    (mapping[2].Length == 0 || mapping[2].Any(static c => char.IsWhiteSpace(c) || char.IsControl(c))))
                {
                    throw Invalid("An RTP mapping requires an encoding name and positive clock rate.");
                }
                mapped.Add(payloadType, new(mapping[0], clock, mapping.Length == 3 ? mapping[2] : null));
            }
            else if (line.StartsWith("a=fmtp:", StringComparison.Ordinal))
            {
                var value = line[7..];
                var separator = value.IndexOf(' ');
                if (separator <= 0 || !TryPayloadType(value[..separator], out var payloadType) ||
                    !advertised.Contains(payloadType) || value[(separator + 1)..].Trim().IsEmpty ||
                    !formatParameters.TryAdd(payloadType, value[(separator + 1)..].ToString()))
                {
                    throw Invalid("RTP format parameters must name one advertised payload type exactly once in its media section.");
                }
            }
            else if (readBundle && line.StartsWith("a=extmap:", StringComparison.Ordinal))
            {
                if (hasMedia && hasSessionExtensions)
                {
                    throw Invalid("RTP header extension mappings cannot mix session and media levels.");
                }
                hasSessionExtensions |= !hasMedia;
                var extensionUris = hasMedia ? mediaExtensionUris : sessionExtensionUris;
                var fields = line[9..].ToString().Split(' ', 4, StringSplitOptions.RemoveEmptyEntries);
                var identifier = fields.Length == 0 ? [] : fields[0].Split('/', 2);
                var directionToken = identifier.Length == 2 ? identifier[1] : null;
                if (fields.Length < 2 || !TryPositive(identifier[0], out var id) ||
                    directionToken is not (null or "sendrecv" or "sendonly" or "recvonly" or "inactive") ||
                    id is (< 1 or > 256) and (< 4096 or > 4351))
                {
                    throw Invalid("An RTP header extension requires a valid identifier, optional direction, and extension URI.");
                }
                const string midUri = "urn:ietf:params:rtp-hdrext:sdes:mid";
                var encrypted = fields[1] == "urn:ietf:params:rtp-hdrext:encrypt";
                if (encrypted && fields.Length < 3)
                {
                    throw Invalid("An encrypted RTP header extension requires the wrapped extension URI.");
                }
                var extensionUri = encrypted ? fields[2] : fields[1];
                if (id <= 256 && !extensionUris.TryAdd(id, (extensionUri, encrypted)))
                {
                    throw Invalid("An RTP header extension identifier cannot repeat in the same section.");
                }
                if (extensionUri == midUri)
                {
                    ref var extensions = ref (hasMedia ? ref mediaMidExtensions : ref sessionMidExtensions);
                    ref var midExtension = ref (encrypted ? ref extensions.Encrypted : ref extensions.Plain);
                    if (id > 255 || midExtension is not null)
                    {
                        throw Invalid("An RTP MID header extension requires one usable identifier per section.");
                    }
                    midExtension = (id, directionToken);
                }
            }
            else if (readBundle && line.StartsWith("a=ptime:", StringComparison.Ordinal))
            {
                ReadTiming(line[8..], ref timing.PacketTime);
            }
            else if (readBundle && line.StartsWith("a=maxptime:", StringComparison.Ordinal))
            {
                ReadTiming(line[11..], ref timing.MaxPacketTime);
            }
            else if (readBundle && line.StartsWith("a=framerate:", StringComparison.Ordinal))
            {
                ReadTiming(line[12..], ref timing.FrameRate);
            }
            else if (readBundle && line.StartsWith("a=rtcp-fb:", StringComparison.Ordinal))
            {
                var value = line[10..];
                var separator = value.IndexOf(' ');
                var payloadType = allPayloads;
                if (!hasMedia || separator <= 0 ||
                    (!value[..separator].SequenceEqual("*") &&
                        (!TryPayloadType(value[..separator], out payloadType) || !advertised.Contains(payloadType))) ||
                    value[(separator + 1)..].Trim().IsEmpty)
                {
                    throw Invalid("RTCP feedback requires an advertised payload type or wildcard and a feedback value.");
                }
                feedbackByPayload ??= new();
                if (!feedbackByPayload.TryGetValue(payloadType, out var feedback))
                {
                    feedbackByPayload.Add(payloadType, feedback = new(StringComparer.Ordinal));
                }
                feedback.Add(value[(separator + 1)..].Trim().ToString());
            }
        }
        if (!hasMedia) { throw Invalid("The SDP description has no RTP media section."); }
        CheckMappings();
        if (sessionFilterIndex is not null)
        {
            _ = MatchSourceFilters(sessionFilterIndex, sessionFilters, allConnections, requireEveryFilter: true, cancellationToken);
        }
        foreach (var member in bundleOnlyIds)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!bundleTagsByMember.TryGetValue(member, out var bundle) ||
                bundle.Tag is not { } tag || tag == member || !activeMediaIds.Contains(tag))
            {
                throw Invalid("A bundle-only section requires a different enabled BUNDLE transport section.");
            }
        }
        foreach (var tag in requiredBundleMuxTags)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!activeMuxMids.Contains(tag))
            {
                throw Invalid("The enabled BUNDLE transport section in an SDP answer must confirm RTCP multiplexing.");
            }
        }
        foreach (var member in bundleTagsByMember.Keys)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!mediaIds.Contains(member))
            {
                throw Invalid("An SDP BUNDLE group names an unknown media identifier.");
            }
            if (isAnswer && !activeMediaIds.Contains(member) && !bundleOnlyIds.Contains(member))
            {
                throw Invalid("An SDP answer must remove rejected media from its BUNDLE group.");
            }
        }
        if (streamFormat == "rtp-mpegts" && !hasTransportStream)
        {
            throw Invalid("The SDP has no receiving MPEG-TS RTP payload mapping.");
        }
        if (streamFormat == "rtp" && (requiredVideo is not null && !hasVideo || requiredAudio is not null && !hasAudio))
        {
            throw Invalid("The SDP has no receiving RTP payload mapping for an effective producer codec.");
        }
        return result.AsReadOnly();

        void ReadTiming(ReadOnlySpan<char> value, ref string? destination)
        {
            var dot = value.IndexOf('.');
            var whole = dot < 0 ? value : value[..dot];
            var fraction = dot < 0 ? [] : value[(dot + 1)..];
            if (!hasMedia || destination is not null || whole.IsEmpty ||
                whole.ContainsAnyExceptInRange('0', '9') || whole[0] == '0' && (whole.Length != 1 || dot < 0) ||
                dot >= 0 && (fraction.IsEmpty || fraction[^1] == '0' || fraction.ContainsAnyExceptInRange('0', '9')))
            {
                throw Invalid("Each RTP timing attribute requires one positive SDP number per media section.");
            }
            destination = value.ToString();
        }

        void CheckMappings()
        {
            if (mediaKind is null || profile is null) { return; }
            var bundle = mid is null ? default : bundleTagsByMember.GetValueOrDefault(mid);
            var bundleTag = bundle.Tag;
            if (rtcpMuxOnly && isAnswer && (mediaPort == 0 || bundleTag is null || mid != bundleTag))
            {
                throw Invalid("An SDP answer may use RTCP mux-only only on its enabled BUNDLE transport section.");
            }
            var connections = mediaConnections.Count != 0
                ? Array.AsReadOnly(mediaConnections.ToArray())
                : sessionConnection is { } connection ? Array.AsReadOnly(new[] { connection }) : null;
            if (mediaPort != 0 && connections is null)
            {
                throw Invalid("An enabled RTP media section requires a media or session connection field.");
            }
            if (rtcpMuxOnly && (!rtcpMux || mediaPort != 0 && rtcp is { } control &&
                (control.Port != mediaPort || control.Connection is { } controlAddress &&
                    (connections is null || !connections.Any(item => item.AddressType == controlAddress.AddressType &&
                        AddressKey(item.Host) == AddressKey(controlAddress.Host))))))
            {
                throw Invalid("The RTCP mux-only attribute requires rtcp-mux and an explicit RTCP endpoint must match RTP.");
            }
            IReadOnlyList<MediaRtpSourceFilter> sourceFilters = [];
            var useMediaFilters = mediaFilters.Count != 0;
            var filterIndex = useMediaFilters ? IndexSourceFilters(mediaFilters, cancellationToken) : sessionFilterIndex;
            if (filterIndex is not null)
            {
                sourceFilters = MatchSourceFilters(filterIndex, useMediaFilters ? mediaFilters : sessionFilters,
                    connections?.Select(static connection => (connection.AddressType, AddressKey(connection.Host))) ?? [],
                    requireEveryFilter: useMediaFilters, cancellationToken);
            }
            if (mediaPort != 0 && mid is not null) { activeMediaIds.Add(mid); }
            if (bundleOnly)
            {
                if (mediaPort != 0 || mid is null)
                {
                    throw Invalid("A bundle-only section requires port zero and a media identifier.");
                }
                bundleOnlyIds.Add(mid);
            }
            var enabled = mediaPort != 0 || bundleOnly;
            if (enabled && bundleTag is not null && !bundleProfiles.TryAdd(bundleTag, profile) &&
                bundleProfiles[bundleTag] != profile)
            {
                throw Invalid("RTP media sections within a BUNDLE group must use the same transport profile.");
            }
            (int? Plain, int? Encrypted) bundleMidExtension = default;
            if (enabled && bundleTag is not null)
            {
                var requiredDirection = mode is Mode.WhipOffer or Mode.WhepCounterOffer or Mode.WhepAnswer
                    ? "sendonly" : "recvonly";
                var extensions = hasSessionExtensions ? sessionMidExtensions : mediaMidExtensions;
                bundleMidExtension = (ActiveMidExtension(extensions.Plain, requiredDirection),
                    ActiveMidExtension(extensions.Encrypted, requiredDirection));
                if (bundleMidExtension == (null, null))
                {
                    throw Invalid("Each enabled RTP section in a BUNDLE group requires an active RTP MID header extension.");
                }
                if (isAnswer && bundleMidExtension is (not null, not null))
                {
                    throw Invalid("An SDP answer cannot enable both encrypted and unencrypted RTP MID header extensions.");
                }
                if (!bundleMidExtensions.TryAdd(bundleTag, bundleMidExtension) &&
                    bundleMidExtensions[bundleTag] != bundleMidExtension)
                {
                    throw Invalid("RTP sections within a BUNDLE group must agree on the RTP MID header extension identifier and encryption.");
                }
                if (!hasSessionExtensions)
                {
                    foreach (var (id, identity) in mediaExtensionUris)
                    {
                        var key = (bundleTag, id);
                        if (!bundleExtensionUris.TryAdd(key, identity) && bundleExtensionUris[key] != identity)
                        {
                            throw Invalid("An RTP header extension identifier must identify the same extension within a BUNDLE group.");
                        }
                    }
                }
            }
            if (!isAnswer && mediaPort != 0 && bundleTag is not null && !rtcpMux)
            {
                throw Invalid("An enabled non-bundle-only media section in a BUNDLE offer must advertise RTCP multiplexing.");
            }
            if (isAnswer && enabled && bundleTag is not null) { requiredBundleMuxTags.Add(bundleTag); }
            if (isAnswer && mediaPort != 0 && mid is not null && rtcpMux) { activeMuxMids.Add(mid); }
            if (enabled && (bundleTag is not null || rtcpMux && (rtcpMuxOnly || isAnswer || nativeRtp)) &&
                advertised.Any(static payloadType => !MediaRtcp.IsMultiplexableRtpPayloadType(payloadType)))
            {
                throw Invalid("Multiplexed RTP and RTCP cannot use RTP payload types 64 through 95.");
            }
            var canReceive = enabled && direction.Receives;
            if (mode == Mode.WhipOffer && enabled && !direction.Sends)
            {
                throw Invalid("The WHIP offer must use sendonly or sendrecv for enabled RTP media.");
            }
            if (mode == Mode.WhipAnswer && enabled)
            {
                if (direction != (false, true))
                {
                    throw Invalid("The WHIP answer must use recvonly for enabled RTP media.");
                }
            }
            if (enabled && mode is Mode.WhepAnswer or Mode.WhepCounterOffer)
            {
                if (!direction.Sends || mode == Mode.WhepAnswer && direction.Receives)
                {
                    throw Invalid(mode == Mode.WhepAnswer
                        ? "The WHEP answer must use sendonly for enabled RTP media."
                        : "The WHEP counter-offer must use sendonly or sendrecv for enabled RTP media.");
                }
            }
            if (enabled && mode is Mode.WhepPlayerOffer or Mode.WhepPlayerAnswer)
            {
                if (!direction.Receives || mode == Mode.WhepPlayerAnswer && direction.Sends)
                {
                    throw Invalid(mode == Mode.WhepPlayerAnswer
                        ? "The WHEP player answer must use recvonly for enabled RTP media."
                        : "The WHEP player offer must use recvonly or sendrecv for enabled RTP media.");
                }
            }
            if (enabled && mode == Mode.Srtp && profile is not ("RTP/SAVP" or "RTP/SAVPF"))
            {
                throw Invalid("Every enabled media section requires an SRTP profile for this session.");
            }
            if (enabled && !nativeRtp &&
                profile is not ("UDP/TLS/RTP/SAVP" or "UDP/TLS/RTP/SAVPF" or "TCP/DTLS/RTP/SAVP" or "TCP/DTLS/RTP/SAVPF"))
            {
                throw Invalid("Enabled WebRTC media must use a DTLS-SRTP profile.");
            }
            if (advertised.Any(payloadType => payloadType >= 96 && !mapped.ContainsKey(payloadType)))
            {
                throw Invalid("A dynamic RTP payload type has no explicit mapping in its media section.");
            }
            foreach (var (payloadType, mapping) in mapped)
            {
                if ((mapping.Encoding.Equals("H264", StringComparison.OrdinalIgnoreCase) ||
                    mapping.Encoding.Equals("MP2T", StringComparison.OrdinalIgnoreCase)) && mapping.ClockRate != 90_000 ||
                    mapping.Encoding.Equals("opus", StringComparison.OrdinalIgnoreCase) &&
                    (mapping.ClockRate != 48_000 || mapping.Parameters != "2"))
                {
                    throw Invalid("The RTP mapping does not use the clock rate or encoding parameters defined for its codec.");
                }
                if (mapping.Encoding.Equals("H264", StringComparison.OrdinalIgnoreCase) &&
                    formatParameters.TryGetValue(payloadType, out var parameters))
                {
                    ValidateH264Parameters(parameters);
                }
            }
            foreach (var payloadType in advertisedOrder)
            {
                if (!mapped.TryGetValue(payloadType, out var mapping))
                {
                    if (profile is not ("RTP/AVP" or "RTP/AVPF" or "RTP/SAVP" or "RTP/SAVPF")) { continue; }
                    PayloadMapping? known = (mediaKind, payloadType) switch
                    {
                        ("audio", 0) => new("PCMU", 8_000, "1"),
                        ("audio", 8) => new("PCMA", 8_000, "1"),
                        ("audio" or "video", 33) => new("MP2T", 90_000, null),
                        _ => null
                    };
                    if (known is not { } knownMapping)
                    {
                        if (enabled && mode == Mode.Srtp) { throw Invalid("The protected RTP payload mapping is unknown."); }
                        continue;
                    }
                    mapping = knownMapping;
                }
                var payload = new MediaRtpPayloadMapping(mediaSectionIndex, mediaKind, mediaPort, profile, canReceive, payloadType,
                    mapping.Encoding, mapping.ClockRate, mapping.Parameters, formatParameters.GetValueOrDefault(payloadType))
                {
                    Connections = connections is null ? [] : connections,
                    RtpSessionCount = mediaSessionCount,
                    SourceFilters = sourceFilters,
                    Mid = mid,
                    CanSend = enabled && direction.Sends,
                    IsBundleOnly = bundleOnly,
                    Rtcp = rtcp,
                    AdvertisesRtcpMultiplexing = rtcpMux,
                    RequiresRtcpMultiplexing = rtcpMuxOnly,
                    BundleTransportMid = bundleTag,
                    BundleMemberOrder = bundle.Order,
                    BundleMidExtensions = bundleMidExtension
                };
                if (enabled && bundleTag is not null)
                {
                    var wildcard = feedbackByPayload?.GetValueOrDefault(allPayloads);
                    var specific = feedbackByPayload?.GetValueOrDefault(payloadType);
                    var key = (bundleTag, payloadType);
                    if (!bundlePayloads.TryAdd(key, (payload, wildcard, specific, timing)))
                    {
                        var previous = bundlePayloads[key];
                        if (!SameBundledPayloadConfiguration(previous.Mapping, payload))
                        {
                            throw Invalid("One RTP payload type cannot describe different codec configurations within a BUNDLE group.");
                        }
                        if (!ContainsFeedback(wildcard, specific, previous.WildcardFeedback, previous.SpecificFeedback) ||
                            !ContainsFeedback(previous.WildcardFeedback, previous.SpecificFeedback, wildcard, specific))
                        {
                            throw Invalid("One RTP payload type must have matching RTCP feedback within a BUNDLE group.");
                        }
                        if (previous.Timing != timing)
                        {
                            throw Invalid("One RTP payload type must have matching RTP timing attributes within a BUNDLE group.");
                        }
                    }
                }
                result.Add(payload);
                if (!canReceive) { continue; }
                hasVideo |= mediaKind == "video" && mapping.Encoding.Equals(requiredVideo, StringComparison.OrdinalIgnoreCase);
                hasAudio |= mediaKind == "audio" && mapping.Encoding.Equals(requiredAudio, StringComparison.OrdinalIgnoreCase);
                hasTransportStream |= mapping.Encoding.Equals("MP2T", StringComparison.OrdinalIgnoreCase);
            }
        }
    }

    internal static bool IsMediaIdentifier(string identifier) =>
        identifier.Length != 0 && identifier.All(static value => char.IsAsciiLetterOrDigit(value) ||
            value is '!' or >= '#' and <= '\'' or '*' or '+' or '-' or '.' or >= '^' and <= '~');

    private static MediaRtpSourceFilter ParseSourceFilter(ReadOnlySpan<char> text)
    {
        var fields = text.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length < 5 || fields[0] is not ("incl" or "excl") ||
            fields[1] != "IN" || fields[2] is not ("IP4" or "IP6" or "*") ||
            fields[3] != "*" && !ValidFilterHost(fields[3], fields[2], source: false))
        {
            throw Invalid("The SDP source-filter requires a mode, address type, destination and source list.");
        }
        var sources = fields[4..];
        foreach (var source in sources)
        {
            if (!ValidFilterHost(source, fields[2], source: true))
            {
                throw Invalid("An SDP source-filter source must be a unicast address or a DNS name in its declared family.");
            }
        }
        return new(fields[0] == "incl", fields[2], fields[3], Array.AsReadOnly(sources));
    }

    private static bool ValidFilterHost(string host, string addressType, bool source)
    {
        if (!IPAddress.TryParse(host, out var address)) { return Uri.CheckHostName(host) == UriHostNameType.Dns; }
        var ipv4 = address.AddressFamily == AddressFamily.InterNetwork;
        if (addressType != (ipv4 ? "IP4" : "IP6") ||
            Uri.CheckHostName(host) != (ipv4 ? UriHostNameType.IPv4 : UriHostNameType.IPv6) ||
            host.AsSpan().ContainsAny('[', ']', '%'))
        {
            return false;
        }
        return !source || (ipv4 ? address.GetAddressBytes()[0] is not (>= 224 and <= 239) &&
            !address.Equals(IPAddress.Any) && !address.Equals(IPAddress.Broadcast) :
            !address.IsIPv6Multicast && !address.Equals(IPAddress.IPv6Any));
    }

    private static string AddressKey(string host) =>
        IPAddress.TryParse(host, out var address) ? address.ToString() : host.TrimEnd('.').ToUpperInvariant();

    private static Dictionary<(string AddressType, string Host), int> IndexSourceFilters(
        List<MediaRtpSourceFilter> filters, CancellationToken cancellationToken)
    {
        var index = new Dictionary<(string AddressType, string Host), int>();
        for (var i = 0; i < filters.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var filter = filters[i];
            if (!index.TryAdd((filter.AddressType, AddressKey(filter.Destination)), i))
            {
                throw Invalid("SDP source filters must not cover the same destination in the same scope.");
            }
        }
        return index;
    }

    private static ReadOnlyCollection<MediaRtpSourceFilter> MatchSourceFilters(
        Dictionary<(string AddressType, string Host), int> index, List<MediaRtpSourceFilter> filters,
        IEnumerable<(string AddressType, string Host)> connections, bool requireEveryFilter, CancellationToken cancellationToken)
    {
        var matched = new SortedSet<int>();
        foreach (var (family, host) in connections)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var match = -1;
            Add(family, host);
            Add(family, "*");
            Add("*", host);
            Add("*", "*");
            if (match >= 0) { matched.Add(match); }

            void Add(string type, string key)
            {
                if (!index.TryGetValue((type, key), out var candidate)) { return; }
                if (match >= 0)
                {
                    throw Invalid("SDP source filters must not cover the same destination in the same scope.");
                }
                match = candidate;
            }
        }
        if (requireEveryFilter && matched.Count != index.Count)
        {
            throw Invalid("An SDP source-filter destination does not match a connection.");
        }
        return Array.AsReadOnly(matched.Select(i => filters[i]).ToArray());
    }

    private static bool TryPayloadType(ReadOnlySpan<char> value, out int payloadType) =>
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out payloadType) && payloadType is >= 0 and <= 127;

    private static bool TryPositive(string value, out int number) =>
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out number) && number > 0;

    private static MediaRtpConnection ParseConnection(ReadOnlySpan<char> text, bool isRtcp = false)
    {
        var fields = text.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (fields is not ["IN", "IP4" or "IP6", _])
        {
            throw Invalid("An RTP connection must declare an Internet IP4 or IP6 address.");
        }
        var address = fields[2].Split('/');
        var host = address[0];
        var ipv4 = fields[1] == "IP4";
        var hostKind = Uri.CheckHostName(host);
        if (IPAddress.TryParse(host, out var ip))
        {
            if (ip.AddressFamily != (ipv4 ? AddressFamily.InterNetwork : AddressFamily.InterNetworkV6) ||
                hostKind != (ipv4 ? UriHostNameType.IPv4 : UriHostNameType.IPv6) ||
                host.AsSpan().ContainsAny('[', ']', '%'))
            {
                throw Invalid("The SDP connection address must match its declared address type.");
            }
            var multicast = ipv4 ? ip.GetAddressBytes()[0] is >= 224 and <= 239 : ip.IsIPv6Multicast;
            if (isRtcp && address.Length != 1)
            {
                throw Invalid("An explicit RTCP address must not include multicast TTL or count.");
            }
            if (isRtcp) { return new(fields[1], host, null, null); }
            if (multicast)
            {
                byte? ttl = null;
                if (ipv4)
                {
                    if (address.Length is < 2 or > 3 ||
                        !byte.TryParse(address[1], NumberStyles.None, CultureInfo.InvariantCulture, out var parsedTtl))
                    {
                        throw Invalid("An IPv4 multicast SDP connection requires a valid TTL.");
                    }
                    ttl = parsedTtl;
                }
                var countIndex = ipv4 ? 2 : 1;
                if (address.Length == countIndex) { return new(fields[1], host, ttl, null); }
                if (address.Length == countIndex + 1 && TryPositive(address[countIndex], out var count))
                {
                    return new(fields[1], host, ttl, count);
                }
                throw Invalid("The SDP multicast address count is invalid.");
            }
        }
        else if (hostKind != UriHostNameType.Dns)
        {
            throw Invalid("The SDP connection address is not a valid IP address or DNS name.");
        }
        if (address.Length != 1)
        {
            throw Invalid("An SDP connection without a multicast IP address must not include multicast parameters.");
        }
        return new(fields[1], host, null, null);
    }

    private static bool TryPort(string value, out ushort port, out int? sessionCount)
    {
        sessionCount = null;
        var slash = value.IndexOf('/');
        if (!ushort.TryParse(value.AsSpan(0, slash < 0 ? value.Length : slash),
            NumberStyles.None, CultureInfo.InvariantCulture, out port))
        {
            return false;
        }
        if (slash < 0) { return true; }
        if (!TryPositive(value[(slash + 1)..], out var count)) { return false; }
        sessionCount = count;
        return true;
    }

    private static int? ActiveMidExtension((int Id, string? Direction)? extension, string requiredDirection) =>
        extension is { } value && (value.Direction is null or "sendrecv" || value.Direction == requiredDirection)
            ? value.Id : null;

    private static bool ContainsFeedback(HashSet<string>? wildcard, HashSet<string>? specific,
        HashSet<string>? otherWildcard, HashSet<string>? otherSpecific)
    {
        return (otherWildcard is null || otherWildcard.All(Contains)) &&
            (otherSpecific is null || otherSpecific.All(Contains));

        bool Contains(string value) => wildcard?.Contains(value) == true || specific?.Contains(value) == true;
    }

    private static bool SameBundledPayloadConfiguration(MediaRtpPayloadMapping first, MediaRtpPayloadMapping second) =>
        first.MediaKind == second.MediaKind &&
        first.Encoding.Equals(second.Encoding, StringComparison.OrdinalIgnoreCase) &&
        first.ClockRate == second.ClockRate &&
        EncodingParameters(first) == EncodingParameters(second) &&
        SameBundledFormatParameters(first, second);

    private static bool SameBundledFormatParameters(MediaRtpPayloadMapping first, MediaRtpPayloadMapping second)
    {
        var firstParameters = first.FormatParameters;
        var secondParameters = second.FormatParameters;
        if (firstParameters == secondParameters) { return true; }
        if (!first.Encoding.Equals("H264", StringComparison.OrdinalIgnoreCase))
        {
            return firstParameters?.Trim() == secondParameters?.Trim();
        }

        var firstAdditional = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var secondAdditional = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        return H264Configuration(first, firstAdditional) == H264Configuration(second, secondAdditional) &&
            firstAdditional.Count == secondAdditional.Count &&
            firstAdditional.All(parameter => secondAdditional.TryGetValue(parameter.Key, out var value) && value == parameter.Value);
    }

    private static string? EncodingParameters(MediaRtpPayloadMapping mapping) =>
        mapping.EncodingParameters ?? (mapping.MediaKind == "audio" ? "1" : null);

    private static int H264PacketizationMode(MediaRtpPayloadMapping mapping) => H264Configuration(mapping).PacketizationMode;

    private static (int PacketizationMode, uint ProfileLevelId) H264Configuration(
        MediaRtpPayloadMapping mapping, Dictionary<string, string>? additional = null) =>
        mapping.Encoding.Equals("H264", StringComparison.OrdinalIgnoreCase) && mapping.FormatParameters is { } parameters
            ? ReadH264Parameters(parameters, additional) : (0, DefaultH264ProfileLevelId);

    private const uint DefaultH264ProfileLevelId = 0x42000a;

    internal static int ValidateH264Parameters(string parameters) => ReadH264Parameters(parameters).PacketizationMode;

    internal static int ValidateAacHighBitRate(MediaRtpPayloadMapping mapping, ReadOnlySpan<byte> audioSpecificConfig,
        byte? profileLevelId)
    {
        if (mapping.FormatParameters is not { Length: > 0 and <= MaximumDescriptionLength } text ||
            audioSpecificConfig.Length != 2)
        {
            throw Invalid("AAC-hbr needs a receiving format declaration and a two-byte AAC-LC AudioSpecificConfig.");
        }
        var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in text.Split(';'))
        {
            var separator = item.IndexOf('=');
            if (separator <= 0 || !fields.TryAdd(item[..separator].Trim(), item[(separator + 1)..].Trim()))
            {
                throw Invalid("An AAC format parameter is malformed or repeated.");
            }
        }
        if (!string.Equals(fields.GetValueOrDefault("mode"), "AAC-hbr", StringComparison.OrdinalIgnoreCase) ||
            fields.GetValueOrDefault("sizelength") != "13" || fields.GetValueOrDefault("indexlength") != "3" ||
            fields.GetValueOrDefault("indexdeltalength") != "3" ||
            fields.GetValueOrDefault("streamtype") is not (null or "5") ||
            fields.TryGetValue("profile-level-id", out var level) && level != profileLevelId?.ToString(CultureInfo.InvariantCulture) ||
            !string.Equals(fields.GetValueOrDefault("config"), Convert.ToHexString(audioSpecificConfig), StringComparison.OrdinalIgnoreCase))
        {
            throw Invalid("The receiving AAC-hbr format does not match the encoder configuration.");
        }
        foreach (var name in fields.Keys)
        {
            if (name.ToLowerInvariant() is not ("mode" or "sizelength" or "indexlength" or "indexdeltalength" or
                "streamtype" or "config" or "profile-level-id"))
            {
                throw new NotSupportedException("The packetizer does not implement this AAC format parameter.");
            }
        }
        ReadOnlySpan<int> rates = [96000, 88200, 64000, 48000, 44100, 32000, 24000, 22050, 16000, 12000, 11025, 8000, 7350];
        var config = System.Buffers.Binary.BinaryPrimitives.ReadUInt16BigEndian(audioSpecificConfig);
        var frequency = (config >> 7) & 15;
        var channels = (config >> 3) & 15;
        if (config >> 11 != 2 || (config & 7) != 0 || frequency >= rates.Length ||
            channels is not (1 or 2) || (mapping.EncodingParameters ?? "1") != channels.ToString(CultureInfo.InvariantCulture))
        {
            throw Invalid("The AAC-LC object type, frame size, sampling rate or channel count is not supported by this mapping.");
        }
        return rates[frequency];
    }

    private static (int PacketizationMode, uint ProfileLevelId) ReadH264Parameters(
        string parameters, Dictionary<string, string>? additional = null)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var mode = 0;
        var profileLevel = DefaultH264ProfileLevelId;
        foreach (var parameter in parameters.Split(';'))
        {
            var separator = parameter.IndexOf('=');
            if (separator < 1)
            {
                throw Invalid("The H.264 format parameter must have a name and value.");
            }
            var name = parameter[..separator].Trim();
            var value = parameter[(separator + 1)..].Trim();
            if (name.Length == 0 || value.Length == 0 || !names.Add(name))
            {
                throw Invalid("H.264 format parameters must be nonempty and must not repeat.");
            }
            if (name.Equals("packetization-mode", StringComparison.OrdinalIgnoreCase) && value is not ("0" or "1" or "2") ||
                name.Equals("profile-level-id", StringComparison.OrdinalIgnoreCase) &&
                (value.Length != 6 || !value.All(char.IsAsciiHexDigit)))
            {
                throw Invalid("The H.264 packetization-mode or profile-level-id format parameter is invalid.");
            }
            if (name.Equals("packetization-mode", StringComparison.OrdinalIgnoreCase)) { mode = value[0] - '0'; }
            else if (name.Equals("profile-level-id", StringComparison.OrdinalIgnoreCase))
            {
                profileLevel = uint.Parse(value, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture);
            }
            else
            {
                additional?.Add(name, value);
            }
        }
        return (mode, profileLevel);
    }

    private static string? CodecEncoding(string? codec) => codec switch
    {
        "H264" or "H265" or "VP8" or "VP9" or "AV1" or "Opus" or "PCMA" or "PCMU" => codec,
        "AAC" => "MPEG4-GENERIC",
        _ => null
    };

    private static RegistryException Invalid(string message) =>
        new(new("invalid_attribute", "/protocoloptions/sessiondescription", message));

    private readonly record struct PayloadMapping(string Encoding, int ClockRate, string? Parameters);
}
