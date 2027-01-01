// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Buffers.Binary;
using System.Collections.Frozen;
using System.Net;
using System.Text.Json;
using static XRegistry.Models.EndpointTemplateExpansion;

namespace XRegistry.Models;

/// <summary>Effective encoder and carriage requirements. A null codec means no stream of that kind.</summary>
public sealed record MediaProducerInput(string Protocol, string StreamFormat, string? VideoCodec, string? AudioCodec);

/// <summary>A trusted connector for one external WebRTC signaling revision or one extension protocol and direction.</summary>
/// <remarks>The connector defines entry semantics, supported options, authentication, protected transport,
/// negotiation and teardown. It must check each subsequent destination independently and release partial
/// sessions on failure. The caller disposes a successfully returned session.</remarks>
public interface IMediaSessionMapping<TSession> where TSession : class, IAsyncDisposable
{
    /// <summary>The exact protocol selector, including any revision.</summary>
    string Protocol { get; }
    /// <summary>The supported direction, producer or consumer.</summary>
    string Usage { get; }
    /// <summary>The exact HTTPS signaling specification identifier for external WebRTC, otherwise null.</summary>
    string? SignalingReference { get; }
    /// <summary>Checks mapping-specific requirements and opens the authorized entry under the connector's policy.</summary>
    ValueTask<TSession> OpenAsync(EndpointDefinition endpoint, Uri entry, CancellationToken cancellationToken);
}

/// <summary>An authored Endpoint definition and its independently owned, consumer-resolved metadata.</summary>
public sealed class EndpointDefinition
{
    private readonly FrozenDictionary<string, EndpointDefinitionMessage[]> _messageIndex;
    private readonly FrozenSet<string> _unresolvedMessageGroups;

    private EndpointDefinition(RegistryJson authored, RegistryJson resolved, string? subscriptionFilter,
        EndpointDefinitionEvaluation evaluation)
    {
        Authored = authored;
        Resolved = resolved;
        MqttSubscriptionFilter = subscriptionFilter;
        DeferredChecks = evaluation.DeferredChecks.AsReadOnly();
        Messages = evaluation.Messages.AsReadOnly();
        _unresolvedMessageGroups = evaluation.UnresolvedMessageGroups.ToFrozenSet(StringComparer.Ordinal);
        _messageIndex = Messages.GroupBy(static message => message.MessageId, StringComparer.Ordinal)
            .ToFrozenDictionary(static group => group.Key, static group => group.ToArray(), StringComparer.Ordinal);
    }

    /// <summary>Gets the original metadata, without substitution or default injection.</summary>
    public RegistryJson Authored { get; }

    /// <summary>Gets metadata with protocol-option placeholders resolved.</summary>
    public RegistryJson Resolved { get; }

    /// <summary>Gets the canonical predefined protocol, the authored extension selector, or null when unspecified.</summary>
    public string? Protocol => EndpointDefinitionSemantics.Protocol(Resolved.RootElement);

    /// <summary>Gets the declared deployment flag or its normative true default; this is not a liveness claim.</summary>
    public bool IsDeployed => GetProtocolOption("deployed").GetBoolean();

    /// <summary>Gets the MQTT subscription filter, including a literal shared-group prefix, or null when not declared.</summary>
    public string? MqttSubscriptionFilter { get; }

    /// <summary>Gets obligations requiring external configuration, protocol-extension knowledge, or runtime evidence.</summary>
    public IReadOnlyList<RegistryDiagnostic> DeferredChecks { get; }

    /// <summary>Gets immutable Message candidates from inline and explicitly supplied referenced collections.</summary>
    public IReadOnlyList<EndpointDefinitionMessage> Messages { get; }

    /// <summary>Checks each declared alternative with host policy and returns the first supported one.</summary>
    /// <remarks>The evaluator must verify configuration sufficiency, including provider-specific extensions,
    /// independently of runtime credentials. Undefined means no alternatives were supplied, not permission
    /// to send anonymously. No discovery request is made.</remarks>
    public JsonElement SelectAuthorization(Func<JsonElement, EndpointAuthorizationDecision> evaluate,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(evaluate);
        cancellationToken.ThrowIfCancellationRequested();
        var alternatives = GetProtocolOption("authorization");
        if (alternatives.ValueKind == JsonValueKind.Undefined || alternatives.GetArrayLength() == 0) { return default; }
        JsonElement selected = default;
        var index = 0;
        foreach (var option in alternatives.EnumerateArray())
        {
            var decision = evaluate(option);
            cancellationToken.ThrowIfCancellationRequested();
            switch (decision)
            {
                case EndpointAuthorizationDecision.Supported:
                    if (selected.ValueKind == JsonValueKind.Undefined) { selected = option; }
                    break;
                case EndpointAuthorizationDecision.Unsupported:
                    break;
                case EndpointAuthorizationDecision.Invalid:
                    throw Error("invalid_attribute", "/protocoloptions/authorization/" + index.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        "The alternative must identify an authorization mechanism and provider without unrelated data.");
                default:
                    throw new InvalidOperationException("The authorization evaluator returned an unknown decision.");
            }
            index++;
        }
        return selected.ValueKind != JsonValueKind.Undefined ? selected :
            throw Error("unsupported_operation", "/protocoloptions/authorization", "No authorization alternative is supported.");
    }

