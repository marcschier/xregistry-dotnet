// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;

namespace XRegistry.Models;

/// <summary>A successful WHIP session creation response, before WebRTC processes the answer.</summary>
public sealed record MediaWhipSession(Uri SessionUri, ReadOnlyMemory<byte> AnswerSdp, EntityTagHeaderValue? EntityTag)
{
    internal (string Username, string Password)? RestartCredentials { get; init; }

    /// <summary>Omits session URLs, signaling data and credentials from diagnostic text.</summary>
    public override string ToString() => nameof(MediaWhipSession);
}

/// <summary>Prepares and reads the initial HTTP exchange for RFC 9725 WHIP signaling.</summary>
public static class MediaWhipSignaling
{
    internal const string SdpMediaType = "application/sdp";
    private const string IceMediaType = "application/trickle-ice-sdpfrag";
    private static readonly UTF8Encoding s_utf8 = new(false, true);

    /// <summary>Prepares the selected producer's POST with the exact caller-generated SDP offer.</summary>
    /// <remarks>Does not send the request, add authorization, or negotiate WebRTC.</remarks>
    public static HttpRequestMessage CreateOfferRequest(EndpointDefinition endpoint, int addressIndex,
        ReadOnlyMemory<byte> offerSdp)
    {
        RequireWhipProducer(endpoint);
        var target = new Uri(endpoint.GetMediaEntryUri(addressIndex), UriKind.Absolute);
        return CreateSdpRequest(HttpMethod.Post, target, offerSdp);
    }

    /// <summary>Prepares a new offer POST after a method-preserving HTTP redirect.</summary>
    /// <remarks>Disable automatic redirects. Supply the actual previous POST URI and its exact SDP bytes.
    /// Authorize each destination, including where to send the SDP, and bound the number of hops.
    /// This does not send the request or forward credentials or other headers.</remarks>
    public static HttpRequestMessage CreateRedirectedOfferRequest(Uri previousPostUri, HttpResponseMessage response,
        ReadOnlyMemory<byte> offerSdp, Func<Uri, bool> authorizeDestination)
    {
        ArgumentNullException.ThrowIfNull(previousPostUri);
        ArgumentNullException.ThrowIfNull(response);
        ArgumentNullException.ThrowIfNull(authorizeDestination);
        if (!IsHttpsEndpoint(previousPostUri))
        {
            throw new ArgumentException("The previous signaling POST URI must be an HTTPS endpoint.", nameof(previousPostUri));
        }
        if (response.StatusCode is not (HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect))
        {
            throw new HttpRequestException("An offer redirect requires HTTP 307 or 308.", null, response.StatusCode);
        }
        var target = ReadHttpsLocation(previousPostUri, response, "The offer redirect requires one valid HTTPS Location.");
        if (target == previousPostUri)
        {
            throw new InvalidDataException("An offer redirect cannot target the same URI.");
        }
        if (!authorizeDestination(target))
        {
            throw new UnauthorizedAccessException("The signaling redirect destination is not authorized.");
        }
        return CreateSdpRequest(HttpMethod.Post, target, offerSdp);
    }

    /// <summary>Checks for receive-only DTLS-SRTP media and mappings for the producer's recognized codecs.</summary>
    /// <remarks>This checks SDP mappings, not offer/answer compatibility, codec parameter agreement, or DTLS/ICE negotiation.</remarks>
    public static IReadOnlyList<MediaRtpPayloadMapping> ReadReceivingMappings(EndpointDefinition endpoint, MediaWhipSession session,
        CancellationToken cancellationToken = default)
    {
        RequireWhipProducer(endpoint);
        ArgumentNullException.ThrowIfNull(session);
        return MediaRtpSessionDescription.Read(DecodeSdp(session.AnswerSdp, cancellationToken), "rtp",
            endpoint.GetProtocolOption("videocodec").GetString(), endpoint.GetProtocolOption("audiocodec").GetString(),
            MediaRtpSessionDescription.Mode.WhipAnswer, cancellationToken);
    }

