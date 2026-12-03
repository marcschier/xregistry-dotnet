// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Collections.ObjectModel;
using System.Globalization;
using XRegistry.Http;

namespace XRegistry.Models;

/// <summary>Initial packet coordinates for an RTSP/2.0 track and RTP synchronization source.</summary>
public sealed record MediaRtspSsrcStart(Uri TrackUri, uint SynchronizationSource, ushort? SequenceNumber, uint? RtpTimestamp);

/// <summary>Current RTSP/2.0 NPT position, scale and corresponding RTP packet coordinates.</summary>
public sealed record MediaRtspPlaybackSynchronization(string? Range, string? Scale, IReadOnlyList<MediaRtspSsrcStart> Tracks);

public static partial class MediaRtspSignaling
{
    /// <summary>Requests the current playback point and RTP synchronization for an RTSP/2.0 session.</summary>
    public static byte[] CreatePlaybackSynchronizationRequest(EndpointDefinition endpoint, Uri requestUri,
        int cseq, string sessionId, Func<Uri, bool> authorizeDestination)
    {
        RequireModernPlaybackQuery(endpoint);
        ArgumentNullException.ThrowIfNull(sessionId);
        return CreateSessionRequest(endpoint, requestUri, cseq, sessionId, authorizeDestination,
            "GET_PARAMETER", "Range:\r\nRTP-Info:\r\n", producer: false);
    }

    /// <summary>Reads the current playback point and RTP coordinates for the supplied session and SETUP tracks.</summary>
    /// <remarks>The caller supplies the session's current Play state. Relative RTP-Info track
    /// references use the GET_PARAMETER request URI. No URI is opened.</remarks>
    public static MediaRtspPlaybackSynchronization ReadPlaybackSynchronizationResponse(EndpointDefinition endpoint,
        Uri requestUri, int cseq, string sessionId, bool isPlaying, ReadOnlyMemory<byte> response,
        IReadOnlyList<Uri> setupTrackUris)
    {
        var headers = ReadPlaybackQueryHeaders(endpoint, cseq, sessionId, response);
        ArgumentNullException.ThrowIfNull(requestUri);
        _ = RequireRtspUri(requestUri.OriginalString);
        if (!headers.TryGetValue("Range", out var range) || !headers.TryGetValue("RTP-Info", out var rtpInfo))
        {
            throw new InvalidDataException("The RTSP GET_PARAMETER response requires both Range and RTP-Info headers.");
        }
        if ((isPlaying || range.Length != 0) &&
            (!IsNormalPlayTimeRange(range) || ReadNumericNptBounds(range).Start is null))
        {
            throw new InvalidDataException("The RTSP GET_PARAMETER response requires an explicit numeric NPT position.");
        }
        if (isPlaying != (rtpInfo.Length != 0))
        {
            throw new InvalidDataException("The RTSP GET_PARAMETER RTP-Info value must be present in Play state and empty otherwise.");
        }
        if (headers.TryGetValue("Scale", out var scale) && !IsScale(scale))
        {
            throw new InvalidDataException("The RTSP GET_PARAMETER response contains an invalid Scale value.");
        }
        var tracks = CheckSetupTracks(ReadSsrcStarts(requestUri, rtpInfo), setupTrackUris);
        return new(range.Length == 0 ? null : range, scale, tracks);
    }

    /// <summary>Reads RTP-Info coordinates from a checked RTSP/2.0 PLAY response.</summary>
    /// <remarks>Relative track URIs use the PLAY request URI. Match the results to the track URIs
    /// used in SETUP before using the coordinates. No URI is opened.</remarks>
    public static IReadOnlyList<MediaRtspSsrcStart> ReadPlaybackSsrcStarts(EndpointDefinition endpoint, Uri requestUri,
        int cseq, MediaRtspPlaybackSetup setup, ReadOnlyMemory<byte> response)
    {
        ValidateRtpInfoRequest(endpoint, requestUri);
        var details = ReadPlaybackPlayDetails(endpoint, cseq, setup, response);
        return ReadSsrcStarts(requestUri, details.RtpInfo);
    }

    /// <summary>Reads interleaved RTP-Info and rejects tracks not established by the supplied SETUP URIs.</summary>
    public static IReadOnlyList<MediaRtspSsrcStart> ReadPlaybackSsrcStarts(EndpointDefinition endpoint, Uri requestUri,
        int cseq, MediaRtspPlaybackSetup setup, ReadOnlyMemory<byte> response, IReadOnlyList<Uri> setupTrackUris) =>
        CheckSetupTracks(ReadPlaybackSsrcStarts(endpoint, requestUri, cseq, setup, response), setupTrackUris);