    /// <summary>Selects an exact Message ID without fetching, inheritance, or runtime-message inference.</summary>
    /// <remarks>
    /// Null searches the complete combined set; an empty Group reference selects the inline collection.
    /// Any other reference selects that exact supplied Group. Ambiguous, missing, and incomplete selections fail explicitly.
    /// </remarks>
    public EndpointDefinitionMessage SelectMessage(string messageId, string? groupReference = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrEmpty(messageId);
        if (groupReference is null ? _unresolvedMessageGroups.Count != 0 : _unresolvedMessageGroups.Contains(groupReference))
        {
            throw Error("message_selection_incomplete", "/messagegroups", "The requested message set includes an unresolved collection.");
        }
        EndpointDefinitionMessage? selected = null;
        if (_messageIndex.TryGetValue(messageId, out var candidates))
        {
            foreach (var candidate in candidates)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (groupReference is not null && !string.Equals(groupReference, candidate.GroupReference, StringComparison.Ordinal))
                {
                    continue;
                }
                if (selected is not null)
                {
                    throw Error("ambiguous_message", "/messages", "The Message ID occurs in more than one collection; select an explicit Group reference.");
                }
                selected = candidate;
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
        return selected ?? throw Error("message_not_found", "/messages", "The requested Message ID does not exist in the selected complete set.");
    }

    /// <summary>Checks a producer's selected Message, representation type and payload before the host sends it.</summary>
    /// <remarks>Materialize the exact metadata returned by SelectMessage. Supply decoded payload bytes, not a
    /// structured envelope. The validator must authorize and resolve the selected schema object and check the
    /// payload against it. Keep the bytes stable through validation and delivery. No transport is invoked.</remarks>
    public async ValueTask ValidatePublicationAsync(string messageId, MessagePropertyBinding binding,
        ReadOnlyMemory<byte> payload, string? contentType,
        Func<MessagePropertyBinding, ReadOnlyMemory<byte>, CancellationToken, ValueTask<bool>>? validatePayload = null,
        string? groupReference = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(binding);
        cancellationToken.ThrowIfCancellationRequested();
        var endpoint = Resolved.RootElement;
        if (!endpoint.GetProperty("usage").EnumerateArray().Any(static role => role.ValueEquals("producer")))
        {
            throw Error("invalid_attribute", "/usage", "Only a producer Endpoint accepts a Message for publication.");
        }
        var selected = SelectMessage(messageId, groupReference, cancellationToken);
        EndpointDefinitionMessageSet.ValidatePublication(endpoint, selected, binding, contentType, cancellationToken);
        var metadata = binding.Constraints.Metadata.RootElement;
        if (validatePayload is null)
        {
            if (binding.Constraints.DataSchema.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined) ||
                binding.Constraints.DataSchemaUri is not null ||
                metadata.TryGetProperty("dataschemaxid", out var xid) && xid.ValueKind != JsonValueKind.Null ||
                binding.Values.RootElement.TryGetProperty("/envelopemetadata/dataschema", out _))
            {
                throw Error("invalid_attribute", "/dataschema", "A schema-bound Message requires a payload validator.");
            }
            return;
        }
        var valid = await validatePayload(binding, payload, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (!valid) { throw Error("invalid_attribute", "/dataschema", "The payload does not satisfy the selected Message definition."); }
    }

    /// <summary>Gets a resolved option or its specified default; an unspecified option without a default is Undefined.</summary>
    public JsonElement GetProtocolOption(string name)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        return EndpointDefinitionSemantics.GetOption(Resolved.RootElement, name);
    }

    /// <summary>Builds the RTMP command routing values for one materialized endpoint address.</summary>
    /// <remarks>Uses the public application and stream names only. Does not connect or supply credentials.</remarks>
    public (string TcUrl, string Application, string StreamName, string Command, string? PublishType) GetRtmpRoute(
        int addressIndex, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (Protocol != "RTMP/1.0")
        {
            throw Error("invalid_attribute", "/protocol", "RTMP command routing requires the RTMP/1.0 selector.");
        }

        var entry = GetMediaEntryUri(addressIndex);
        var application = GetProtocolOption("application").GetString()!;
        var streamName = GetProtocolOption("streamname").GetString()!;
        var tcUrl = EndpointDefinitionSemantics.BuildRtmpTcUrl(entry, addressIndex, application, cancellationToken);
        var producer = MediaEndpointSemantics.IsProducer(Resolved.RootElement);
        return (tcUrl, application, streamName, producer ? "publish" : "play", producer ? "live" : null);
    }

    /// <summary>Prepares the authorized listener address and optional Stream ID for an SRT live caller.</summary>
    /// <param name="addressIndex">The selected address in the materialized Endpoint.</param>
    /// <param name="authorizeRoute">Checks the listener and public Stream ID together, including any routing requirement.</param>
    /// <remarks>
    /// Both producers and consumers initiate the connection. A null Stream ID means the option
    /// was omitted; a present string is passed unchanged. No credentials or native options are inferred.
    /// </remarks>
    public (Uri Listener, string? StreamId) GetSrtLiveCallerRoute(int addressIndex, Func<Uri, string?, bool> authorizeRoute)
    {
        ArgumentNullException.ThrowIfNull(authorizeRoute);
        if (Protocol != "SRT")
        {
            throw Error("invalid_attribute", "/protocol", "An SRT live caller route requires the SRT selector.");
        }
        var entry = GetMediaEntryUri(addressIndex);
        var authority = EndpointDefinitionSemantics.GetMediaListenerAuthority(entry, addressIndex, "SRT");
        var listener = new Uri(authority, UriKind.Absolute);
        var streamId = GetProtocolOption("streamid");
        var id = streamId.ValueKind == JsonValueKind.Undefined ? null : streamId.GetString();
        if (!authorizeRoute(listener, id))
        {
            throw new UnauthorizedAccessException("The SRT listener and Stream ID are not authorized.");
        }
        return (listener, id);
    }