    /// <summary>Checks the answer's receiving mappings against corresponding media sections in the submitted offer.</summary>
    /// <remarks>Checks sending direction, media identifier, codec, RTP profile, clock, encoding parameters, and H.264 packetization mode.
    /// It does not replace a WebRTC stack's full SDP offer/answer validation.</remarks>
    public static IReadOnlyList<MediaRtpPayloadMapping> ReadReceivingMappings(EndpointDefinition endpoint,
        MediaWhipSession session, ReadOnlyMemory<byte> offeredSdp, CancellationToken cancellationToken = default)
    {
        var answer = ReadReceivingMappings(endpoint, session, cancellationToken);
        var offered = MediaRtpSessionDescription.Read(DecodeSdp(offeredSdp, cancellationToken), null, null, null,
            MediaRtpSessionDescription.Mode.WhipOffer, cancellationToken);
        MediaRtpSessionDescription.CheckAnswerMappings(offered, answer, offerSends: true, cancellationToken);
        return answer;
    }

    internal static string DecodeSdp(ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (bytes.Length > MediaRtpSessionDescription.MaximumDescriptionLength)
        {
            throw new InvalidDataException("The signaling body exceeds the supported SDP byte limit.");
        }
        try
        {
            return s_utf8.GetString(bytes.Span);
        }
        catch (DecoderFallbackException exception)
        {
            throw new InvalidDataException("The signaling body is not valid UTF-8.", exception);
        }
    }