    /// <summary>Reads RTP-Info coordinates from a checked RTSP/2.0 PLAY response for a UDP session.</summary>
    /// <remarks>Relative track URIs use the PLAY request URI. Match the results to the track URIs
    /// used in SETUP before using the coordinates. No URI is opened.</remarks>
    public static IReadOnlyList<MediaRtspSsrcStart> ReadUdpPlaybackSsrcStarts(EndpointDefinition endpoint, Uri requestUri,
        int cseq, MediaRtspUdpPlaybackSetup setup, ReadOnlyMemory<byte> response)
    {
        ValidateRtpInfoRequest(endpoint, requestUri);
        var details = ReadUdpPlaybackPlayDetails(endpoint, cseq, setup, response);
        return ReadSsrcStarts(requestUri, details.RtpInfo);
    }

    /// <summary>Reads UDP RTP-Info and rejects tracks not established by the supplied SETUP URIs.</summary>
    public static IReadOnlyList<MediaRtspSsrcStart> ReadUdpPlaybackSsrcStarts(EndpointDefinition endpoint, Uri requestUri,
        int cseq, MediaRtspUdpPlaybackSetup setup, ReadOnlyMemory<byte> response, IReadOnlyList<Uri> setupTrackUris) =>
        CheckSetupTracks(ReadUdpPlaybackSsrcStarts(endpoint, requestUri, cseq, setup, response), setupTrackUris);

    private static IReadOnlyList<MediaRtspSsrcStart> CheckSetupTracks(IReadOnlyList<MediaRtspSsrcStart> starts,
        IReadOnlyList<Uri> setupTrackUris)
    {
        ArgumentNullException.ThrowIfNull(setupTrackUris);
        if (setupTrackUris.Count == 0)
        {
            throw new ArgumentException("Supply at least one successfully established SETUP track URI.", nameof(setupTrackUris));
        }
        var known = new HashSet<Uri>(DocumentUriReference.DocumentIdentityComparer);
        foreach (var uri in setupTrackUris)
        {
            ArgumentNullException.ThrowIfNull(uri);
            known.Add(RequireRtspUri(uri.OriginalString));
        }
        foreach (var start in starts)
        {
            if (!known.Contains(start.TrackUri))
            {
                throw new InvalidDataException("The RTSP/2.0 RTP-Info names a track not established by SETUP.");
            }
        }
        return starts;
    }

    private static ReadOnlyCollection<MediaRtspSsrcStart> ReadSsrcStarts(Uri requestUri, string? rtpInfo)
    {
        if (string.IsNullOrEmpty(rtpInfo)) { return Array.AsReadOnly(Array.Empty<MediaRtspSsrcStart>()); }
        var reader = new RtpInfoReader(rtpInfo.AsSpan());
        var result = new List<MediaRtspSsrcStart>();
        var tracks = new Dictionary<Uri, HashSet<uint>>(DocumentUriReference.DocumentIdentityComparer);
        do
        {
            reader.RequireName("url");
            reader.Require('=');
            var reference = reader.ReadQuotedValue();
            if (reference.IndexOf('\\') >= 0 || reference.SequenceEqual("*")) { throw InvalidRtpInfo(); }
            var track = ResolveControlUri(requestUri, reference.ToString());
            if (!tracks.TryGetValue(track, out var sources))
            {
                sources = [];
                tracks.Add(track, sources);
            }
            if (!reader.SkipWhitespace()) { throw InvalidRtpInfo(); }
            do
            {
                reader.RequireName("ssrc");
                reader.Require('=');
                var token = reader.ReadToken();
                if (token.Length != 8 || !uint.TryParse(token, NumberStyles.AllowHexSpecifier,
                    CultureInfo.InvariantCulture, out var ssrc) || !sources.Add(ssrc))
                {
                    throw InvalidRtpInfo();
                }
                reader.Require(':');
                ushort? sequence = null;
                uint? timestamp = null;
                bool hasWhitespace;
                do
                {
                    var name = reader.ReadToken();
                    var hasValue = reader.Take('=');
                    if (name.Equals("seq", StringComparison.OrdinalIgnoreCase))
                    {
                        if (!hasValue || sequence.HasValue) { throw InvalidRtpInfo(); }
                        var value = reader.ReadToken();
                        if (value.Length > 5 || !ushort.TryParse(value, NumberStyles.None,
                            CultureInfo.InvariantCulture, out var number)) { throw InvalidRtpInfo(); }
                        sequence = number;
                    }
                    else if (name.Equals("rtptime", StringComparison.OrdinalIgnoreCase))
                    {
                        if (!hasValue || timestamp.HasValue) { throw InvalidRtpInfo(); }
                        var value = reader.ReadToken();
                        if (value.Length > 10 || !uint.TryParse(value, NumberStyles.None,
                            CultureInfo.InvariantCulture, out var number)) { throw InvalidRtpInfo(); }
                        timestamp = number;
                    }
                    else if (hasValue)
                    {
                        reader.SkipValue();
                    }
                    hasWhitespace = reader.SkipWhitespace();
                } while (reader.Take(';'));

                result.Add(new(track, ssrc, sequence, timestamp));
                if (reader.AtTrackEnd) { break; }
                if (!hasWhitespace) { throw InvalidRtpInfo(); }
            } while (true);
        } while (reader.Take(','));
        if (!reader.AtEnd) { throw InvalidRtpInfo(); }
        return result.AsReadOnly();
    }