    /// <summary>Opens an explicitly bound external signaling or extension session. Never discovers a connector from a URL.</summary>
    /// <remarks>Supply a trusted implementation and a separate entry authorization policy. A fixed Media
    /// or messaging protocol cannot be reinterpreted as an extension. No alternative is tried on failure.</remarks>
    public async ValueTask<TSession> OpenMappedMediaSessionAsync<TSession>(int addressIndex,
        IMediaSessionMapping<TSession> mapping, Func<Uri, bool> authorizeEntry,
        CancellationToken cancellationToken = default) where TSession : class, IAsyncDisposable
    {
        ArgumentNullException.ThrowIfNull(mapping);
        ArgumentNullException.ThrowIfNull(authorizeEntry);
        cancellationToken.ThrowIfCancellationRequested();
        var protocol = Protocol;
        if (string.IsNullOrEmpty(protocol) || protocol != mapping.Protocol ||
            protocol != "WebRTC" && EndpointDefinitionSemantics.IsKnownProtocol(protocol))
        {
            throw Error("unsupported_operation", "/protocol", "The supplied mapping cannot handle this protocol.");
        }
        if (protocol == "WebRTC")
        {
            if (!GetProtocolOption("signaling").ValueEquals("external") ||
                !GetProtocolOption("signalingreference").ValueEquals(mapping.SignalingReference))
            {
                throw Error("unsupported_operation", "/protocoloptions/signalingreference",
                    "An exact external signaling revision is required.");
            }
        }
        else if (mapping.SignalingReference is not null)
        {
            throw Error("unsupported_operation", "/protocol", "External WebRTC signaling does not define this protocol.");
        }
        if (MediaEndpointSemantics.ValidateMediaUsage(Resolved.RootElement, cancellationToken) != mapping.Usage)
        {
            throw Error("unsupported_operation", "/usage", "The mapping does not support the selected media direction.");
        }
        if (Resolved.RootElement.TryGetProperty("protocoloptions", out var options))
        {
            EndpointDefinitionSemantics.RejectNestedCredentials(options, "/protocoloptions", cancellationToken);
        }
        if (!Uri.TryCreate(GetMediaEntryUri(addressIndex), UriKind.Absolute, out var entry))
        {
            throw Error("invalid_attribute", "/protocoloptions/endpoints", "The mapping requires an absolute entry URI.");
        }
        if (!authorizeEntry(entry)) { throw new UnauthorizedAccessException("The media session entry is not authorized."); }
        cancellationToken.ThrowIfCancellationRequested();
        return await mapping.OpenAsync(this, entry, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The media connector returned no session.");
    }

    /// <summary>Checks the actual outgoing stream inventory against the materialized producer and host admission policy.</summary>
    /// <remarks>Supply one identifier per elementary stream. The policy must recognize each identifier and
    /// confirm native carriage, receiver support and downstream compatibility. It must not substitute codecs.
    /// This does not negotiate signaling, open a connection or inspect encoded bytes.</remarks>
    public MediaProducerInput ValidateMediaInput(string streamFormat, IReadOnlyList<string> videoStreams,
        IReadOnlyList<string> audioStreams, Func<MediaProducerInput, bool> admit)
    {
        ArgumentNullException.ThrowIfNull(streamFormat);
        ArgumentNullException.ThrowIfNull(videoStreams);
        ArgumentNullException.ThrowIfNull(audioStreams);
        ArgumentNullException.ThrowIfNull(admit);
        var protocol = Protocol;
        if (protocol is null || !MediaEndpointSemantics.IsDraftMediaProtocol(protocol) ||
            !MediaEndpointSemantics.IsProducer(Resolved.RootElement))
        {
            throw Error("invalid_attribute", "/usage", "A Media producer Endpoint is required.");
        }
        if (!GetProtocolOption("streamformat").ValueEquals(streamFormat))
        {
            throw Error("invalid_attribute", "/protocoloptions/streamformat", "The configured carriage differs from the Endpoint.");
        }
        var input = new MediaProducerInput(protocol, streamFormat,
            Check("videocodec", videoStreams), Check("audiocodec", audioStreams));
        if (!admit(input))
        {
            throw Error("unsupported_operation", "/protocoloptions", "The configured media input is not supported by this path.");
        }
        return input;

        string? Check(string option, IReadOnlyList<string> streams)
        {
            var codec = GetProtocolOption(option).GetString()!;
            if (codec == "none" ? streams.Count != 0 : streams.Count != 1 || streams[0] != codec)
            {
                throw Error("invalid_attribute", "/protocoloptions/" + option,
                    "The stream count or codec differs from the effective producer declaration.");
            }
            return codec == "none" ? null : codec;
        }
    }

    /// <summary>Authorizes the selected MPEG-TS UDP destination without opening a socket or joining a group.</summary>
    public Uri GetMpegTsUdpDestination(int addressIndex, Func<Uri, bool> authorizeDestination)
    {
        ArgumentNullException.ThrowIfNull(authorizeDestination);
        if (Protocol != "MPEGTS-UDP")
        {
            throw Error("invalid_attribute", "/protocol", "A UDP transport stream requires the MPEGTS-UDP selector.");
        }
        var address = EndpointDefinitionSemantics.GetMediaListenerAuthority(GetMediaEntryUri(addressIndex), addressIndex, Protocol);
        var destination = new Uri(address, UriKind.Absolute);
        if (!authorizeDestination(destination))
        {
            throw new UnauthorizedAccessException("The MPEG-TS UDP destination is not authorized.");
        }
        return destination;
    }

    internal string GetMediaEntryUri(int addressIndex)
    {
        var addresses = GetProtocolOption("endpoints");
        if (addresses.ValueKind != JsonValueKind.Array || addressIndex < 0 || addressIndex >= addresses.GetArrayLength())
        {
            throw new ArgumentOutOfRangeException(nameof(addressIndex), "Select an address declared by the Endpoint.");
        }
        if (!addresses[addressIndex].TryGetProperty("uri", out var uri) || uri.ValueKind != JsonValueKind.String)
        {
            throw Error("invalid_attribute", "/protocoloptions/endpoints", "The selected address must supply a URI.");
        }
        return uri.GetString()!;
    }

    /// <summary>Returns the leading whole transport packets for one MPEG-TS UDP datagram or SRT live payload.</summary>
    /// <param name="packets">A nonempty, packet-aligned buffer of 188-byte transport packets.</param>
    /// <param name="maxPayloadBytes">The caller's path or native transport limit, excluding protocol headers.</param>
    /// <remarks>
    /// Checks the sync byte of each returned packet. The returned span borrows the input buffer;
    /// the caller can advance by its length to prepare the next payload. This method does not
    /// validate the MPEG-TS program or send the payload.
    /// </remarks>
    public ReadOnlySpan<byte> SelectMpegTsPayload(ReadOnlySpan<byte> packets, int maxPayloadBytes)
    {
        if (Protocol is not ("MPEGTS-UDP" or "SRT"))
        {
            throw Error("invalid_attribute", "/protocol", "MPEG-TS packetization requires the MPEGTS-UDP or SRT selector.");
        }
        if (!MediaEndpointSemantics.IsProducer(Resolved.RootElement))
        {
            throw Error("invalid_attribute", "/usage", "MPEG-TS packetization requires a producer Endpoint.");
        }
        return SelectMpegTsPackets(packets, maxPayloadBytes, packetLimit: 7);
    }

    /// <summary>Checks one received MPEG-TS UDP datagram or SRT live payload.</summary>
    /// <remarks>The returned span borrows the complete input. Oversized or malformed payloads
    /// are rejected rather than truncated. Does not validate the MPEG-TS program.</remarks>
    public ReadOnlySpan<byte> ReadMpegTsPayload(ReadOnlySpan<byte> payload, int maxPayloadBytes)
    {
        if (Protocol is not ("MPEGTS-UDP" or "SRT"))
        {
            throw Error("invalid_attribute", "/protocol", "MPEG-TS payload reading requires the MPEGTS-UDP or SRT selector.");
        }
        if (MediaEndpointSemantics.IsProducer(Resolved.RootElement))
        {
            throw Error("invalid_attribute", "/usage", "MPEG-TS payload reading requires a consumer Endpoint.");
        }
        ArgumentOutOfRangeException.ThrowIfLessThan(maxPayloadBytes, 188);
        if (payload.IsEmpty || payload.Length % 188 != 0 || payload.Length > Math.Min(maxPayloadBytes, 7 * 188))
        {
            throw new ArgumentException("The payload must contain one to seven whole 188-byte MPEG-TS packets within the transport limit.", nameof(payload));
        }
        ValidateMpegTsPacketSync(payload, nameof(payload));
        return payload;
    }

    /// <summary>Writes one clear RTP/2 MPEG-TS packet using a receiving SDP mapping.</summary>
    /// <param name="mapping">An active clear-RTP MP2T mapping from the receiver's SDP.</param>
    /// <param name="packets">A nonempty, packet-aligned MPEG-TS buffer.</param>
    /// <param name="destination">The output buffer, bounded to the caller's UDP payload limit.</param>
    /// <param name="sequenceNumber">The sender's next RTP sequence number.</param>
    /// <param name="timestamp">The sender's 90 kHz RTP timestamp for the first byte in the payload.</param>
    /// <param name="synchronizationSource">The sender's session SSRC.</param>
    /// <param name="timestampDiscontinuity">True to set the RFC 2250 discontinuity marker.</param>
    /// <returns>The length written, including the 12-byte RTP header.</returns>
    /// <remarks>Does not establish a session, negotiate extensions or perform SRTP protection.</remarks>
    public int WriteMpegTsRtpPacket(MediaRtpPayloadMapping mapping, ReadOnlySpan<byte> packets, Span<byte> destination,
        ushort sequenceNumber, uint timestamp, uint synchronizationSource, bool timestampDiscontinuity)
    {
        ArgumentNullException.ThrowIfNull(mapping);
        if (Protocol != "RTP/2" || !MediaEndpointSemantics.IsProducer(Resolved.RootElement) ||
            GetProtocolOption("streamformat").GetString() != "rtp-mpegts")
        {
            throw Error("invalid_attribute", "/protocoloptions/streamformat", "This operation requires an RTP/2 MPEG-TS producer.");
        }
        if (!mapping.CanReceive || !IsClearMpegTsRtpMapping(mapping))
        {
            throw new ArgumentException("The receiver must advertise an active, clear RTP mapping for MPEG-TS.", nameof(mapping));
        }
        return WriteTransportStreamPacket(mapping.PayloadType, packets, destination, sequenceNumber, timestamp,
            synchronizationSource, timestampDiscontinuity);
    }

    /// <summary>Writes clear RFC 2250 RTP for a recording track announced as static MP2T payload 33.</summary>
    /// <remarks>Use after RTSP/1.0 SETUP and RECORD. The caller supplies a muxed program including PAT and
    /// PMT, the 90 kHz timestamp of the first payload byte, and a receiver configured for the program.</remarks>
    public int WriteRtspMpegTsRtpPacket(ReadOnlySpan<byte> packets, Span<byte> destination, ushort sequenceNumber,
        uint timestamp, uint synchronizationSource, bool timestampDiscontinuity)
    {
        if (Protocol != "RTSP/1.0" || !MediaEndpointSemantics.IsProducer(Resolved.RootElement) ||
            !GetProtocolOption("streamformat").ValueEquals("rtp-mpegts"))
        {
            throw Error("invalid_attribute", "/protocoloptions/streamformat", "This operation requires an RTSP/1.0 MPEG-TS producer.");
        }
        return WriteTransportStreamPacket(33, packets, destination, sequenceNumber, timestamp,
            synchronizationSource, timestampDiscontinuity);
    }

    private static int WriteTransportStreamPacket(int payloadType, ReadOnlySpan<byte> packets, Span<byte> destination,
        ushort sequenceNumber, uint timestamp, uint synchronizationSource, bool timestampDiscontinuity)
    {
        const int headerBytes = 12;
        if (destination.Length < headerBytes + 188)
        {
            throw new ArgumentException("The destination must fit an RTP header and one MPEG-TS packet.", nameof(destination));
        }

        var payload = SelectMpegTsPackets(packets, destination.Length - headerBytes, int.MaxValue);
        payload.CopyTo(destination[headerBytes..]);
        WriteRtpHeader(destination, payloadType, sequenceNumber, timestamp, synchronizationSource, timestampDiscontinuity);
        return headerBytes + payload.Length;
    }

    /// <summary>Writes one clear RTP packet from a single H.264 NAL unit in RFC 6184 mode 0 or 1.</summary>
    /// <remarks>
    /// Supply a NAL unit without an Annex B start code or length prefix. Start at offset zero, then pass the
    /// returned offset and increment the sequence number until the offset reaches the NAL length. Retain the
    /// same RTP timestamp and SSRC for fragments. The marker is set only on the last packet of an access unit.
    /// No aggregation, interleaved mode, encoder-profile validation, SRTP protection or network I/O is performed.
    /// </remarks>
    public (int BytesWritten, int NextOffset) WriteH264RtpPacket(MediaRtpPayloadMapping mapping, ReadOnlySpan<byte> nalUnit,
        int offset, Span<byte> destination, ushort sequenceNumber, uint timestamp, uint synchronizationSource,
        bool lastNalInAccessUnit)
    {
        const int rtpHeaderBytes = 12;
        ArgumentNullException.ThrowIfNull(mapping);
        if (Protocol != "RTP/2" || !MediaEndpointSemantics.IsProducer(Resolved.RootElement) ||
            GetProtocolOption("streamformat").GetString() != "rtp" ||
            GetProtocolOption("videocodec").GetString() != "H264")
        {
            throw Error("invalid_attribute", "/protocoloptions/videocodec", "This operation requires an RTP/2 H.264 producer.");
        }
        if (!mapping.CanReceive || mapping.MediaKind != "video" || !IsClearRtpMapping(mapping, "H264"))
        {
            throw new ArgumentException("The receiver must advertise an active, clear H.264 RTP mapping.", nameof(mapping));
        }
        var mode = mapping.FormatParameters is { } parameters
            ? MediaRtpSessionDescription.ValidateH264Parameters(parameters) : 0;
        if (mode == 2)
        {
            throw new NotSupportedException("Interleaved H.264 RTP packetization mode is not supported.");
        }
        if (nalUnit.Length < 2 || (nalUnit[0] & 0x80) != 0 || (nalUnit[0] & 0x1F) is 0 or > 23)
        {
            throw new ArgumentException("The input must be a single H.264 NAL unit with a valid NAL header.", nameof(nalUnit));
        }
        if (offset < 0 || offset == 1 || offset >= nalUnit.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(offset));
        }
        if (offset == 0 && destination.Length - rtpHeaderBytes >= nalUnit.Length)
        {
            nalUnit.CopyTo(destination[rtpHeaderBytes..]);
            WriteRtpHeader(destination, mapping.PayloadType, sequenceNumber, timestamp, synchronizationSource, lastNalInAccessUnit);
            return (rtpHeaderBytes + nalUnit.Length, nalUnit.Length);
        }
        if (mode == 0)
        {
            throw new ArgumentException("H.264 mode 0 requires a complete NAL unit in one packet.", nameof(destination));
        }
        const int fragmentHeaderBytes = rtpHeaderBytes + 2;
        if (destination.Length <= fragmentHeaderBytes)
        {
            throw new ArgumentException("The destination must fit both headers and at least one fragment byte.", nameof(destination));
        }
        if (nalUnit.Overlaps(destination))
        {
            throw new ArgumentException("The fragment destination must not overwrite the source NAL unit.", nameof(destination));
        }
        var nalHeader = nalUnit[0];
        var start = offset == 0;
        var firstByte = start ? 1 : offset;
        var bytes = Math.Min(destination.Length - fragmentHeaderBytes, nalUnit.Length - firstByte);
        var end = firstByte + bytes;
        var complete = end == nalUnit.Length;
        nalUnit.Slice(firstByte, bytes).CopyTo(destination[fragmentHeaderBytes..]);
        destination[rtpHeaderBytes] = (byte)((nalHeader & 0x60) | 28);
        destination[rtpHeaderBytes + 1] = (byte)((nalHeader & 0x1F) | (start ? 0x80 : 0) | (complete ? 0x40 : 0));
        WriteRtpHeader(destination, mapping.PayloadType, sequenceNumber, timestamp, synchronizationSource,
            complete && lastNalInAccessUnit);
        return (fragmentHeaderBytes + bytes, end);
    }

