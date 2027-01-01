// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace XRegistry.Models;

/// <summary>The pinned WHEP draft's SDP answer or a counter-offer awaiting an answer PATCH.</summary>
public sealed record MediaWhepOfferResponse(Uri SessionUri, ReadOnlyMemory<byte> Sdp, DateTimeOffset? CounterOfferExpiresAt,
    EntityTagHeaderValue? EntityTag)
{
    internal bool IsCounterOfferSdp { get; init; }
    internal (string Username, string Password)? RestartCredentials { get; init; }

    /// <summary>Omits session URLs, signaling data and credentials from diagnostic text.</summary>
    public override string ToString() => nameof(MediaWhepOfferResponse);
}

/// <summary>Prepares and reads HTTP setup for draft-ietf-wish-whep-03 only.</summary>
public static class MediaWhepSignaling
{
    /// <summary>Prepares the selected consumer's POST with exact caller-generated SDP.</summary>
    public static HttpRequestMessage CreateOfferRequest(EndpointDefinition endpoint, int addressIndex,
        ReadOnlyMemory<byte> offerSdp)
    {
        RequirePlayer(endpoint);
        return MediaWhipSignaling.CreateSdpRequest(HttpMethod.Post,
            new Uri(endpoint.GetMediaEntryUri(addressIndex), UriKind.Absolute), offerSdp);
    }