    private static void RequireWhipProducer(EndpointDefinition endpoint)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        if (endpoint.Protocol != "WebRTC" || !MediaEndpointSemantics.IsProducer(endpoint.Resolved.RootElement) ||
            endpoint.GetProtocolOption("signaling").GetString() != "WHIP/RFC9725")
        {
            throw new RegistryException(new("invalid_attribute", "/protocoloptions/signaling",
                "This operation requires a WebRTC producer using WHIP/RFC9725."));
        }
    }

    /// <summary>Reads the session URI and exact SDP answer from a checked HTTP creation response.</summary>
    /// <remarks>
    /// Supply the effective, authorized POST URI and already bounded response bytes. The caller must
    /// authorize the resulting session URI separately before using it and validate the answer with WebRTC.
    /// </remarks>
    public static MediaWhipSession ReadCreatedSession(Uri effectivePostUri, HttpResponseMessage response,
        ReadOnlyMemory<byte> answerSdp)
    {
        ArgumentNullException.ThrowIfNull(response);
        if (response.StatusCode != HttpStatusCode.Created)
        {
            throw new HttpRequestException("WHIP session creation requires HTTP 201.", null, response.StatusCode);
        }
        return ReadSessionSdp(effectivePostUri, response, answerSdp);
    }

    internal static MediaWhipSession ReadSessionSdp(Uri effectivePostUri, HttpResponseMessage response, ReadOnlyMemory<byte> answerSdp)
    {
        ArgumentNullException.ThrowIfNull(effectivePostUri);
        if (!IsHttpsEndpoint(effectivePostUri))
        {
            throw new ArgumentException("The effective signaling POST URI must be an HTTPS endpoint.", nameof(effectivePostUri));
        }
        if (!HasCompleteSdpMediaType(response.Content.Headers, SdpMediaType) ||
            answerSdp.IsEmpty)
        {
            throw new InvalidDataException("The signaling response requires a nonempty application/sdp offer or answer.");
        }
        if (answerSdp.Length > MediaRtpSessionDescription.MaximumDescriptionLength)
        {
            throw new InvalidDataException("The signaling response exceeds the supported SDP byte limit.");
        }
        var sessionUri = ReadHttpsLocation(effectivePostUri, response, "The signaling response requires one valid session Location.");
        return new(sessionUri, answerSdp.ToArray(), ReadIceTag(response));
    }

    private static Uri ReadHttpsLocation(Uri baseUri, HttpResponseMessage response, string message)
    {
        if (!response.Headers.NonValidated.TryGetValues("Location", out var locations) || locations.Count != 1)
        {
            throw new InvalidDataException(message);
        }
        var location = locations.ToString();
        if (location.Length == 0 || location.Contains('#') || !UriSyntax.IsReference(location, out _) ||
            EndpointDefinitionSemantics.ReferenceHasUserInfo(location) ||
            !Uri.TryCreate(baseUri, location, out var target) || !IsHttpsEndpoint(target) ||
            DocumentUriReference.ReinterpretsIpv4Host(location, target))
        {
            throw new InvalidDataException(message);
        }
        return target;
    }

    /// <summary>Prepares a WHIP PATCH carrying trickle ICE candidates for the current ICE session.</summary>
    public static HttpRequestMessage CreateTrickleIceRequest(MediaWhipSession session, ReadOnlyMemory<byte> fragment)
    {
        var url = RequireSessionUri(session);
        var tag = session.EntityTag;
        if (!IsStrongIceTag(tag))
        {
            throw new ArgumentException("Trickle ICE requires the current strong ICE entity-tag.", nameof(session));
        }
        return CreateIcePatch(url, fragment, tag!, restart: false);
    }

    /// <summary>Prepares a WHIP ICE restart PATCH with the wildcard precondition.</summary>
    public static HttpRequestMessage CreateIceRestartRequest(MediaWhipSession session, ReadOnlyMemory<byte> fragment)
    {
        var url = RequireSessionUri(session);
        return CreateIcePatch(url, fragment, EntityTagHeaderValue.Any, restart: true);
    }

    /// <summary>Prepares a WHIP restart PATCH and checks that it preserves the retained local SDP's ICE attributes.</summary>
    public static HttpRequestMessage CreateIceRestartRequest(MediaWhipSession session, ReadOnlyMemory<byte> fragment,
        ReadOnlyMemory<byte> previousLocalSdp)
    {
        var url = RequireSessionUri(session);
        if (previousLocalSdp.IsEmpty)
        {
            throw new ArgumentException("The retained local SDP cannot be empty.", nameof(previousLocalSdp));
        }
        return CreateIcePatch(url, fragment, EntityTagHeaderValue.Any, restart: true, previousLocalSdp: previousLocalSdp);
    }

    /// <summary>Checks the acknowledgment of a WHIP PATCH that only adds trickle ICE candidates.</summary>
    /// <remarks>A candidate acknowledgment does not change the ICE entity-tag.</remarks>
    public static void ValidateTrickleIceResponse(HttpResponseMessage response, ReadOnlyMemory<byte> responseBody)
    {
        ArgumentNullException.ThrowIfNull(response);
        if (response.StatusCode != HttpStatusCode.NoContent)
        {
            throw new HttpRequestException("A successful trickle ICE update requires HTTP 204.", null, response.StatusCode);
        }
        if (!responseBody.IsEmpty || response.Headers.NonValidated.Contains("ETag"))
        {
            throw new InvalidDataException("A trickle ICE acknowledgment must omit the body and entity-tag.");
        }
    }

    /// <summary>Reads a WHIP ICE restart answer and replacement entity-tag without changing the session URL.</summary>
    /// <remarks>Checks credential syntax and scope. The caller verifies the ICE generation and applies it to its WebRTC session.</remarks>
    public static (MediaWhipSession Session, ReadOnlyMemory<byte> AnswerFragment) ReadIceRestartResponse(
        MediaWhipSession session, HttpResponseMessage response, ReadOnlyMemory<byte> answerFragment)
    {
        _ = RequireSessionUri(session);
        ArgumentNullException.ThrowIfNull(response);
        if (response.StatusCode != HttpStatusCode.OK)
        {
            throw new HttpRequestException("A successful ICE restart requires HTTP 200.", null, response.StatusCode);
        }
        var tag = ReadIceTag(response);
        if (!HasCompleteSdpMediaType(response.Content.Headers, IceMediaType) ||
            answerFragment.IsEmpty || tag is null || tag.Equals(session.EntityTag))
        {
            throw new InvalidDataException("An ICE restart requires an SDP fragment and a new strong ICE entity-tag.");
        }
        if (answerFragment.Length > MediaRtpSessionDescription.MaximumDescriptionLength)
        {
            throw new InvalidDataException("The ICE restart response exceeds the supported SDP byte limit.");
        }
        var (mid, credentials) = ValidateIceFragment(answerFragment.Span, restart: true, maximumUfragLength: 256);
        var previous = session.RestartCredentials;
        if (!session.AnswerSdp.IsEmpty)
        {
            var original = ValidateRestartOptions(session.AnswerSdp.Span, answerFragment.Span, mid);
            previous ??= original;
        }
        ValidateNewCredentials(previous, credentials);
        return (session with { EntityTag = tag, RestartCredentials = credentials }, answerFragment.ToArray());
    }

    private static (string? Mid, (string Username, string Password)? Credentials) ValidateIceFragment(
        ReadOnlySpan<byte> fragment, bool restart, int maximumUfragLength)
    {
        var media = false;
        (string Username, string Password)? sessionCredentials = null;
        string? ufrag = null;
        string? password = null;
        string? mid = null;
        string? bundleTag = null;
        while (!fragment.IsEmpty)
        {
            var newline = fragment.IndexOf((byte)'\n');
            var line = newline < 0 ? fragment : fragment[..newline];
            fragment = newline < 0 ? [] : fragment[(newline + 1)..];
            if (newline >= 0 && line.EndsWith("\r"u8)) { line = line[..^1]; }
            if (line.Length < 2 || line[1] != '=' || line.ContainsAny((byte)0, (byte)'\r'))
            {
                throw new InvalidDataException("The ICE update contains a malformed SDP fragment field.");
            }
            if (line.StartsWith("m="u8))
            {
                if (media)
                {
                    throw new InvalidDataException("A max-BUNDLE ICE update can contain only one media section.");
                }
                CheckScope(ufrag, password, required: false);
                if (ufrag is not null) { sessionCredentials = (ufrag, password!); }
                media = true;
                ufrag = password = null;
            }
            else if (line.SequenceEqual("a=group:BUNDLE"u8) || line.StartsWith("a=group:BUNDLE "u8))
            {
                if (media || bundleTag is not null || ReadBundleTag(line) is not { } first)
                {
                    throw new InvalidDataException("An ICE update can declare one session-level BUNDLE group with a valid tag.");
                }
                bundleTag = first;
            }
            else if (line.StartsWith("a=mid:"u8))
            {
                var identifier = Encoding.Latin1.GetString(line[6..]);
                if (!media || mid is not null || !MediaRtpSessionDescription.IsMediaIdentifier(identifier))
                {
                    throw new InvalidDataException("An ICE update media identifier must be a unique media-level token.");
                }
                mid = identifier;
            }
            else if (line.StartsWith("a=candidate:"u8) || media && line.SequenceEqual("a=end-of-candidates"u8))
            {
                if (mid is null)
                {
                    throw new InvalidDataException("An ICE update candidate or media-level end marker requires a preceding media identifier.");
                }
                if (line.StartsWith("a=candidate:"u8))
                {
                    ValidateCandidate(line[12..]);
                }
            }
            else if (line.StartsWith("a=ice-ufrag:"u8))
            {
                if (ufrag is not null || !IsCredential(line[12..], 4, maximumUfragLength))
                {
                    throw new InvalidDataException("The ICE update contains an invalid or repeated username fragment.");
                }
                ufrag = Encoding.ASCII.GetString(line[12..]);
            }
            else if (line.StartsWith("a=ice-pwd:"u8))
            {
                if (password is not null || !IsCredential(line[10..], 22, 256))
                {
                    throw new InvalidDataException("The ICE update contains an invalid or repeated password.");
                }
                password = Encoding.ASCII.GetString(line[10..]);
            }
        }
        if (media && (mid is null || bundleTag is not null && bundleTag != mid))
        {
            throw new InvalidDataException("An ICE update media section requires a mid matching the BUNDLE tag when declared.");
        }
        CheckScope(ufrag, password, restart && sessionCredentials is null);
        return (mid, ufrag is null ? sessionCredentials : (ufrag, password!));

        static void CheckScope(string? ufrag, string? password, bool required)
        {
            if ((ufrag is null) != (password is null) || required && ufrag is null)
            {
                throw new InvalidDataException("ICE credentials must provide a complete username fragment and password pair in scope.");
            }
        }

        static void ValidateCandidate(ReadOnlySpan<byte> candidate)
        {
            var fields = Encoding.Latin1.GetString(candidate).Split(' ', 9);
            if (fields.Length < 8 ||
                fields[0].Length is < 1 or > 32 ||
                !fields[0].All(static c => char.IsAsciiLetterOrDigit(c) || c is '+' or '/') ||
                fields[1].Length > 3 ||
                !ushort.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out var component) ||
                component is < 1 or > 256 ||
                !IsToken(fields[2]) ||
                fields[3].Length > 10 ||
                !int.TryParse(fields[3], NumberStyles.None, CultureInfo.InvariantCulture, out var priority) || priority <= 0 ||
                fields[4].Length == 0 || !IsVisibleAscii(fields[4]) ||
                !ushort.TryParse(fields[5], NumberStyles.None, CultureInfo.InvariantCulture, out _) ||
                !fields[6].Equals("typ", StringComparison.OrdinalIgnoreCase) || !IsToken(fields[7]))
            {
                throw new InvalidDataException("An ICE candidate requires valid foundation, component, transport, priority, address, port and type fields.");
            }

            var relatedAddress = false;
            var relatedPort = false;
            var tcpType = false;
            var tcp = fields[2].Equals("TCP", StringComparison.OrdinalIgnoreCase);
            if (fields.Length == 9)
            {
                var extensions = fields[8].Split(' ');
                if (extensions.Length % 2 != 0)
                {
                    throw new InvalidDataException("ICE candidate extensions require name and value pairs.");
                }
                for (var index = 0; index < extensions.Length; index += 2)
                {
                    var name = extensions[index];
                    var value = extensions[index + 1];
                    if (!IsToken(name) || !IsVisibleAscii(value))
                    {
                        throw new InvalidDataException("An ICE candidate extension requires a valid name and visible ASCII value.");
                    }
                    if (name.Equals("raddr", StringComparison.OrdinalIgnoreCase))
                    {
                        if (relatedAddress || value.Length == 0)
                        {
                            throw new InvalidDataException("An ICE candidate related address must be nonempty and cannot repeat.");
                        }
                        relatedAddress = true;
                    }
                    else if (name.Equals("rport", StringComparison.OrdinalIgnoreCase))
                    {
                        if (relatedPort || !ushort.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out _))
                        {
                            throw new InvalidDataException("An ICE candidate related port must be valid and cannot repeat.");
                        }
                        relatedPort = true;
                    }
                    else if (tcp && name.Equals("tcptype", StringComparison.OrdinalIgnoreCase))
                    {
                        if (tcpType || value.ToLowerInvariant() is not ("active" or "passive" or "so"))
                        {
                            throw new InvalidDataException("An ICE-TCP candidate must declare one valid tcptype.");
                        }
                        tcpType = true;
                    }
                }
            }
            if (tcp && !tcpType)
            {
                throw new InvalidDataException("An ICE-TCP candidate must declare one valid tcptype.");
            }
            var type = fields[7].ToLowerInvariant();
            if (relatedAddress != relatedPort ||
                type == "host" && relatedAddress ||
                type is ("srflx" or "prflx" or "relay") && !relatedAddress)
            {
                throw new InvalidDataException("An ICE candidate must supply a related address and port for reflexive and relay types, but not for host candidates.");
            }

            static bool IsToken(string value) =>
                value.Length != 0 && value.All(static c => char.IsAsciiLetterOrDigit(c) ||
                    c is '-' or '.' or '!' or '%' or '*' or '_' or '+' or '`' or '\'' or '~');

            static bool IsVisibleAscii(string value) => value.All(static c => c is >= '!' and <= '~');
        }

        static bool IsCredential(ReadOnlySpan<byte> value, int minimum, int maximum)
        {
            if (value.Length < minimum || value.Length > maximum) { return false; }
            foreach (var character in value)
            {
                if (character is not (>= (byte)'A' and <= (byte)'Z' or >= (byte)'a' and <= (byte)'z' or
                    >= (byte)'0' and <= (byte)'9' or (byte)'+' or (byte)'/')) { return false; }
            }
            return true;
        }
    }

    private static string? ReadBundleTag(ReadOnlySpan<byte> line)
    {
        var members = line[14..].Trim((byte)' ');
        var separator = members.IndexOf((byte)' ');
        var first = Encoding.Latin1.GetString(separator < 0 ? members : members[..separator]);
        return MediaRtpSessionDescription.IsMediaIdentifier(first) ? first : null;
    }

    private static void ValidateNewCredentials((string Username, string Password)? previous,
        (string Username, string Password)? current)
    {
        if (previous is { } original && current is { } replacement &&
            (original.Username == replacement.Username || original.Password == replacement.Password))
        {
            throw new InvalidDataException("An ICE restart must change both the username fragment and password.");
        }
    }

    private static (string Username, string Password)? ValidateRestartOptions(
        ReadOnlySpan<byte> previous, ReadOnlySpan<byte> answer, string? mid)
    {
        if (previous.Length > MediaRtpSessionDescription.MaximumDescriptionLength)
        {
            throw new InvalidDataException("The retained SDP exceeds the supported SDP byte limit.");
        }
        var expected = ReadOptions(previous, mid);
        if (mid is not null && expected.HasMedia && !expected.FoundMedia)
        {
            throw new InvalidDataException("An ICE restart must name a media section in the previous SDP.");
        }
        if (mid is not null && expected.BundleTag is { } tag && mid != tag)
        {
            throw new InvalidDataException("An ICE restart must name the BUNDLE transport from the previous SDP.");
        }
        var actual = ReadOptions(answer, mid);
        if (expected.Lite != actual.Lite || expected.Pacing != actual.Pacing ||
            !SameOptions(expected.Session, actual.Session) || !SameOptions(expected.Media, actual.Media))
        {
            throw new InvalidDataException("An ICE restart must preserve the previous SDP's ICE options, pacing and lite attributes.");
        }
        return expected.Credentials;

        static bool SameOptions(HashSet<string>? previous, HashSet<string>? current) =>
            previous is null ? current is null : current is not null && previous.SetEquals(current);

        static (bool Lite, ulong? Pacing, HashSet<string>? Session, HashSet<string>? Media, bool HasMedia, bool FoundMedia,
            (string Username, string Password)? Credentials, string? BundleTag) ReadOptions(
            ReadOnlySpan<byte> description, string? selectedMid)
        {
            var lite = false;
            ulong? pacing = null;
            HashSet<string>? sessionOptions = null;
            HashSet<string>? mediaOptions = null;
            HashSet<string>? currentOptions = null;
            string? currentMid = null;
            string? bundleTag = null;
            var groupCount = 0;
            (string? Username, string? Password) sessionCredentials = default;
            (string? Username, string? Password) mediaCredentials = default;
            (string? Username, string? Password) currentCredentials = default;
            var media = false;
            var foundMedia = false;
            while (!description.IsEmpty)
            {
                var newline = description.IndexOf((byte)'\n');
                var line = newline < 0 ? description : description[..newline];
                description = newline < 0 ? [] : description[(newline + 1)..];
                if (line.EndsWith("\r"u8)) { line = line[..^1]; }
                if (line.StartsWith("m="u8))
                {
                    CaptureMediaOptions();
                    media = true;
                    currentOptions = null;
                    currentMid = null;
                    currentCredentials = default;
                }
                else if (!media && line.StartsWith("a=group:BUNDLE "u8))
                {
                    if (++groupCount == 1)
                    {
                        bundleTag = ReadBundleTag(line);
                        selectedMid ??= bundleTag;
                    }
                }
                else if (media && line.StartsWith("a=mid:"u8))
                {
                    currentMid = Encoding.Latin1.GetString(line[6..]);
                }
                else if (line.SequenceEqual("a=ice-lite"u8))
                {
                    if (media || lite) { throw new InvalidDataException("ICE lite must be declared once at session level."); }
                    lite = true;
                }
                else if (line.StartsWith("a=ice-pacing:"u8))
                {
                    var value = Encoding.Latin1.GetString(line[13..]);
                    if (media || pacing.HasValue || value.Length is < 1 or > 10 ||
                        !ulong.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed))
                    {
                        throw new InvalidDataException("ICE pacing requires one numeric session-level value.");
                    }
                    pacing = parsed;
                }
                else if (line.StartsWith("a=ice-options:"u8))
                {
                    ref var options = ref (media ? ref currentOptions : ref sessionOptions);
                    var values = Encoding.Latin1.GetString(line[14..]).Split(' ');
                    if (options is not null || values.Any(static value => value.Length == 0 ||
                        !value.All(static c => char.IsAsciiLetterOrDigit(c) || c is '+' or '/')))
                    {
                        throw new InvalidDataException("ICE options require one list of valid option tags per section.");
                    }
                    options = new(values, StringComparer.Ordinal);
                }
                else if (line.StartsWith("a=ice-ufrag:"u8))
                {
                    if (media) { currentCredentials.Username = Encoding.Latin1.GetString(line[12..]); }
                    else { sessionCredentials.Username = Encoding.Latin1.GetString(line[12..]); }
                }
                else if (line.StartsWith("a=ice-pwd:"u8))
                {
                    if (media) { currentCredentials.Password = Encoding.Latin1.GetString(line[10..]); }
                    else { sessionCredentials.Password = Encoding.Latin1.GetString(line[10..]); }
                }
            }
            CaptureMediaOptions();
            var effective = mediaCredentials != default ? mediaCredentials : sessionCredentials;
            return (lite, pacing, sessionOptions, mediaOptions, media, foundMedia,
                effective is ({ } username, { } password) ? (username, password) : null,
                groupCount == 1 ? bundleTag : null);

            void CaptureMediaOptions()
            {
                if (selectedMid is null || currentMid != selectedMid) { return; }
                foundMedia = true;
                mediaOptions = currentOptions;
                mediaCredentials = currentCredentials;
            }
        }
    }

    /// <summary>Prepares a DELETE to the authorized WHIP session URL without an ICE precondition.</summary>
    public static HttpRequestMessage CreateTerminationRequest(MediaWhipSession session) =>
        new(HttpMethod.Delete, RequireSessionUri(session));

    internal static HttpRequestMessage CreateSdpRequest(HttpMethod method, Uri url, ReadOnlyMemory<byte> sdp)
    {
        if (sdp.IsEmpty) { throw new ArgumentException("A signaling SDP body cannot be empty.", nameof(sdp)); }
        ArgumentOutOfRangeException.ThrowIfGreaterThan(sdp.Length, MediaRtpSessionDescription.MaximumDescriptionLength, nameof(sdp));
        var content = new ByteArrayContent(sdp.ToArray());
        content.Headers.ContentType = new MediaTypeHeaderValue(SdpMediaType);
        return new HttpRequestMessage(method, url) { Content = content };
    }

    private static HttpRequestMessage CreateIcePatch(Uri url, ReadOnlyMemory<byte> fragment, EntityTagHeaderValue tag, bool restart,
        ReadOnlyMemory<byte> previousLocalSdp = default)
    {
        if (fragment.IsEmpty) { throw new ArgumentException("An ICE fragment cannot be empty.", nameof(fragment)); }
        ArgumentOutOfRangeException.ThrowIfGreaterThan(fragment.Length, MediaRtpSessionDescription.MaximumDescriptionLength, nameof(fragment));
        var (mid, credentials) = ValidateIceFragment(fragment.Span, restart, maximumUfragLength: 32);
        if (!previousLocalSdp.IsEmpty)
        {
            var previous = ValidateRestartOptions(previousLocalSdp.Span, fragment.Span, mid);
            ValidateNewCredentials(previous, credentials);
        }
        var content = new ByteArrayContent(fragment.ToArray());
        content.Headers.ContentType = new MediaTypeHeaderValue(IceMediaType);
        var request = new HttpRequestMessage(HttpMethod.Patch, url) { Content = content };
        request.Headers.IfMatch.Add(tag);
        return request;
    }

    private static Uri RequireSessionUri(MediaWhipSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (session.SessionUri is not { } uri || !IsHttpsEndpoint(uri))
        {
            throw new ArgumentException("Signaling requires an HTTPS session URL.", nameof(session));
        }
        return uri;
    }

    private static bool IsStrongIceTag(EntityTagHeaderValue? tag) => tag is { IsWeak: false, Tag: not "*" };

    internal static EntityTagHeaderValue? ReadIceTag(HttpResponseMessage response)
    {
        if (!response.Headers.NonValidated.TryGetValues("ETag", out var values)) { return null; }
        if (values.Count != 1 || !EntityTagHeaderValue.TryParse(values.ToString(), out var tag) || !IsStrongIceTag(tag))
        {
            throw new InvalidDataException("An ICE entity-tag must be a single strong tag.");
        }
        return tag;
    }

    internal static bool HasCompleteSdpMediaType(HttpContentHeaders headers, string expected) =>
        headers.NonValidated.TryGetValues("Content-Type", out var fields) && fields.Count == 1 &&
        IsSdpMediaType(fields.First(), expected) && !headers.NonValidated.Contains("Content-Range") &&
        (!headers.NonValidated.TryGetValues("Content-Encoding", out var encodings) ||
            encodings.Count == 1 && string.Equals(encodings.ToString().Trim(), "identity", StringComparison.OrdinalIgnoreCase));

    internal static bool IsSdpMediaType(string value, string expected)
    {
        if (!MediaTypeHeaderValue.TryParse(value, out var mediaType) ||
            !string.Equals(mediaType.MediaType, expected, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return mediaType.Parameters.All(parameter => parameter.Value is not null && names.Add(parameter.Name));
    }

    internal static bool IsHttpsEndpoint(Uri uri) =>
        uri.IsAbsoluteUri && uri.Scheme == Uri.UriSchemeHttps && uri.Host.Length != 0 && uri.IsWellFormedOriginalString() &&
        !uri.OriginalString.Contains('#') && !EndpointDefinitionSemantics.ReferenceHasUserInfo(uri.OriginalString) &&
        uri.UserInfo.Length == 0 && !DocumentUriReference.ReinterpretsIpv4Host(uri.OriginalString, uri) &&
        !DocumentUriReference.HasIpv6Scope(uri);
}