    private static void WriteRtpHeader(Span<byte> destination, int payloadType, ushort sequenceNumber, uint timestamp,
        uint synchronizationSource, bool marker)
    {
        destination[0] = 0x80;
        destination[1] = (byte)((marker ? 0x80 : 0) | payloadType);
        BinaryPrimitives.WriteUInt16BigEndian(destination[2..4], sequenceNumber);
        BinaryPrimitives.WriteUInt32BigEndian(destination[4..8], timestamp);
        BinaryPrimitives.WriteUInt32BigEndian(destination[8..12], synchronizationSource);
    }

    /// <summary>Writes one complete AAC-LC access unit in a clear RFC 3640 AAC-hbr packet.</summary>
    /// <remarks>Pass raw encoded audio without ADTS headers and the encoder's two-byte AudioSpecificConfig.
    /// Supports mono or stereo, 1024 samples per frame and no interleaving or fragmentation.</remarks>
    public int WriteAacRtpPacket(MediaRtpPayloadMapping mapping, ReadOnlySpan<byte> audioSpecificConfig,
        ReadOnlySpan<byte> accessUnit, Span<byte> destination, ushort sequenceNumber, uint timestamp, uint synchronizationSource,
        byte? profileLevelId = null)
    {
        ArgumentNullException.ThrowIfNull(mapping);
        if (Protocol != "RTP/2" || !MediaEndpointSemantics.IsProducer(Resolved.RootElement) ||
            GetProtocolOption("streamformat").GetString() != "rtp" || GetProtocolOption("audiocodec").GetString() != "AAC")
        {
            throw Error("invalid_attribute", "/protocoloptions/audiocodec", "This operation requires an RTP/2 AAC producer.");
        }
        var clockRate = MediaRtpSessionDescription.ValidateAacHighBitRate(mapping, audioSpecificConfig, profileLevelId);
        if (!mapping.CanReceive || mapping.MediaKind != "audio" || mapping.PayloadType < 96 ||
            !IsClearRtpMapping(mapping, "MPEG4-GENERIC", clockRate))
        {
            throw new ArgumentException("The receiver must advertise an active clear MPEG4-GENERIC audio mapping.", nameof(mapping));
        }
        if (accessUnit.Length is 0 or > 8191) { throw new ArgumentOutOfRangeException(nameof(accessUnit)); }
        if (destination.Length < 16 + accessUnit.Length)
        {
            throw new ArgumentException("The destination must fit one complete AAC access unit and its headers.", nameof(destination));
        }
        accessUnit.CopyTo(destination[16..]);
        WriteRtpHeader(destination, mapping.PayloadType, sequenceNumber, timestamp, synchronizationSource, true);
        BinaryPrimitives.WriteUInt16BigEndian(destination[12..], 16);
        BinaryPrimitives.WriteUInt16BigEndian(destination[14..], (ushort)(accessUnit.Length << 3));
        return 16 + accessUnit.Length;
    }