    private static void ValidateRtpInfoRequest(EndpointDefinition endpoint, Uri requestUri)
    {
        RequireRequestRole(endpoint, announce: false);
        ArgumentNullException.ThrowIfNull(requestUri);
        if (endpoint.Protocol != "RTSP/2.0")
        {
            throw new ArgumentException("SSRC-qualified RTP-Info requires RTSP/2.0.", nameof(endpoint));
        }
        _ = RequireRtspUri(requestUri.OriginalString);
    }

    private static InvalidDataException InvalidRtpInfo() => new("The RTSP/2.0 RTP-Info header contains invalid or repeated track coordinates.");

    private ref struct RtpInfoReader(ReadOnlySpan<char> input)
    {
        private ReadOnlySpan<char> _input = input;

        internal readonly bool AtEnd => _input.IsEmpty;
        internal readonly bool AtTrackEnd => _input.IsEmpty || _input[0] == ',';

        internal bool SkipWhitespace()
        {
            var length = _input.Length;
            _input = _input.TrimStart(" \t");
            return _input.Length != length;
        }

        internal bool Take(char expected)
        {
            var input = _input.TrimStart(" \t");
            if (input.IsEmpty || input[0] != expected) { return false; }
            _input = input[1..];
            SkipWhitespace();
            return true;
        }

        internal void Require(char expected)
        {
            if (!Take(expected)) { throw InvalidRtpInfo(); }
        }

        internal void RequireName(string name)
        {
            if (!ReadToken().Equals(name, StringComparison.OrdinalIgnoreCase)) { throw InvalidRtpInfo(); }
        }

        internal ReadOnlySpan<char> ReadToken()
        {
            SkipWhitespace();
            var length = 0;
            while (length < _input.Length && RegistryHeaderEncoding.IsTokenCharacter(_input[length])) { length++; }
            if (length == 0) { throw InvalidRtpInfo(); }
            var value = _input[..length];
            _input = _input[length..];
            return value;
        }

        internal ReadOnlySpan<char> ReadQuotedValue()
        {
            if (_input.IsEmpty || _input[0] != '"') { throw InvalidRtpInfo(); }
            for (var index = 1; index < _input.Length; index++)
            {
                var character = _input[index];
                if (character == '\\')
                {
                    if (++index == _input.Length || _input[index] is not ('\\' or '"')) { throw InvalidRtpInfo(); }
                }
                else if (character == '"')
                {
                    var value = _input[1..index];
                    _input = _input[(index + 1)..];
                    return value;
                }
                else if (character < ' ' || character == '\x7f') { throw InvalidRtpInfo(); }
            }
            throw InvalidRtpInfo();
        }

        internal void SkipValue()
        {
            if (!_input.IsEmpty && _input[0] == '"')
            {
                _ = ReadQuotedValue();
            }
            else if (!_input.IsEmpty && _input[0] == '[')
            {
                var end = _input.IndexOf(']');
                if (end < 0 || !UriSyntax.IsReference("rtsp://" + _input[..(end + 1)].ToString(), out _))
                {
                    throw InvalidRtpInfo();
                }
                _input = _input[(end + 1)..];
            }
            else
            {
                _ = ReadToken();
            }
        }
    }
}