    private static void RequirePlayer(EndpointDefinition endpoint)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        if (endpoint.Protocol != "WebRTC" || MediaEndpointSemantics.IsProducer(endpoint.Resolved.RootElement) ||
            endpoint.GetProtocolOption("signaling").GetString() != MediaEndpointSemantics.WhepSignaling)
        {
            throw new RegistryException(new("invalid_attribute", "/protocoloptions/signaling",
                "The offer requires a WebRTC consumer using the pinned WHEP draft."));
        }
    }

    /// <inheritdoc cref="MediaWhipSignaling.CreateRedirectedOfferRequest"/>
    public static HttpRequestMessage CreateRedirectedOfferRequest(Uri previousPostUri, HttpResponseMessage response,
        ReadOnlyMemory<byte> offerSdp, Func<Uri, bool> authorizeDestination) =>
        MediaWhipSignaling.CreateRedirectedOfferRequest(previousPostUri, response, offerSdp, authorizeDestination);

    /// <summary>Reads a created session answer or an SDP counter-offer from a bounded response.</summary>
    /// <remarks>
    /// Supply the effective, authorized POST URI. When neither valid-until nor Date is supplied,
    /// the POST start time bounds the default 30-second window conservatively. Authorize the
    /// returned session URL separately before issuing any request.
    /// </remarks>
    public static MediaWhepOfferResponse ReadOfferResponse(Uri effectivePostUri, HttpResponseMessage response,
        ReadOnlyMemory<byte> sdp, DateTimeOffset postStartedAt)
    {
        ArgumentNullException.ThrowIfNull(response);
        if (response.StatusCode is not (HttpStatusCode.Created or HttpStatusCode.NotAcceptable))
        {
            throw new HttpRequestException("WHEP setup requires HTTP 201 or an SDP counter-offer on HTTP 406.", null, response.StatusCode);
        }
        var session = MediaWhipSignaling.ReadSessionSdp(effectivePostUri, response, sdp);
        DateTimeOffset? expiresAt = null;
        if (response.StatusCode == HttpStatusCode.NotAcceptable)
        {
            var parameters = response.Content.Headers.ContentType!.Parameters;
            foreach (var parameter in parameters)
            {
                if (!parameter.Name.Equals("valid-until", StringComparison.OrdinalIgnoreCase)) { continue; }
                var text = parameter.Value ?? "";
                if (text.Length > 1 && text[0] == '"' && text[^1] == '"') { text = text[1..^1]; }
                if (expiresAt.HasValue || !TryParseHttpDate(text, postStartedAt, out var deadline))
                {
                    throw new InvalidDataException("A WHEP counter-offer requires a single well-formed valid-until HTTP date when supplied.");
                }
                expiresAt = deadline;
            }
            if (!expiresAt.HasValue)
            {
                var sentAt = postStartedAt.ToUniversalTime();
                if (response.Headers.NonValidated.TryGetValues("Date", out var dates) &&
                    (dates.Count != 1 || !TryParseHttpDate(dates.ToString(), postStartedAt, out sentAt)))
                {
                    throw new InvalidDataException("A WHEP counter-offer requires one well-formed Date header when used for the default deadline.");
                }
                if (sentAt > DateTimeOffset.MaxValue.AddSeconds(-30))
                {
                    throw new InvalidDataException("The WHEP counter-offer time is out of range.");
                }
                expiresAt = sentAt.AddSeconds(30);
            }
        }
        return new(session.SessionUri, session.AnswerSdp, expiresAt, session.EntityTag) { IsCounterOfferSdp = expiresAt.HasValue };
    }

    /// <summary>Reads the server's sending RTP mappings from the WHEP answer or counter-offer.</summary>
    /// <remarks>Validates media directions and DTLS-SRTP profiles, not full offer/answer agreement or transport setup.</remarks>
    public static IReadOnlyList<MediaRtpPayloadMapping> ReadSendingMappings(MediaWhepOfferResponse response,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(response);
        var mode = response.IsCounterOfferSdp || response.CounterOfferExpiresAt.HasValue
            ? MediaRtpSessionDescription.Mode.WhepCounterOffer : MediaRtpSessionDescription.Mode.WhepAnswer;
        var mappings = MediaRtpSessionDescription.Read(MediaWhipSignaling.DecodeSdp(response.Sdp, cancellationToken),
            null, null, null, mode, cancellationToken);
        if (!mappings.Any(static mapping => mapping.CanSend))
        {
            throw new InvalidDataException("The WHEP response has no sending RTP mapping.");
        }
        return mappings;
    }

    /// <summary>Checks caller-generated WHEP SDP and returns its playback RTP mappings.</summary>
    /// <param name="sdp">The exact player offer or answer bytes.</param>
    /// <param name="answersCounterOffer">True for an answer to a server counter-offer; false for the initial player offer.</param>
    /// <param name="cancellationToken">A token to cancel SDP parsing.</param>
    /// <remarks>Checks receiving direction and DTLS-SRTP, not negotiation against another description.</remarks>
    public static IReadOnlyList<MediaRtpPayloadMapping> ReadReceivingMappings(ReadOnlyMemory<byte> sdp,
        bool answersCounterOffer, CancellationToken cancellationToken = default)
    {
        var mode = answersCounterOffer ? MediaRtpSessionDescription.Mode.WhepPlayerAnswer :
            MediaRtpSessionDescription.Mode.WhepPlayerOffer;
        var mappings = MediaRtpSessionDescription.Read(MediaWhipSignaling.DecodeSdp(sdp, cancellationToken),
            null, null, null, mode, cancellationToken);
        if (!mappings.Any(static mapping => mapping.CanReceive))
        {
            throw new InvalidDataException("The WHEP player SDP has no receiving RTP mapping.");
        }
        return mappings;
    }

    /// <summary>Checks WHEP playback mappings across the server and player SDP.</summary>
    /// <param name="response">The server's answer or counter-offer.</param>
    /// <param name="playerSdp">The initial player offer for a server answer, or the player answer for a server counter-offer.</param>
    /// <param name="cancellationToken">A token to cancel SDP parsing and comparison.</param>
    /// <remarks>Checks accepted mappings by media section, identifier and codec. This is not full WebRTC negotiation.</remarks>
    public static void ValidatePlaybackMappings(MediaWhepOfferResponse response, ReadOnlyMemory<byte> playerSdp,
        CancellationToken cancellationToken = default) =>
        _ = CheckPlaybackMappings(response, playerSdp, cancellationToken);

    /// <summary>Checks a shared channel and requires the provider to admit the negotiated WHEP output.</summary>
    /// <remarks>Validate the actual ingest with <see cref="EndpointDefinition.ValidateMediaInput"/> first.
    /// The provider receives the active mappings from the answer, not all offered alternatives. It must
    /// confirm that it can supply every negotiated media section, including any required conversion.
    /// A matching channel alone grants no permission to send. Reject or close the session on failure.</remarks>
    public static void ValidateChannelPlayback(EndpointDefinition producer, EndpointDefinition player,
        MediaWhepOfferResponse response, ReadOnlyMemory<byte> playerSdp,
        Func<IReadOnlyList<MediaRtpPayloadMapping>, bool> canSupply, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(producer);
        ArgumentNullException.ThrowIfNull(canSupply);
        cancellationToken.ThrowIfCancellationRequested();
        RequirePlayer(player);
        if (!MediaEndpointSemantics.IsDraftMediaProtocol(producer.Protocol) ||
            !MediaEndpointSemantics.IsProducer(producer.Resolved.RootElement) ||
            !producer.Resolved.RootElement.TryGetProperty("channel", out var channel) ||
            channel.ValueKind != JsonValueKind.String || string.IsNullOrEmpty(channel.GetString()) ||
            !player.Resolved.RootElement.TryGetProperty("channel", out var output) ||
            output.ValueKind != JsonValueKind.String || !output.ValueEquals(channel.GetString()))
        {
            throw new RegistryException(new("invalid_attribute", "/channel",
                "Playback requires a media producer and player on the same explicit channel."));
        }
        var answer = CheckPlaybackMappings(response, playerSdp, cancellationToken);
        var active = answer.Where(static mapping => mapping.CanSend || mapping.CanReceive).ToArray();
        cancellationToken.ThrowIfCancellationRequested();
        var admitted = canSupply(active);
        cancellationToken.ThrowIfCancellationRequested();
        if (!admitted)
        {
            throw new RegistryException(new("unsupported_operation", "/channel",
                "The provider cannot supply the negotiated channel output."));
        }
    }

    private static IReadOnlyList<MediaRtpPayloadMapping> CheckPlaybackMappings(MediaWhepOfferResponse response,
        ReadOnlyMemory<byte> playerSdp, CancellationToken cancellationToken)
    {
        var sending = ReadSendingMappings(response, cancellationToken);
        var counterOffer = response.IsCounterOfferSdp || response.CounterOfferExpiresAt.HasValue;
        var receiving = ReadReceivingMappings(playerSdp, counterOffer, cancellationToken);
        MediaRtpSessionDescription.CheckAnswerMappings(counterOffer ? sending : receiving,
            counterOffer ? receiving : sending, offerSends: counterOffer, cancellationToken);
        return counterOffer ? receiving : sending;
    }

    private static bool TryParseHttpDate(string text, DateTimeOffset reference, out DateTimeOffset date)
    {
        const DateTimeStyles utc = DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal;
        var culture = CultureInfo.InvariantCulture;
        if (DateTimeOffset.TryParseExact(text, "r", culture, utc, out date) ||
            DateTimeOffset.TryParseExact(text, "ddd MMM dd HH:mm:ss yyyy", culture, utc, out date) ||
            DateTimeOffset.TryParseExact(text, "ddd MMM  d HH:mm:ss yyyy", culture, utc, out date))
        {
            return true;
        }

        var comma = text.IndexOf(',');
        if (comma < 0 || text.Length - comma != 24 || !int.TryParse(text.AsSpan(comma + 9, 2),
                NumberStyles.None, culture, out var shortYear))
        {
            return false;
        }
        var now = reference.ToUniversalTime();
        // RFC 9110 interprets a two-digit year more than 50 years ahead as the most recent past year.
        var limit = now.Year > 9949 ? DateTimeOffset.MaxValue : now.AddYears(50);
        var year = limit.Year / 100 * 100 + shortYear;
        var start = comma + 2;
        var yearStart = comma + 9;
        var suffix = text[(yearStart + 2)..];
        var dateWithoutWeekday = text[start..yearStart] + year.ToString("D4", culture) + suffix;
        if (year > limit.Year || DateTimeOffset.TryParseExact(dateWithoutWeekday, "dd-MMM-yyyy HH:mm:ss 'GMT'",
                culture, utc, out var candidate) && candidate > limit)
        {
            year -= 100;
        }
        return year > 0 && DateTimeOffset.TryParseExact(text[..yearStart] + year.ToString("D4", culture) + suffix,
            "dddd, dd-MMM-yyyy HH:mm:ss 'GMT'", culture, utc, out date);
    }

    /// <summary>Prepares the SDP answer PATCH before the counter-offer expires.</summary>
    public static HttpRequestMessage CreateCounterOfferAnswerRequest(MediaWhepOfferResponse offer,
        ReadOnlyMemory<byte> answerSdp, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(offer);
        if (offer.CounterOfferExpiresAt is not { } expiry || offer.SessionUri is not { } uri ||
            !MediaWhipSignaling.IsHttpsEndpoint(uri))
        {
            throw new ArgumentException("A WHEP answer PATCH requires a counter-offer and an HTTPS session URI.", nameof(offer));
        }
        if (now >= expiry) { throw new InvalidOperationException("The WHEP counter-offer has expired."); }
        return MediaWhipSignaling.CreateSdpRequest(HttpMethod.Patch, uri, answerSdp);
    }

    /// <summary>Checks the acknowledgment of the counter-offer answer PATCH.</summary>
    public static void ValidateCounterOfferAnswerResponse(HttpResponseMessage response, ReadOnlyMemory<byte> body)
    {
        ArgumentNullException.ThrowIfNull(response);
        if (response.StatusCode != HttpStatusCode.NoContent)
        {
            throw new HttpRequestException("WHEP counter-offer acceptance requires HTTP 204.", null, response.StatusCode);
        }
        if (!body.IsEmpty) { throw new InvalidDataException("A WHEP counter-offer acknowledgment must omit the body."); }
    }

    /// <summary>Marks a WHEP counter-offer accepted after receiving its answer PATCH acknowledgment.</summary>
    public static MediaWhepOfferResponse CompleteCounterOffer(MediaWhepOfferResponse offer, HttpResponseMessage response,
        ReadOnlyMemory<byte> body)
    {
        ArgumentNullException.ThrowIfNull(offer);
        if (!offer.CounterOfferExpiresAt.HasValue)
        {
            throw new ArgumentException("The session is not awaiting a counter-offer answer.", nameof(offer));
        }
        ValidateCounterOfferAnswerResponse(response, body);
        return offer with
        {
            CounterOfferExpiresAt = null,
            IsCounterOfferSdp = true,
            EntityTag = MediaWhipSignaling.ReadIceTag(response) ?? offer.EntityTag
        };
    }

    /// <summary>Prepares a trickle ICE PATCH for an established WHEP session.</summary>
    public static HttpRequestMessage CreateTrickleIceRequest(MediaWhepOfferResponse session, ReadOnlyMemory<byte> fragment) =>
        MediaWhipSignaling.CreateTrickleIceRequest(ToIceSession(session), fragment);

    /// <summary>Checks the acknowledgment of a WHEP PATCH that only adds ICE candidates.</summary>
    public static void ValidateTrickleIceResponse(HttpResponseMessage response, ReadOnlyMemory<byte> body) =>
        MediaWhipSignaling.ValidateTrickleIceResponse(response, body);

    /// <summary>Prepares an ICE restart PATCH for an established WHEP session.</summary>
    public static HttpRequestMessage CreateIceRestartRequest(MediaWhepOfferResponse session, ReadOnlyMemory<byte> fragment) =>
        MediaWhipSignaling.CreateIceRestartRequest(ToIceSession(session), fragment);

    /// <summary>Prepares a WHEP restart PATCH and checks that it preserves the retained local SDP's ICE attributes.</summary>
    public static HttpRequestMessage CreateIceRestartRequest(MediaWhepOfferResponse session, ReadOnlyMemory<byte> fragment,
        ReadOnlyMemory<byte> previousLocalSdp) =>
        MediaWhipSignaling.CreateIceRestartRequest(ToIceSession(session), fragment, previousLocalSdp);

    /// <summary>Reads the restart fragment and updates the WHEP ICE entity-tag.</summary>
    public static (MediaWhepOfferResponse Session, ReadOnlyMemory<byte> AnswerFragment) ReadIceRestartResponse(
        MediaWhepOfferResponse session, HttpResponseMessage response, ReadOnlyMemory<byte> answerFragment)
    {
        var (updated, answer) = MediaWhipSignaling.ReadIceRestartResponse(ToIceSession(session), response, answerFragment);
        return (session with { EntityTag = updated.EntityTag, RestartCredentials = updated.RestartCredentials }, answer);
    }

    /// <summary>Prepares DELETE without an ICE precondition for the authorized WHEP session URL.</summary>
    public static HttpRequestMessage CreateTerminationRequest(MediaWhepOfferResponse session)
    {
        ArgumentNullException.ThrowIfNull(session);
        return MediaWhipSignaling.CreateTerminationRequest(new(session.SessionUri, session.Sdp, session.EntityTag));
    }

    private static MediaWhipSession ToIceSession(MediaWhepOfferResponse session)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (session.CounterOfferExpiresAt.HasValue)
        {
            throw new ArgumentException("Complete the WHEP counter-offer before updating ICE.", nameof(session));
        }
        return new(session.SessionUri, session.Sdp, session.EntityTag) { RestartCredentials = session.RestartCredentials };
    }
}