    /// <summary>Writes one clear RTP packet carrying one encoded Opus packet.</summary>
    /// <remarks>The caller supplies sequence, 48 kHz RTP timestamp, SSRC and talkspurt state.</remarks>
    public int WriteOpusRtpPacket(MediaRtpPayloadMapping mapping, ReadOnlySpan<byte> opusPacket, Span<byte> destination,
        ushort sequenceNumber, uint timestamp, uint synchronizationSource, bool startOfTalkspurt)
    {
        ArgumentNullException.ThrowIfNull(mapping);
        if (Protocol != "RTP/2" || !MediaEndpointSemantics.IsProducer(Resolved.RootElement) ||
            GetProtocolOption("streamformat").GetString() != "rtp" || GetProtocolOption("audiocodec").GetString() != "Opus")
        {
            throw Error("invalid_attribute", "/protocoloptions/audiocodec", "This operation requires an RTP/2 Opus producer.");
        }
        ValidateOpusMapping(mapping, requireReceiving: true);
        _ = MediaOpusPacket.DurationSamples(opusPacket);
        if (opusPacket.Length > destination.Length - 12)
        {
            throw new ArgumentException("The destination must fit the RTP header and the entire Opus packet.", nameof(destination));
        }
        opusPacket.CopyTo(destination[12..]);
        WriteRtpHeader(destination, mapping.PayloadType, sequenceNumber, timestamp, synchronizationSource, startOfTalkspurt);
        return 12 + opusPacket.Length;
    }

    /// <summary>Reads one clear Opus RTP payload and its duration in 48 kHz timestamp units.</summary>
    /// <remarks>The returned span borrows the packet. Codec decoding and packet ordering remain with the caller.</remarks>
    public ReadOnlySpan<byte> ReadOpusRtpPacket(MediaRtpPayloadMapping mapping, ReadOnlySpan<byte> packet,
        out MediaRtpPacketHeader header, out int durationSamples)
    {
        ArgumentNullException.ThrowIfNull(mapping);
        if (Protocol != "RTP/2" || MediaEndpointSemantics.IsProducer(Resolved.RootElement))
        {
            throw Error("invalid_attribute", "/usage", "This operation requires an RTP/2 consumer.");
        }
        ValidateOpusMapping(mapping, requireReceiving: false);
        var payload = ReadRtpPayload(packet, mapping.PayloadType, out header);
        durationSamples = MediaOpusPacket.DurationSamples(payload);
        return payload;
    }

    private static void ValidateOpusMapping(MediaRtpPayloadMapping mapping, bool requireReceiving)
    {
        if (requireReceiving && !mapping.CanReceive || mapping.MediaKind != "audio" ||
            !IsClearRtpMapping(mapping, "opus", 48_000) || mapping.EncodingParameters != "2")
        {
            throw new ArgumentException("The media section must advertise an active, clear Opus RTP mapping.", nameof(mapping));
        }
    }

    /// <summary>Reads the MPEG-TS payload and fixed header fields from one clear RTP/2 packet.</summary>
    /// <remarks>
    /// The caller supplies the mapping for this RTP media section and handles RTP/RTCP demultiplexing,
    /// sequencing and any negotiated extension semantics. The returned span borrows the packet.
    /// </remarks>
    public ReadOnlySpan<byte> ReadMpegTsRtpPacket(MediaRtpPayloadMapping mapping, ReadOnlySpan<byte> packet,
        out MediaRtpPacketHeader header)
    {
        ArgumentNullException.ThrowIfNull(mapping);
        if (Protocol != "RTP/2" || MediaEndpointSemantics.IsProducer(Resolved.RootElement))
        {
            throw Error("invalid_attribute", "/usage", "This operation requires an RTP/2 consumer.");
        }
        if (!IsClearMpegTsRtpMapping(mapping))
        {
            throw new ArgumentException("The media section must advertise an active, clear RTP mapping for MPEG-TS.", nameof(mapping));
        }
        var payload = ReadRtpPayload(packet, mapping.PayloadType, out header);
        if (payload.IsEmpty || payload.Length % 188 != 0)
        {
            throw new ArgumentException("The RTP payload must contain whole 188-byte MPEG-TS packets.", nameof(packet));
        }
        ValidateMpegTsPacketSync(payload, nameof(packet));
        return payload;
    }

    /// <summary>Reads the NAL body or FU-A fragment from a clear H.264 RTP packet.</summary>
    /// <remarks>
    /// The returned span excludes the NAL or FU headers. The result supplies the original NAL header and
    /// fragment boundaries. The caller validates fragment continuity and reconstructs complete NAL units.
    /// Use <see cref="ReadH264RtpAggregationPacket"/> for STAP-A. Interleaved or protected packets are not supported.
    /// </remarks>
    public ReadOnlySpan<byte> ReadH264RtpPacket(MediaRtpPayloadMapping mapping, ReadOnlySpan<byte> packet,
        out MediaRtpPacketHeader header, out MediaH264NalFragment fragment)
    {
        var mode = H264RtpReceiveMode(mapping);
        var payload = ReadRtpPayload(packet, mapping.PayloadType, out header);
        if (payload.IsEmpty || (payload[0] & 0x80) != 0)
        {
            throw new ArgumentException("The H.264 RTP payload has no valid NAL header.", nameof(packet));
        }
        var type = payload[0] & 0x1F;
        if (type is >= 1 and <= 23 && payload.Length >= 2)
        {
            fragment = new(payload[0], IsStart: true, IsEnd: true);
            return payload[1..];
        }
        if (type != 28 || mode != 1 || payload.Length < 2)
        {
            throw new ArgumentException("The payload must be a single H.264 NAL or an FU-A in mode 1.", nameof(packet));
        }

        var start = (payload[1] & 0x80) != 0;
        var end = (payload[1] & 0x40) != 0;
        type = payload[1] & 0x1F;
        if (start && end || header.Marker && !end || type is 0 or > 23)
        {
            throw new ArgumentException("The H.264 FU-A fragment has invalid flags or NAL type.", nameof(packet));
        }
        fragment = new((byte)((payload[0] & 0x60) | type), start, end);
        return payload[2..];
    }

    /// <summary>Reads the complete NAL-unit ranges from one clear H.264 STAP-A packet in mode 1.</summary>
    /// <remarks>
    /// Ranges are relative to the supplied packet and include each original NAL header. The caller
    /// supplies enough range slots; none are written unless the entire aggregate is valid.
    /// </remarks>
    public int ReadH264RtpAggregationPacket(MediaRtpPayloadMapping mapping, ReadOnlySpan<byte> packet,
        Span<Range> nalUnits, out MediaRtpPacketHeader header)
    {
        if (H264RtpReceiveMode(mapping) != 1)
        {
            throw new ArgumentException("H.264 STAP-A requires packetization mode 1.", nameof(mapping));
        }
        var payload = ReadRtpPayload(packet, mapping.PayloadType, out header, out var payloadStart);
        if (payload.Length < 5 || (payload[0] & 0x9F) != 24)
        {
            throw new ArgumentException("The RTP payload must contain a valid H.264 STAP-A aggregate.", nameof(packet));
        }

        var count = 0;
        for (var offset = 1; offset < payload.Length;)
        {
            if (payload.Length - offset < 2)
            {
                throw new ArgumentException("The H.264 aggregate has a truncated NAL length.", nameof(packet));
            }
            var size = BinaryPrimitives.ReadUInt16BigEndian(payload[offset..]);
            offset += 2;
            if (size < 2 || size > payload.Length - offset || (payload[offset] & 0x80) != 0 ||
                (payload[offset] & 0x1F) is 0 or > 23)
            {
                throw new ArgumentException("The H.264 aggregate contains an invalid or truncated NAL unit.", nameof(packet));
            }
            count++;
            offset += size;
        }
        if (count > nalUnits.Length)
        {
            throw new ArgumentException("The range buffer does not fit all NAL units in the aggregate.", nameof(nalUnits));
        }
        var cursor = 1;
        for (var i = 0; i < count; i++)
        {
            var size = BinaryPrimitives.ReadUInt16BigEndian(payload[cursor..]);
            var start = payloadStart + cursor + 2;
            nalUnits[i] = start..(start + size);
            cursor += 2 + size;
        }
        return count;
    }

    private int H264RtpReceiveMode(MediaRtpPayloadMapping mapping)
    {
        ArgumentNullException.ThrowIfNull(mapping);
        if (Protocol != "RTP/2" || MediaEndpointSemantics.IsProducer(Resolved.RootElement))
        {
            throw Error("invalid_attribute", "/usage", "This operation requires an RTP/2 consumer.");
        }
        if (mapping.MediaKind != "video" || !IsClearRtpMapping(mapping, "H264"))
        {
            throw new ArgumentException("The media section must advertise an active, clear H.264 RTP mapping.", nameof(mapping));
        }
        var mode = mapping.FormatParameters is { } parameters
            ? MediaRtpSessionDescription.ValidateH264Parameters(parameters) : 0;
        return mode != 2 ? mode : throw new NotSupportedException("Interleaved H.264 RTP packetization mode is not supported.");
    }

    private static ReadOnlySpan<byte> ReadRtpPayload(ReadOnlySpan<byte> packet, int payloadType,
        out MediaRtpPacketHeader header) => ReadRtpPayload(packet, payloadType, out header, out _);

    private static ReadOnlySpan<byte> ReadRtpPayload(ReadOnlySpan<byte> packet, int payloadType,
        out MediaRtpPacketHeader header, out int payloadStart)
    {
        if (packet.Length < 12 || packet[0] >> 6 != 2 || (packet[1] & 0x7F) != payloadType)
        {
            throw new ArgumentException("The packet must be RTP version 2 and use the selected media payload type.", nameof(packet));
        }

        payloadStart = 12 + (packet[0] & 0x0F) * 4;
        if (payloadStart > packet.Length)
        {
            throw new ArgumentException("The RTP contributing-source list is truncated.", nameof(packet));
        }
        if ((packet[0] & 0x10) != 0)
        {
            if (packet.Length - payloadStart < 4)
            {
                throw new ArgumentException("The RTP header extension is truncated.", nameof(packet));
            }
            payloadStart += 4 + 4 * BinaryPrimitives.ReadUInt16BigEndian(packet[(payloadStart + 2)..]);
            if (payloadStart > packet.Length)
            {
                throw new ArgumentException("The RTP header extension exceeds the packet.", nameof(packet));
            }
        }

        var end = packet.Length;
        if ((packet[0] & 0x20) != 0)
        {
            var paddingBytes = packet[^1];
            if (paddingBytes == 0 || paddingBytes > end - payloadStart)
            {
                throw new ArgumentException("The RTP packet has an invalid padding count.", nameof(packet));
            }
            end -= paddingBytes;
        }
        header = new(BinaryPrimitives.ReadUInt16BigEndian(packet[2..]),
            BinaryPrimitives.ReadUInt32BigEndian(packet[4..]), BinaryPrimitives.ReadUInt32BigEndian(packet[8..]),
            (packet[1] & 0x80) != 0);
        return packet[payloadStart..end];
    }

    private static bool IsClearMpegTsRtpMapping(MediaRtpPayloadMapping mapping) => IsClearRtpMapping(mapping, "MP2T");

    private static bool IsClearRtpMapping(MediaRtpPayloadMapping mapping, string encoding, int clockRate = 90_000) =>
        mapping.Port != 0 && mapping.Profile is "RTP/AVP" or "RTP/AVPF" &&
        string.Equals(mapping.Encoding, encoding, StringComparison.OrdinalIgnoreCase) && mapping.ClockRate == clockRate &&
        mapping.PayloadType is >= 0 and <= 127;

    private static ReadOnlySpan<byte> SelectMpegTsPackets(ReadOnlySpan<byte> packets, int maxPayloadBytes, int packetLimit)
    {
        const int packetBytes = 188;
        ArgumentOutOfRangeException.ThrowIfLessThan(maxPayloadBytes, packetBytes);
        if (packets.IsEmpty || packets.Length % packetBytes != 0)
        {
            throw new ArgumentException("The buffer must contain whole 188-byte transport packets.", nameof(packets));
        }

        var length = Math.Min(packets.Length / packetBytes, Math.Min(maxPayloadBytes / packetBytes, packetLimit))
            * packetBytes;
        var payload = packets[..length];
        ValidateMpegTsPacketSync(payload, nameof(packets));
        return payload;
    }

    private static void ValidateMpegTsPacketSync(ReadOnlySpan<byte> packets, string parameter)
    {
        for (var offset = 0; offset < packets.Length; offset += 188)
        {
            if (packets[offset] != 0x47)
            {
                throw new ArgumentException($"The transport packet at byte offset {offset} has no MPEG-TS sync byte.", parameter);
            }
        }
    }

    /// <summary>Reads media-scoped payload mappings from public SDP already acquired by the caller.</summary>
    /// <remarks>
    /// Checks media-scoped RTP payload declarations and mappings and rejects SDP key and inline crypto fields.
    /// For producers, requires a receiving mapping for recognized codecs or for MPEG-TS carriage.
    /// Checks selected standard mapping syntax, not encoder agreement or native session compatibility.
    /// Does not fetch SDP.
    /// </remarks>
    public IReadOnlyList<MediaRtpPayloadMapping> ReadPublicRtpSessionDescription(string description,
        CancellationToken cancellationToken = default) =>
        ReadRtpMappings(description, MediaRtpSessionDescription.Mode.Rtp, cancellationToken);

    /// <summary>Checks a public RTP/2 description for native SRTP and SRTCP setup under an independent key agreement.</summary>
    /// <remarks>Only RTP/SAVP and RTP/SAVPF are accepted for enabled sections. The caller must authorize
    /// every media and control destination and confirm out-of-band key provisioning for the entire session.
    /// No keys are read from the description and no packet protection or network I/O is performed here.</remarks>
    public IReadOnlyList<MediaRtpPayloadMapping> AuthorizeProtectedRtpSession(string description,
        Func<IReadOnlyList<MediaRtpPayloadMapping>, bool> authorizeSetup, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(authorizeSetup);
        var mappings = ReadRtpMappings(description, MediaRtpSessionDescription.Mode.Srtp, cancellationToken);
        var producer = MediaEndpointSemantics.IsProducer(Resolved.RootElement);
        var active = mappings.Where(mapping => producer ? mapping.CanReceive : mapping.CanSend).ToArray();
        if (active.Length == 0)
        {
            throw Error("unsupported_operation", "/protocoloptions/sessiondescription",
                "The protected RTP session has no active mapping for this direction.");
        }
        cancellationToken.ThrowIfCancellationRequested();
        var selected = Array.AsReadOnly(active);
        var authorized = authorizeSetup(selected);
        cancellationToken.ThrowIfCancellationRequested();
        if (!authorized) { throw new UnauthorizedAccessException("The protected RTP session setup is not authorized."); }
        return selected;
    }

    private IReadOnlyList<MediaRtpPayloadMapping> ReadRtpMappings(string description, MediaRtpSessionDescription.Mode mode,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(description);
        RequireRtpDescriptionProtocol();
        var producer = MediaEndpointSemantics.IsProducer(Resolved.RootElement);
        return MediaRtpSessionDescription.Read(description,
            producer ? GetProtocolOption("streamformat").GetString() : null,
            producer ? GetProtocolOption("videocodec").GetString() : null,
            producer ? GetProtocolOption("audiocodec").GetString() : null,
            mode, cancellationToken);
    }

    /// <summary>Prepares a GET for the advertised public RTP session description.</summary>
    /// <remarks>The caller must authorize the HTTPS destination and use a transport without
    /// automatic redirects, credentials or content decoding. This method does not send the request.</remarks>
    public HttpRequestMessage CreatePublicRtpSessionDescriptionRequest(Func<Uri, bool> authorizeDestination)
    {
        ArgumentNullException.ThrowIfNull(authorizeDestination);
        RequireRtpDescriptionProtocol();
        var description = GetProtocolOption("sessiondescription");
        if (description.ValueKind != JsonValueKind.String ||
            !Uri.TryCreate(description.GetString(), UriKind.Absolute, out var uri) || !MediaWhipSignaling.IsHttpsEndpoint(uri))
        {
            throw Error("invalid_attribute", "/protocoloptions/sessiondescription", "An advertised HTTPS session description is required.");
        }
        if (!authorizeDestination(uri))
        {
            throw new UnauthorizedAccessException("The RTP session description destination is not authorized.");
        }
        var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Accept.ParseAdd(MediaWhipSignaling.SdpMediaType);
        request.Headers.AcceptEncoding.ParseAdd("identity");
        return request;
    }

    /// <summary>Reads bounded UTF-8 SDP from a complete, unencoded HTTP response.</summary>
    /// <remarks>Send the authorized request with <see cref="HttpCompletionOption.ResponseHeadersRead"/>.
    /// The caller owns the response. Redirects and unsolicited partial responses are not accepted.</remarks>
    public async ValueTask<IReadOnlyList<MediaRtpPayloadMapping>> ReadPublicRtpSessionDescriptionResponseAsync(
        HttpResponseMessage response, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(response);
        cancellationToken.ThrowIfCancellationRequested();
        RequireRtpDescriptionProtocol();
        if (response.StatusCode != HttpStatusCode.OK)
        {
            throw new HttpRequestException("The RTP session description requires HTTP 200.", null, response.StatusCode);
        }
        var headers = response.Content.Headers;
        if (!MediaWhipSignaling.HasCompleteSdpMediaType(headers, MediaWhipSignaling.SdpMediaType))
        {
            throw new InvalidDataException("The response must contain a complete, unencoded application/sdp description.");
        }
        const int limit = MediaRtpSessionDescription.MaximumDescriptionLength;
        var length = headers.ContentLength;
        if (length is <= 0 or > limit)
        {
            throw new InvalidDataException("The RTP session description is empty or exceeds the supported SDP byte limit.");
        }
        var bytes = new byte[(int)(length ?? limit) + 1];
        var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        var count = await stream.ReadAtLeastAsync(bytes.AsMemory(), bytes.Length, false, cancellationToken).ConfigureAwait(false);
        if (count is 0 or > limit || length.HasValue && count != length.Value)
        {
            throw new InvalidDataException("The RTP session description is empty, incomplete or exceeds the supported SDP byte limit.");
        }
        return ReadPublicRtpSessionDescription(MediaWhipSignaling.DecodeSdp(bytes.AsMemory(0, count), cancellationToken),
            cancellationToken);
    }

    private void RequireRtpDescriptionProtocol()
    {
        if (Protocol != "RTP/2")
        {
            throw Error("invalid_attribute", "/protocol", "RTP session description validation requires the RTP/2 selector.");
        }
    }

    /// <summary>Checks bounded authored Endpoint metadata without bindings, substitution, defaults, or acquisition.</summary>
    /// <remarks>
    /// Applies common Endpoint rules, literal known option JSON kinds, structural record names, and Level-1
    /// expression syntax. Media selectors also check literal addresses. Consumer protocol constraints
    /// and addresses containing templates are checked by <see cref="Materialize"/>.
    /// </remarks>
    public static void ValidateAuthored(RegistryJson authored, EndpointTemplateOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(authored);
        ValidateAuthoredElement(authored.RootElement, options, cancellationToken);
    }

    /// <summary>Checks an Endpoint explicitly used as a Media Endpoint, including the shared HTTP selector.</summary>
    public static void ValidateMediaAuthored(RegistryJson authored, EndpointTemplateOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(authored);
        ValidateAuthoredElement(authored.RootElement, options, cancellationToken, media: true);
        MediaEndpointSemantics.Validate(authored.RootElement, resolved: false, cancellationToken);
    }

    internal static void ValidateAuthoredElement(JsonElement authored, EndpointTemplateOptions? options,
        CancellationToken cancellationToken, bool media = false)
    {
        cancellationToken.ThrowIfCancellationRequested();
        options ??= new EndpointTemplateOptions();
        options.Validate();
        var bounded = RegistryJson.FromElement(authored, options.JsonLimits);
        cancellationToken.ThrowIfCancellationRequested();
        RegistryDomainRules.ValidateEndpointCommonMetadata(bounded.RootElement, cancellationToken);
        EndpointDefinitionSemantics.ValidateCommonEnvelopeOptions(bounded.RootElement);
        EndpointTemplateExpansion.ValidateAuthored(bounded, options, cancellationToken);
        EndpointDefinitionSemantics.ValidateOptionShapes(bounded.RootElement, options.JsonLimits, resolved: false, cancellationToken);
        EndpointDefinitionSemantics.ValidateAuthoredConnectionOptions(bounded.RootElement,
            new EndpointDefinitionEvaluation(options, cancellationToken), media);
        cancellationToken.ThrowIfCancellationRequested();
    }

    /// <summary>Resolves Endpoint protocol options using explicit, case-sensitive variable bindings.</summary>
    /// <remarks>
    /// Bindings are JSON string values; null or absent bindings are undefined and fail when referenced.
    /// Non-string JSON is not injected. No references, credentials, or network endpoints are acquired.
    /// </remarks>
    public static EndpointDefinition Materialize(RegistryJson authored, RegistryJson? arguments = null,
        EndpointTemplateOptions? options = null, CancellationToken cancellationToken = default) =>
        MaterializeCore(authored, arguments, options, media: false, cancellationToken);

    private static EndpointDefinition MaterializeCore(RegistryJson authored, RegistryJson? arguments,
        EndpointTemplateOptions? options, bool media, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(authored);
        cancellationToken.ThrowIfCancellationRequested();
        options ??= new EndpointTemplateOptions();
        options.Validate();
        var owned = RegistryJson.FromElement(authored.RootElement, options.JsonLimits);
        cancellationToken.ThrowIfCancellationRequested();
        var bindings = arguments is null ? null : RegistryJson.FromElement(arguments.RootElement, options.JsonLimits);
        cancellationToken.ThrowIfCancellationRequested();
        var groups = options.MessageGroups is null ? null : RegistryJson.FromElement(options.MessageGroups.RootElement, options.JsonLimits);
        cancellationToken.ThrowIfCancellationRequested();
        var resolved = EndpointTemplateExpansion.Resolve(owned, bindings, options, cancellationToken);
        EndpointDefinitionSemantics.Validate(resolved.RootElement, options.JsonLimits, cancellationToken);
        var evaluation = new EndpointDefinitionEvaluation(options, cancellationToken);
        var subscriptionFilter = EndpointDefinitionSemantics.ValidateConsumer(resolved.RootElement, evaluation);
        if (media || MediaEndpointSemantics.IsDraftMediaProtocol(EndpointDefinitionSemantics.Protocol(resolved.RootElement)))
        {
            MediaEndpointSemantics.DeferRuntimeChecks(resolved.RootElement, evaluation);
        }
        EndpointDefinitionMessageSet.Collect(resolved.RootElement, groups, evaluation);
        cancellationToken.ThrowIfCancellationRequested();
        var definition = new EndpointDefinition(owned, resolved, subscriptionFilter, evaluation);
        cancellationToken.ThrowIfCancellationRequested();
        return definition;
    }

    /// <summary>Validates and materializes an Endpoint under the Media Endpoints working-draft rules.</summary>
    public static EndpointDefinition MaterializeMedia(RegistryJson authored, RegistryJson? arguments = null,
        EndpointTemplateOptions? options = null, CancellationToken cancellationToken = default)
    {
        ValidateMediaAuthored(authored, options, cancellationToken);
        var definition = MaterializeCore(authored, arguments, options, media: true, cancellationToken);
        MediaEndpointSemantics.Validate(definition.Resolved.RootElement, resolved: true, cancellationToken);
        return definition;
    }
}
