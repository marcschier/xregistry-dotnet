# Built-in model sources

For an application-specific worked example, start with
[Define a custom xRegistry model](custom-models.md).

Use a namespace you control for vendor-defined entities. `io.xregistry`
and all its descendants are reserved for specification-defined entities.
The built-in event types and their OPC UA mappings use the Events names;
`io.xregistry.oci.*` names come from the OCI binding. Neither is a prefix
for application extensions. For vendor-owned Avro declarations, use the
[explicit namespace checks](validation.md) rather than inferring ownership
from a document's syntax.

`XRegistry.Models` embeds seven model sources from the pinned specification
baseline and explicit [source corrections](spec-feedback.md): Core, Endpoint,
Message, Schema, CloudEvents, Registry-of-Registries, and OpenUSD. It also
embeds separately pinned API, Publication, WoT, Descriptor and Media Endpoint models.
Model-source loading does not require a filesystem, network connection, or
domain runtime.

```csharp
using XRegistry.Models;

using var source = BuiltInRegistryModels.LoadSource(RegistryModelKind.Registry);
var groups = source.RootElement.GetProperty("groups");
```

`OpenSource` returns a caller-owned stream of byte-identical source bytes.
`LoadSource` returns an independently owned `JsonDocument`; disposing one call's
document does not invalidate another call's data.

`LoadSource` returns **model sources, not compiled effective models**. The CloudEvents
source intentionally retains its relative `$includes`; a model compiler needs
an explicitly configured resolver. Loading a source does not claim to enforce
model, lifecycle, format, compatibility, or application-protocol behavior.

The packaged API source comes from
[xregistry/spec#715](https://github.com/xregistry/spec/pull/715) at `e86c3b4c`.
Its `equals` constraint applies when the Group declares `format`. The
`matchversions` rule compares the complete format across all Versions of an
API Resource, ignoring case. Different language versions require separate
Resources.

`BuiltInRegistryModels.Compile(kind)` compiles an effective core model using only
the explicitly packaged model-source resolver. It resolves relative model
includes without network access. `RegistryDomainRules.ValidateEndpointUsage`
checks the Endpoint domain's allowed role combinations separately: those
procedural rules are not core scalar `enum` constraints on an array.

`RegistryModelKind.Descriptor` compiles the metadata-only Descriptor Registry
model from [xregistry/spec#796](https://github.com/xregistry/spec/pull/796).
Select it explicitly; loading the model alone does not enable bundle retrieval
or enforce Descriptor publication rules. The
`CompileForServer(RegistryModelKind.Descriptor)` preset checks portable Version
metadata without retrieving linked documents.
Enable `RegistryEngineOptions.ProtectPublishedDescriptors` for a Registry
whose committed Descriptor Versions are published for use. It prevents
reassigning a published Resource URL or changing a published Version's
processing properties. Descriptor properties such as `endpoint`, `message`,
`thingdescription`, `thingmodel`, `opcua` and `usdasset` appear directly on
the Version. For producer-defined properties, use an organization prefix
such as `acme_` in `acme_servicekind`. The prefix is recommended, not
required. The complete name must be a Core attribute name: 1 to 63
lowercase ASCII letters, digits or underscores, without a leading digit.
For example, `acme.servicekind` cannot be a Version attribute. This rule
does not change the keys inside a property of type `any`.
When selecting an entry in a standalone CloudEvents Descriptor document,
the selector does not interpret other properties as Registry attributes.

`entitytype` requires an `entityid`; an `entityid` cannot
contain a fragment. History uses the configured metadata depth limit,
is committed atomically with the metadata, and survives deletion.
Enable protection before exposing the Registry and
keep it enabled across restarts; it cannot recover earlier deleted history.
Use `DescriptorPublicationValidator` with that protection to check required
dependencies before committing a new or restored local Version. The host
selects the applicable profile and authorizes and validates its dependencies.
A failed check commits neither the Version nor its publication history.

For a replay period, configure `RegistryEngineOptions.DescriptorRetention`
before publishing. The callback receives each newly published or restored
Descriptor Version. Return `null` to skip it, or a `RegistryDescriptorRetention`
with an exclusive UTC deadline and the complete list of direct and transitive
Thing Model Version paths pinned by the publisher. The list is local to this
Registry. The engine does not infer dependencies from authored documents.

The engine records the Registry root and exact Version paths outside the
documents, in the same commit as the Descriptor. It includes local WoT
Version document URLs in `thingdescription`, `thingmodel` and classified
`entries` maps. Resource URLs do not pin their defaults, even if sticky.
Remote URLs are not fetched or protected. The publisher must separately
ensure the availability of any required representations outside this scope.

Until the deadline, ordinary operations cannot delete the Descriptor or
replace or remove pinned bytes, including through a cascade or pruning.
Shared pins use the latest deadline. Existing protection survives a restart
without the enrollment callback. Expiry does not delete documents, grant
access or override Publication snapshot or resolved-view protection.
Use a trusted clock and keep the configured public root stable.

For an event Descriptor, call `check.ValidateEventDocumentationAsync`
from the validator. An absent link needs no check. For an absolute HTTP(S)
link, the supplied callback must authorize retrieval and verify that one
document describes both the Descriptor Version and its events. Do not apply
this additional rule to catalog-only publications.
This hook is not a cross-Registry transaction or a retention guarantee.
A Descriptor cross-reference written under this policy retains its target
Resource path. Deleting the alias does not permit retargeting it or replacing
it with a local Version. The original target can still publish new Versions
for the same entity.

For event consumption, `DescriptorBundleAcquirer.AcquireForUseAsync` checks
retrieval, media type and the Descriptor object before calling your profile.
The profile receives the whole object. Return `null` to reject it, or select
the required links in processing order. An empty list means the event needs
only inline information. The reader must authorize each request and redirect.
The validator checks each representation against its domain rules. A missing
link, unresolved WoT selector or failed validation prevents use of the entire
result. Optional projection plans are not fetched unless selected.

For publication, call `VerifyRequiredLinksAsync` with the candidate metadata
and a reader that can access staged documents. Reject the write on failure.
These checks establish availability at validation time, not throughout replay.

Call `RegistryDomainRules.MatchesDescriptorEventSource` only when the
event stream rules identify the CloudEvent `source` with the described
entity. Pass the Descriptor Version those rules designate. It need not
be the Descriptor at `describedby`. The comparison uses the decoded
strings without URI normalization. A missing `entityid`, invalid Version
metadata or malformed `source` raises `RegistryException`. Only unequal
valid values return `false`. If the designated Version is unavailable,
the caller cannot make the comparison.

For the separate `entries` extension, ASP.NET hosts can enable bundle negotiation
with `RegistryHttpOptions.DescriptorBundleReader`. Set
`AuthorizeDescriptorResponse` to check the selected route's Core properties and
inline entries before serving API-view metadata, `$doc` metadata, or a bundle.
For a bundle, the adapter checks again after assembling linked content and
supplies the exact representation as `AssembledBundle`. A denial returns 403 without
returning the representation or its ETag. The Core engine also checks
Descriptors returned as collection members or inlined entities. Each cursor
request checks only the Descriptors on its selected page. Denial prevents
the whole response from being disclosed. Metadata-only hosts can configure this policy without
enabling bundles, advertising a bundle URL, or adding an ETag. The host reader authorizes
each entry URL and redirect for the caller and supplies complete, bounded
decoded bytes. Requests without a bundle preference still return metadata;
bundle failures return an error, not metadata or a partial bundle. The
adapter checks that a WoT selector identifies an affordance in the retrieved
JSON, without rewriting either the selector or the linked document. This
check does not establish full TD or TM conformance. The
adapter adds `Vary: Accept` and uses an ETag for the selected representation,
not the stored Descriptor epoch. Bundles are not cached by the adapter.
Set `RegistryHttpOptions.AdvertiseDescriptorBundleUrls` to also advertise a
direct `bundleurl`. Follow that URL unchanged: it selects the exact Version,
even after the Resource default moves, and returns `application/json`. A deleted
Version or changed processing metadata makes the old URL unavailable rather
than selecting another Descriptor. The pin covers Descriptor metadata, not
linked documents; the host and publisher still control linked availability
and stability.
OpenUSD entries validate portable anchor and descendant path shapes and
require unique field pointers. They preserve the authored mappings without
acquiring the asset or establishing that the prims exist in its composed stage.
When the caller supplies a composed stage, the association reader owns and
disposes it. A cleanup failure does not replace an earlier association
failure, and cancellation during cleanup prevents a successful result.
Descriptor and captured OpenUSD container roots must agree on their bytes
and captured base, and on media type when both declare one.
An external Descriptor asset may omit its media type; if supplied, it must
be concrete and have no repeated parameters before the stage is opened.

For OPC UA stream metadata, pass the prepared structured CloudEvent and
the selected Descriptor Version path to `RegistryEngine.BindOpcUaStreamDescriptorAsync`.
It reads that Version under the caller's authorization and sets `describedby`
to the fixed URL under the configured public root. A Resource path, conflicting
`describedby` or missing Version fails rather than selecting the current default.
The producer must still check the event profile and its payload.

`ResolveDescriptorOpcUaWotJsonBinding` reconciles retained DataSetMessage
`MetaDataVersion` or standalone `MinorVersion` with Descriptor and event
metadata. It compares full UInt32 values and decodes omitted compact
ConfigurationVersion members as zero. A selected payload schema still
requires omission of shared version fields; it does not remove native
version fields from the retained payload.
For a header-stripped event, `ResolveDescriptorOpcUaWotPayloadBinding`
requires the applicable context and Descriptor fields rather than guessing
from properties in the DataSet payload. Bundle validation selects this
representation only when `PayloadOnly` is set and passes the original
bytes to the schema validator.
For a retained full NetworkMessage, validation requires `MessageId`,
`MessageType: "ua-data"` and one DataSetMessage with a `Payload` object.
The `Messages` member may be a single object or a one-element array.
`opcuastatus` and event metadata version attributes must fit the
nonnegative CloudEvents Integer range. A retained native `Status.Code`
keeps its full UInt32 range. If both representations supply status, the
values must agree; a missing status is not reported as an explicit Good.
Bundle validation can check `opcuadatasetname` against approved
configuration using `ReadConfiguredDataSetName`. The callback receives
the reconciled writer identity, and a case-sensitive name conflict is
reported before schema validation.

`AcquireWotThingDescriptionAsync` correlates a WoT event through its
`describedby` URL. An authorized reader retrieves that Descriptor and then
the named or unique Thing Description entry. The helper checks the optional
affordance pointer and does not fall back to another entry or Descriptor.
Set `useAdvertisedBundle` to use the selected Registry Descriptor's
advertised bundle instead of the linked document. It must match the
selected Version and entries. A bundled JSON member is not presented as
the source's exact bytes; a Base64 document can retain those bytes.
For a negotiated bundle, pass the selected metadata and response from
`AcquireNegotiatedAsync` to `ReadBundledThingDescription`. This verifies
the Version and entries and resolves the affordance without another read.
The optional `planurl` is returned without being fetched. Call
`VerifyWotThingDescriptionPlanAsync` with a profile-specific reproducer
to check that it produces the exact correlated TD bytes. This check
requires byte-preserving retrieval; ordinary correlation does not
depend on plan availability.
`VerifyWotThingModelPlanAsync` applies the same check to a selected Thing
Model contract. An embedded JSON value does not establish exact bytes
and is rejected before the reproducer runs.
Pass the governing Thing Model document to `DeriveDescriptorWotEventType`
to use its authored `id` and verify that the optional pointer selects an
existing model declaration. An explicit identifier also works when the
caller has already verified the declaration. Neither overload guesses the
governing model or resolves type collisions.

`RegistryModelKind.Media` compiles the Media Endpoints model at specification
commit `811de7d20711dd3edc8c676ae634adebee235188`. Its Endpoint and Message
dependency snapshots select the exact PR #571 Git blobs at `b6a3e152`. The
earlier snapshots remain packaged as `-legacy` resources. The selected Endpoint
snapshot already targets `/messagegroups`. Both Media Message includes resolve
to the selected corrected Message model instead of the packaged Message
snapshot. The Media option include uses its packaged source. `ResolvedSource`
records the definitions used by compilation.

The compiled models select the HTTP branch only for the complete
`HTTP` identifier, without regard to case. A custom model can define
`HTTP/1.1`, `HTTP/2` or `HTTP/3` separately, but those identifiers do not
acquire the built-in HTTP behavior.

`CompileAll()` and `CompileAllForServer()` retain the general messaging
Endpoint model rather than replacing it with the Media model.
For Media Endpoint Groups, use the [publisher review policy](catalog.md#publication-and-consumption)
to admit only public addresses and provider-specific values. This includes
HTTP Groups selected by `IsMediaEndpoint`. A query or path can grant access
even if its name does not resemble a credential. Keep such session URLs
out of the Registry, its change events and logs.
Media protocol identifiers also match without regard to case. Authored
identifiers retain their spelling, and codec identifiers remain case-sensitive.
The historical `RTMP/1.0` mapping uses FLV 10.1 tag bodies. It does not
imply enhanced RTMP signaling. Producers cannot use `AV1`, `H265`, `VP8`,
`VP9` or `Opus` with that carriage. An unknown codec name alone is not an
error.

The compiled Media model retains the source's `subscriber` role enumeration
and Message collection inheritance. Compilation does not make those declarations
valid media behavior: use `EndpointDefinition.MaterializeMedia` or
`RegistryDomainRules.ValidateMediaEndpointMetadata` for the draft's
single producer/consumer role, message-association and protocol-specific rules.
Successful metadata validation does not establish receiver compatibility.
For a mixed HTTP Registry, set `RegistryEngineOptions.IsMediaEndpoint` to
a stable host predicate such as `path => path.ToXid() == "/endpoints/live"`.
The engine applies the Media rules to the completed Group, including retained
fields, direct Messages and aliases. Use the same predicate after restart.
Other HTTP Endpoints retain their messaging roles.
Tests across all eleven Media protocols check the common option types,
deployment defaults and explicit flags, ordered addresses, authorization
records and open extensions through both Media entry points. Absent or empty
address lists defer network configuration; an authored address record without a
URI still fails when materialized. Authorization metadata remains discovery
information, not credentials or evidence that authorization succeeded.

Materialized Media Endpoints retain `media_session_setup` at `/protocol` as a
deferred obligation. For `WHEP/draft-ietf-wish-whep-03`, this obligation identifies
the 18 August 2025 Internet-Draft and its 19 February 2026 expiration; the
selector does not follow newer WHEP revisions. Producers also retain
`media_input_compatibility` at `/protocoloptions`: the receiving path and
encoder must support the effective format and codecs without silently
substituting defaults. Before starting a producer, call `ValidateMediaInput`
with the configured carriage, one codec identifier per actual video and
audio stream, and a host admission policy. A disabled kind requires an empty
list, not a stream named `none`. The policy must confirm codec definitions,
receiver support and downstream compatibility. Sharing a `channel` does
not imply a transcoder. For WHEP output, call
`MediaWhepSignaling.ValidateChannelPlayback` with the producer, the player,
both descriptions and the provider's delivery policy. It requires an exact
channel match and checks the negotiated answer against the offer. For a
counter-offer, the player supplies the answer. The policy receives only
active answer mappings and must confirm that the provider can deliver every
selected track from the admitted input. Reject or close an incompatible
session before starting playback.

Supplied signaling
and SDP references retain `media_description` at their option paths. These
checks require connector or deployment evidence; materialization does not
perform them. Missing addresses and `deployed: false` do not discharge them.
The checks use the existing deferred-count and byte budgets. The shared `HTTP`
selector receives these obligations only through `MaterializeMedia`, not
ordinary messaging `Materialize`.

`GetRtmpRoute(addressIndex)` prepares RTMP command values for a materialized
`RTMP/1.0` Endpoint. It builds `tcUrl` from the selected listener authority
and percent-encoded application path segments, and leaves the application
and stream command arguments unchanged. It selects `publish` with type
`live` for producers or `play` for consumers. An entry URI with a query
or non-root path is rejected by this helper. It does not connect or supply
credentials.

`GetSrtLiveCallerRoute(addressIndex, authorizeRoute)` checks the selected
listener and resolved public Stream ID together before returning the route.
The policy receives `null` for an omitted ID and `""` for an empty one. It can
require a specific route for a listener that uses the ID to select a stream.
Denial raises `UnauthorizedAccessException` without including either value.
The helper does not substitute `channel`, read socket settings from the URI
query or open a socket. Both media roles use a live SRT caller and supply
credentials separately.

`MediaRtspSignaling.CreateDescribeRequest` prepares a native `DESCRIBE` for
RTSP/1.0 or RTSP/2.0 playback. `CreateAnnounceRequest` prepares RTSP/1.0
`ANNOUNCE` with the exact caller-generated SDP and its byte length. Both
use the selected URI and a caller-supplied sequence number, and require
destination authorization before returning the request. They do not open a
connection, supply credentials, or establish an RTSP session.
`ReadDescribeResponse` checks a complete response's RTSP version, sequence,
media type, and byte length. Content-Type parameter names must be distinct
and each parameter must have a value. It accepts headers within 16 KiB and
an unencoded SDP body up to 64 KiB, then returns the exact SDP bytes and
control URI base. For RTSP/2.0, `Content-Base` takes precedence; otherwise, a
relative `Content-Location` is resolved against the DESCRIBE request URI
before it is used as the SDP control base. `ReadDescribeControls` resolves
aggregate and track controls against that base and preserves authored media
order. RTSP/2.0 requires per-track controls except for its single-track
aggregate fallback.
Neither method authorizes or sends a subsequent request.
For RTSP/1.0 publishing over interleaved RTP/AVP/TCP, the helpers prepare
`SETUP` and `RECORD` requests and read the selected session and channel
assignments. `WriteInterleavedPacket` wraps an existing RTP or RTCP packet
for one of those channels without inspecting the packet. The caller owns
the connection and track allocation. For elementary RTP, announce each
supplied stream with its own payload mapping. For `rtp-mpegts`, announce
one `MP2T/90000` track with static payload type 33 and configure the receiver
to demultiplex the program. `WriteRtspMpegTsRtpPacket` wraps whole 188-byte
packets in clear RFC 2250 RTP. The muxer supplies PAT, PMT and codec framing;
the packet writer does not generate or validate those tables.
The opt-in FFmpeg recording fixture verifies `ANNOUNCE`, `SETUP` and `RECORD`,
then decodes elementary PCMU or demultiplexes and decodes an AAC program.
It checks the PAT, PMT and AAC stream type before transmission. It does not
exercise RTCP or playback.
For playback over the same interleaved transport, RTSP/1.0 and RTSP/2.0
helpers prepare `SETUP` and `PLAY` and read the selected session and channel
assignments. `TryReadInterleavedPacket` returns one complete packet without
consuming any trailing frame or control message.
SETUP replies must select one transport. Commas and semicolons inside quoted
transport parameters do not delimit additional selections or parameters.
An RTSP/2.0 interleaved selection must put RTCP on a higher channel than
RTP and must not include `src_addr` or `dest_addr`. The interleaved helpers
offer separate channels and reject a reply that selects `RTCP-mux`.
`CreatePlaybackUdpSetupRequest` is an alternative SETUP offer for two caller-owned
UDP ports. It uses `client_port` in RTSP/1.0 and hostless `dest_addr` in RTSP/2.0.
`ReadLegacyPlaybackUdpSetupResponse` checks an RTSP/1.0 reply against those ports
and returns the selected session, server ports, and any source and destination
addresses. The caller must authorize those addresses and check the destination
against its receive sockets. `ReadPlaybackUdpSetupDetails` checks RTSP/2.0
unicast `src_addr` and `dest_addr` pairs and returns the advertised hosts and
ports without resolving them. RTP and RTCP source endpoints can use the same
port on different hosts. Pass its result to `ReadUdpPlaybackPlayDetails`
or `ReadUdpPlaybackPauseDetails` to check the session and media ranges.
When the caller has confirmed that the selected media supports RTCP
multiplexing, `CreatePlaybackMultiplexedUdpSetupRequest` offers one receive
port. `ReadPlaybackMultiplexedUdpSetupDetails` requires the peer to confirm
`RTCP-mux` and selects the first source and destination addresses for both
flows. If support is not known, use the two-port overloads to offer
multiplexing with a separate-port fallback. Keep both ports reserved until
the peer selects a transport. The SETUP helpers do not open sockets or
exchange RTP or RTCP. For a negotiated multiplexed flow,
`MediaRtcp.ClassifyMultiplexedDatagram` distinguishes RTCP packet types
from the negotiated RTP payload types, rejecting RTP assignments in 64-95.
The caller still verifies the transport source and validates each packet.
SDP parsing also rejects those payload types in enabled declarative RTP
sections with `a=rtcp-mux`, BUNDLE or mux-only offers, and WebRTC answers that accept
multiplexing.
`MediaRtcp.ReadSenderReport` checks RTCP packet boundaries and reads timing
and counters for a caller-selected RTP source. `CreateReceiverReport`
encodes a Receiver Report and an SDES CNAME as a compound RTCP packet.
Use the overload without reception statistics when no packets have been
received and there is nothing to report.
`CreateReceiverReports` keeps the supplied source order and uses another
Receiver Report packet after every 31 blocks. The caller chooses how many
reports fit the transport's packet size.
The caller verifies the transport source, measures statistics, and
schedules transmission on the authorized RTCP flow.
For interleaved RTSP/2.0,
`ReadPlaybackInterleavedSetupDetails` requires normal play time to be
advertised and retains the media properties and available range. It requires
a media range for time-progressing content. `ReadPlaybackPlayResponse`
checks the selected session and the required normal-play-time range in
RTSP/2.0. A successful RTSP/2.0 PAUSE response must include an explicit
numeric pause point as the start of its range. For ranged PLAY, supply a
supported normal-play-time range. For a peer that supports scaling, the
RTSP/2.0 PLAY overload can also send a nonzero `Scale`. Reverse requests
require two decreasing numeric NPT bounds. For seekable media,
`CreatePlaybackResumeRequest` uses the
unchanged range from a checked PAUSE response for the same session and sends
`Seek-Style: Next`. For time-progressing media
without retention, request `npt=now-` instead. The library does not choose a
seek position or schedule playback. Pass the SETUP details to the PAUSE
reader so it can reject ranged resumption when the peer disallows it.
Use `ReadPlaybackPlayDetails` or `ReadPlaybackPauseDetails` to retain
updated media properties, the media range, `RTP-Info`, and any valid
RTSP/2.0 `Scale` value. When a PLAY response gives two numeric NPT endpoints,
a negative `Scale` requires a decreasing interval; otherwise the interval
cannot decrease. A PLAY response for known random-access media must include
`Seek-Style`. The reader exposes recognized policies and leaves the caller
to use `Range` and synchronization information for unknown policies. These helpers
return the header values without interpreting packet timing or following
track URLs. The reader checks the syntax of `Media-Properties` extensions
without interpreting their meaning. An RTSP/2.0 reply for time-progressing media must include its
current media range. When the media properties indicate live playback with
no seeking and zero retention, the PLAY response must give a numeric NPT
start rather than `now` or an omitted start. When a reply includes
`Media-Range`, the helper requires
a valid normal-play-time range. Repeated numeric NPT starts must increase,
whether written in seconds or hours, minutes, and seconds. Repeated `clock`
and SMPTE starts must also increase within each time format. SETUP and the
PLAY and PAUSE overloads that take SETUP details require a value for every
advertised range unit. A reply cannot list a unit without coordinates. The
helper checks the timestamp format and field bounds for `clock`, `smpte`,
`smpte-25`, and `smpte-30-drop`. It checks extension range syntax and retains
the original values without interpreting their timelines.
RTSP/2.0 responses accept UTF-8 reason text and quoted media extensions.
Malformed UTF-8 is rejected, and header names and fields such as `Session`
retain their ASCII syntax checks.
Pass the selected SETUP details to enforce the time-progressing rule
even when the reply does not repeat `Media-Properties`.
If the caller knows that RTSP/2.0 `Dynamic` media has changed, pass
`dynamicMediaChanged: true` to the PLAY or PAUSE reader that takes SETUP
details. The reader then requires `Media-Range` with all advertised range
units. It does not infer a change from the `Dynamic` property alone.
`CreatePlaybackMediaRangeRequest` prepares a session-bound RTSP/2.0
`GET_PARAMETER` with an empty `Media-Range` header.
`ReadPlaybackMediaRangeResponse` checks the reply against the selected
interleaved or UDP SETUP session and returns the ranges for its advertised units.
`CreatePlaybackSynchronizationRequest` instead queries the playback point and
RTP synchronization with empty `Range` and `RTP-Info` headers.
`ReadPlaybackSynchronizationResponse` checks both reply headers, the caller's
current Play state, and the RTP coordinates against the successful SETUP tracks.
It returns the authored NPT range and scale when supplied.
When `Media-Properties` advertises `Scales`, each value and range endpoint
must be a nonzero decimal in the quoted list. The reader retains the original
header and does not choose a playback scale. `Random-Access` may include a
decimal duration; `Time-Duration` requires one, and `Time-Limited` requires an
absolute UTC time. Flag properties such as `Time-Progressing` take no value.
Unknown properties are not interpreted.
For RTSP/1.0, `ReadLegacyPlaybackTrackStarts` parses the optional `RTP-Info`
sequence numbers and timestamps in header order. Unescaped commas separate
entries. Match the returned URLs to the negotiated tracks before using the
coordinates. The reader does not open URLs or synchronize streams.
For RTSP/2.0, `ReadPlaybackSsrcStarts` and `ReadUdpPlaybackSsrcStarts` resolve relative track URLs against
the PLAY request URI and return the sequence and timestamp for each
advertised synchronization source. Pass the successful SETUP track URIs
to the checked overload to reject coordinates for an unestablished track.
When using the overload without those URIs, match each URL before applying
the coordinates.
The readers skip well-formed `RTP-Info` extension parameters, including
bracketed IP literals and quoted UTF-8 values. They do not use extension
values as track URLs or connection destinations.
The optional GStreamer 1.24.2 fixture uses `XREGISTRY_TEST_GSTREAMER_PYTHON`
to select a Python executable with GStreamer, its RTSP Server bindings, and
the PCMU encoder and payloader. It verifies live RTSP/2.0 DESCRIBE and checks
that SETUP is rejected because the server's reply omits `Accept-Ranges` and
`Media-Range` for time-progressing media. For RTSP/1.0, it verifies unicast UDP
SETUP, PLAY, receipt of PCMU silence from the selected RTP source, and TEARDOWN
on the same control connection. On the negotiated RTCP port, GStreamer
receives an exact zero-block Receiver Report before the client reads RTP.
The client then reads a Sender Report and sends a populated Receiver Report.
The fixture checks the exact compound bytes and CNAME for both reports.
An independent RTSP/2.0 wire probe also
received PCMU from that server, but this does not qualify playback through
the strict helper.
The response readers validate the complete `Session` field, including any
timeout, before accepting the session ID. Playback setup returns the
advertised inactivity timeout or the 60-second
default. `CreateKeepAliveRequest` prepares session-bound `OPTIONS`; the
caller schedules it, and `ValidateKeepAliveResponse` checks the reply.
Folded header values are unfolded, and repeated range and media-property
list fields retain their original order. Singleton fields may not repeat.
Set `XREGISTRY_TEST_MEDIAMTX` to the MediaMTX 1.21.4 executable and
`XREGISTRY_TEST_FFMPEG` to the FFmpeg executable to run independent RTSP/1.0
playback on loopback. FFmpeg publishes PCMU, and the fixture verifies
`DESCRIBE`, track `SETUP`, presentation `PLAY`, `PAUSE`, keep-alive and resume,
exact PCMU payload bytes on the negotiated interleaved RTP channel before
and after the pause, an RTCP Sender Report with the same stream identifier
on the separate negotiated RTCP channel, and `TEARDOWN` on the same connection.
The RTSP/2.0 teardown reader distinguishes a terminated session from a
track-only teardown by checking whether the reply retains the session ID.
With native SRT support in FFmpeg, the loopback fixtures exercise both roles.
FFmpeg sends packet-selected MPEG-TS as a producer or receives and decodes
audio as a consumer. With MediaMTX configured, two FFmpeg callers supply the
draft's `#!::r=studio-main,m=publish` and `#!::r=studio-main,m=request`
Stream IDs as native options. The fixture checks the listener's selected
path and decodes the received AAC audio.

For `WHIP/RFC9725`, `MediaWhipSignaling` prepares the selected producer's
`application/sdp` POST and reads the session URL and answer from `201 Created`.
Relative `Location` values resolve against the effective POST URL. The caller
owns HTTP authorization and redirects, must authorize the session URL before
using it, and still needs a WebRTC stack to negotiate the media session.
`ReadReceivingMappings` requires enabled WHIP answer sections to be
receive-only DTLS-SRTP and checks for mappings for the producer's recognized
effective codecs. A zero-port `bundle-only` section can carry media if its
group names a different enabled transport section. Its mapping keeps the
authored port and does not invent a separate connection. When supplied with
the offer, the helper requires sending direction on its enabled RTP sections
and checks that the answer's mappings match the offered media identifiers
and H.264 packetization modes. It does not replace the WebRTC stack's full
SDP validation or negotiate transport.
For WHEP playback, `ReadSendingMappings` checks that the server's answer is
send-only, or that its counter-offer permits sending, and requires
DTLS-SRTP for enabled RTP sections.
`MediaWhepSignaling.ReadReceivingMappings` checks the corresponding player
SDP: the initial offer must permit receiving, and the answer to a
counter-offer must be receive-only.
`ValidatePlaybackMappings` compares the accepted mappings with the
corresponding offered sections in either setup path.
WHIP and WHEP signaling helpers reject SDP bodies and ICE fragments larger
than 64 KiB before copying them. Callers must still bound HTTP response reads.
Setup and restart responses must carry a complete SDP representation with a
single Content-Type, distinct parameter names, and no content coding other
than `identity`.
Restart fragments must carry a complete, syntactically valid ICE username
fragment and password pair at session level or for each media section.
An outgoing username fragment can contain at most 32 characters; a restart
answer can contain up to 256.
Trickle and restart fragments can name only one media section for the shared
transport. Its `mid` must match the BUNDLE tag if the fragment declares one.
Candidates and media-level `end-of-candidates` markers must follow that `mid`.
A session-level `end-of-candidates` marker does not require a `mid`.
The helper checks the required candidate fields, numeric bounds, related
addresses and ports, and the ICE-TCP `tcptype`. It does not resolve addresses,
interpret unknown extensions, or apply updates to a session.
The signaling helper also prepares trickle ICE PATCH with the current
strong entity-tag, ICE restart PATCH with `If-Match: *`, and DELETE without
an ICE precondition. A successful restart supplies a replacement strong
tag without replacing the session URL. If the original remote SDP is
available, the restart answer must preserve its session-level `ice-options`,
`ice-pacing`, and `ice-lite`, and the `ice-options` for the named media section.
With one retained BUNDLE group, a named context must be its transport section.
If the fragment names no section, the retained BUNDLE tag identifies which
media-level options would be lost.
If the current credentials are known, both the username fragment and password
must change. Use the returned session for subsequent restarts so the helper
compares against the most recent accepted answer. Pass the current local SDP
to `CreateIceRestartRequest` to check outgoing options and credentials.
The WebRTC stack still owns ICE state and processes the SDP fragments.
Trickle ICE acknowledgments must be `204 No Content` without an ETag;
they do not replace the current ICE tag.
`XRegistry.Client.WhipIceServer.Parse` reads STUN and TURN advertisements
from the response's Link fields. It ignores links that specify an `anchor`
and rejects hosts whose IPv4 spelling is reinterpreted or whose IPv6 address
has a scope identifier. It does not contact those servers.
Authorize the destination before using it and treat supplied TURN
credentials as secrets.

`MediaWhepSignaling` implements the initial exchange for the pinned
`WHEP/draft-ietf-wish-whep-03` selector, not later drafts. It reads either
an SDP answer on `201` or an SDP counter-offer on `406`. It prepares the
answer PATCH only before the advertised HTTP-date `valid-until` or the
default 30-second window, and checks for a bodyless `204` acknowledgment.
If `valid-until` is absent, the helper starts that window from a single valid
`Date` header, or from the POST start time if `Date` is absent.
Complete a counter-offer before preparing ICE updates. WHEP uses the same
ICE preconditions and teardown request shape as WHIP. The caller authorizes
the session URL and processes SDP in WebRTC.
An offer or restart response must declare a single `Content-Type` for the
expected SDP representation.
For a `307` or `308` from either offer endpoint, disable automatic redirects
and use `CreateRedirectedOfferRequest` with the previous POST URI, the same
SDP bytes, and a destination policy. The helper resolves one HTTPS
`Location` and prepares a fresh POST without copying credentials or other
headers. Use a transport that does not attach ambient credentials, and add
credentials only if authorized for that destination. The caller bounds the
redirect chain and resolves any session location relative to the final POST URI.
The HTTPS loopback fixture exercises WHIP and WHEP session creation,
redirect, restart, trickle, and teardown, plus the WHEP counter-offer and answer.
After a restart, it checks that the server rejects the old ICE tag and
accepts the new one. It exchanges fixture SDP without establishing a
WebRTC media session.
Separately, `XREGISTRY_TEST_AIORTC` enables opt-in WHIP and WHEP fixtures
using `aiortc` and `aiohttp`. They exchange real SDP over certificate-pinned
HTTPS, establish DTLS/SRTP on loopback, decode a video frame, and tear down
the session. WHEP exercises both its direct answer and counter-offer paths.
The shared-channel case uses the received WHIP video track as the only
input to a separate WHEP connection. Both connections negotiate H.264
and establish DTLS; the playback peer decodes a frame before teardown.
This fixture re-encodes video and does not assert byte-for-byte forwarding.
For a reproducible Linux loopback run, install the peer into a dedicated test
directory and set `XREGISTRY_TEST_AIORTC` to that directory:

```text
python -m pip install --target <test-directory> aiortc==1.14.0 aiohttp==3.13.3 aioice==0.15.1 av==16.1.0 pylibsrtp==1.1.0 cryptography==50.0.2 pyOpenSSL==26.4.0
```

In this fixture, the `cryptography` 51.0.0 and `pyOpenSSL` 26.5.1 combination
left DTLS connecting without delivering a frame. These versions are for
the isolated test peer only, not for deployment.

For the WHIP and direct-answer WHEP relay cases, also set
`XREGISTRY_TEST_TURN_PORT` to a test-only TURN server's loopback port and
`XREGISTRY_TEST_TURN_PASSWORD` to a temporary 32-digit hexadecimal password.
Configure the server to accept UDP allocations for `xregistry-fixture` with
that password and to relay only inside the isolated test environment. The
fixtures check that both peers nominate relayed candidates and video arrives
without host candidates.
They also check the signaling response's TURN Link parameters, but configure
the relay before the offer rather than discovering it dynamically.
Packet loss and ICE transport restart are not exercised.

`GetMpegTsUdpDestination` requires a local decision for the selected
destination. It does not bind a socket or join a multicast group. Authorize
any source selection and group membership separately before setup.
`SelectMpegTsPayload` prepares one payload for an `MPEGTS-UDP` or `SRT`
producer. It selects at most seven whole 188-byte packets within the
caller's UDP payload limit or SRT live transport limit and checks each
selected packet's sync byte. The returned span borrows the input. The
caller still supplies a valid single-program stream and sends the payload
using the selected transport.
For a consumer, `ReadMpegTsPayload` checks a whole received datagram or SRT
live message against the same packet count, alignment, sync-byte and byte
limits. It rejects an invalid payload without returning a partial result.
The opt-in FFmpeg fixtures verify both directions over loopback UDP.
They check the PAT, PMT and the single AAC-LC stream with ADTS framing.
The unicast receiver listens before the producer sends. The multicast
fixture joins only after authorization and uses the loopback interface
with a zero multicast TTL. Both producer paths exercise payload limits
below seven transport packets.

Use `CreatePublicRtpSessionDescriptionRequest` to prepare a GET for an
authorized, advertised HTTPS URI. Send it with `ResponseHeadersRead` and
disable automatic redirects, credentials, and content decoding.
`ReadPublicRtpSessionDescriptionResponseAsync` requires a complete HTTP 200
response with a single `application/sdp` Content-Type. It reads at most
65,537 bytes to enforce the 65,536-byte limit. It does not follow redirects
or assemble ranges.

`ReadPublicRtpSessionDescription` checks bounded, caller-acquired SDP
text for `RTP/2` and returns recognized static and explicit mappings in
media-section and payload order. It preserves section identity, the first port,
the optional RTP session count, the RTP profile, receiving flag, clock rate,
and format-parameter text. It does not derive additional port assignments. A media
section's connection fields override the session connection; addresses
and multicast TTL and count are returned without network resolution. The
mapping also retains effective RFC 4570 source filters. Media-level filters
replace session-level filters, and only filters matching an effective
connection are returned. The parser does not join a group or filter packets.
The reader retains an explicit `a=rtcp` port and optional address separately
from `a=rtcp-mux`. It also retains `a=rtcp-mux-only`, which requires the
multiplexing advertisement and a matching explicit RTCP endpoint if one
is supplied. WHIP and WHEP answer checks reject an enabled mapping that
does not accept an offer's mux-only requirement.
An answer may carry `a=rtcp-mux-only` on its enabled BUNDLE transport
section under RFC 9143. The reader rejects the attribute on other answer
sections. Bundled RTP mappings identify their shared transport with
`BundleTransportMid`. In an answer, that transport section must include
`a=rtcp-mux`; the other bundled sections inherit multiplexing from it.
In an offer, each bundled section with a nonzero port must include
`a=rtcp-mux`. A zero-port `bundle-only` section need not repeat it.
If the corresponding offered transport section includes `a=rtcp-mux-only`,
the selected transport section in the answer must keep that attribute.
An answer cannot create a BUNDLE group from unbundled media, merge offered
groups, or split one offered group into several.
It can reject offered `bundle-only` media, but cannot activate it outside
the group or select it as the shared transport.
BUNDLE lists must name declared media sections, and an answer must leave
rejected media out of its groups.
For each retained group, the answer must select the first still-enabled
section that had a nonzero port, in the offer's BUNDLE list order.
Enabled RTP media sections in one BUNDLE group must use the same transport
profile and have an RTP MID header extension enabled for the media flow.
The offered mappings must agree within the group. An answer must select
one offered identifier and encryption setting for the group. A session-level
`extmap` applies to all sections and cannot be mixed with media-level
`extmap` attributes. Within a BUNDLE group, a shared extension identifier
cannot name a different extension URI or encryption setting on another track.
Reusing a payload number within that group requires matching media
kind, encoding, clock rate, encoding parameters, and `fmtp`. For H.264,
parameter order is immaterial and omitted `packetization-mode` and
`profile-level-id` use the RFC 6184 defaults. For other codecs, `fmtp`
is compared as text, ignoring leading and trailing whitespace. The same
payload number must also have the same set of `rtcp-fb` values after
applying wildcard feedback to that payload, and the same media-level
`ptime`, `maxptime`, and `framerate` attributes.
The reader does not infer an RTCP endpoint or treat a multiplexing
advertisement as a negotiated result. It rejects
SDP key, key-management and inline crypto fields and requires
each dynamic payload type to have a mapping in its own media section.
For producers, it checks that a receiving media section maps each
required codec or the MPEG-TS carriage. An unknown elementary RTP codec
requires another connector; the built-in reader reports `unsupported_operation`
instead of ignoring that track. For AAC over RTP,
`MPEG4-GENERIC` is required; `MP4A-LATM` is not a substitute. It checks the standard
RTP clock rates for H.264, Opus and MPEG-TS, Opus's channel signaling, and
the syntax of H.264 `packetization-mode` and `profile-level-id`. It does
not fetch SDP, verify encoder agreement or MPEG-TS elementary streams,
interpret extension codecs, or negotiate a session.

For a native `RTP/2` session requiring SRTP, use
`AuthorizeProtectedRtpSession`. Every enabled section must use `RTP/SAVP`
or `RTP/SAVPF`. A clear alternative or unknown active payload fails before
the policy runs. The policy must approve the complete set of applicable
mappings, including RTP and RTCP destinations and an independent key
management agreement. Provision session keys through that agreement, never
through public metadata. A denial is terminal; do not retry with clear RTP.
The native transport owns packet protection. The `pylibsrtp` fixture
uses separate ephemeral send and return keys to protect media and a compound
receiver report over a multiplexed loopback socket. It checks the recovered
bytes for both profiles. WebRTC uses its own DTLS-SRTP negotiation instead.

`WriteAacRtpPacket` sends no network traffic. It writes one raw AAC-LC
access unit per clear RTP packet using the receiver's dynamic payload type.
It supports mono and stereo AAC-hbr with 13/3/3 size and index fields,
1024 samples per frame and a two-byte AudioSpecificConfig. Supply the
encoder's profile-level ID when the receiver declares one. The writer
checks the configuration, clock and channels before writing. Strip ADTS
framing first. Fragmentation and interleaving are not supported.

For `RTP/2` producers using `rtp-mpegts`, `WriteMpegTsRtpPacket` writes a
clear RTP header and whole MPEG-TS packets within the caller's UDP payload
limit. It uses an active MP2T payload number from the receiver's SDP and
requires caller-supplied sequence, timestamp, SSRC and discontinuity state.
It does not send packets, validate elementary streams or provide SRTP.
`ReadMpegTsRtpPacket` extracts the fixed header and whole MPEG-TS packets
for consumers. It uses the supplied media-section payload type and checks
contributing-source, extension and padding lengths before exposing the
payload. The caller owns RTP/RTCP demultiplexing and packet ordering.
Set `XREGISTRY_TEST_FFMPEG` to an FFmpeg executable with the `rtp_mpegts`
muxer and RTP demuxer to run the independent interoperability fixtures.
They verify FFmpeg-to-xRegistry framing with a dynamic payload type and
FFmpeg decoding of audio sent by the xRegistry packet writer with static
payload type 33. With `libx264`, they also verify H.264 STAP-A and FU-A
ingestion using FFmpeg's emitted SDP. In the reverse direction, FFmpeg
decodes a frame sent by the xRegistry H.264 packet writer and the test
compares its pixels with direct decoding of the same bitstream. These
fixtures use clear RTP over IPv4 loopback, not SRTP.

`WriteH264RtpPacket` writes a clear RTP packet from one encoded H.264 NAL
unit. It uses the receiver's payload type and packetization mode, with
single-NAL packets in mode 0 and FU-A fragments when needed in mode 1.
The caller supplies timestamp, sequence and access-unit boundaries. The
helper does not encode video, aggregate NAL units, check encoder profile
agreement or support interleaved mode.
`ReadH264RtpPacket` returns a single NAL body or FU-A fragment with its
original NAL header and fragment flags. For mode 1 STAP-A aggregates,
`ReadH264RtpAggregationPacket` returns ranges identifying complete NALs
within the packet. It validates the entire aggregate before writing any
ranges and uses the individual NAL headers rather than the aggregate
priority, which some senders do not set. Interleaved packets are not
supported. Use `MediaH264NalAssembler` to reconstruct a fragmented NAL from
ordered packets within a caller-supplied byte limit. It discards incomplete
data on a sequence gap, source change, timestamp change, or mismatched NAL
header. The caller still owns packet reordering and access-unit assembly.

`WriteOpusRtpPacket` and `ReadOpusRtpPacket` use the selected clear RTP
Opus mapping (`opus/48000/2`). Each RTP packet carries one encoded Opus
packet. The reader checks frame layout and reports duration in 48 kHz
timestamp units. The helpers do not encode, decode, split or combine Opus
packets, or perform SRTP.
With `libopus`, the FFmpeg fixture also verifies Opus ingestion using the
emitted SDP and checks that consecutive 20 ms packets advance the RTP
timestamp by 960 units. In the reverse direction FFmpeg decodes audio
from the xRegistry Opus packet writer.

For external WebRTC signaling, materialize the Media Endpoint and pass a
trusted `IMediaSessionMapping<TSession>` to `OpenMappedMediaSessionAsync`.
Match `WebRTC`, the single usage and the exact HTTPS `signalingreference`
including its revision. The reference identifies a specification, not the
session address. The library does not fetch it or infer WHIP or WHEP.
Authorize the selected entry separately. The connector must authenticate
the peer, authorize subsequent destinations, negotiate protected media and
clean up failed setup. Dispose the returned session to end it.

For an additional protocol, use ordinary `Materialize` with the extended
Endpoint model and supply a mapping for the exact selector and usage with
a null `SignalingReference`. This does not register a new built-in protocol.
The mapping must define the native address, permitted directions, security
and teardown. Use existing Endpoint fields before adding setup options.
For example, the test-only `Studio/1` consumer joins a room at the selected
`wss` entry using the preconfigured `room` option and leaves on disposal.
The fixture checks dispatch, not a WebSocket transport. An extension cannot
override an existing messaging or fixed Media mapping.

WebRTC `signalingreference` and RTP `sessiondescription` require absolute HTTPS
URIs without embedded credentials. The Registry rejects recognized credential
fields and query names, including percent-encoded names. WebRTC options cannot
store negotiated state such as SDP offers, ICE candidates, fingerprints, SSRCs
or session URLs. The WHIP and WHEP session objects omit the session location
and signaling data from `ToString()`. Providers still have to determine
whether an otherwise opaque routing value grants access.
Both Media entry points reject malformed
URI text before platform URI parsing can normalize it, including raw spaces,
control characters, backslashes and invalid percent escapes. Valid escaped
references retain their authored spelling; validation does not fetch them.

Draft Media selectors such as `SRT`, `WebRTC` and `RTP/2` receive the Media
rules in every Endpoint validation path. These paths include
`ValidateAuthored`, ordinary `Materialize`,
`RegistryDomainRules.ValidateEndpointMetadata`, Registry writes and captured
federation reads. Registry writes and captured reads also reject such an
Endpoint when it contains Message Resources. The shared `HTTP` selector
receives the Media rules only through `ValidateMediaAuthored`,
`MaterializeMedia` and `ValidateMediaEndpointMetadata`. W62 in
[xregistry/spec#721](https://github.com/xregistry/spec/issues/721) asks the
draft to define how validators tell the two uses of `HTTP` apart.

An SRT `streamid` can contain at most 512 UTF-8 bytes. Validation checks a
literal authored value directly and checks a value that contains `{` only after
template expansion. Metadata keeps an omitted Stream ID distinct from an
explicitly empty one. Validation does not require the structured Stream ID
convention and does not show that a native connection accepts the value. W64
in [xregistry/spec#721](https://github.com/xregistry/spec/issues/721) asks the
draft to define the size unit, the template rule, literal braces, U+0000 and
empty values.

Literal Media addresses must use a scheme that matches their selector and
include an explicit port where required. These checks apply before publication
and again after binding templates. An absent address list still leaves
connection setup to the caller. An address record without a URI cannot
be used as a materialized network address.

| Selector | Address schemes | Explicit port |
| --- | --- | --- |
| `SRT` | `srt` | Required |
| `WebRTC` with WHIP or WHEP signaling | `https` | Not required |
| `WebRTC` with `external` signaling | Any scheme except `file`, `data` and `javascript` | Not required |
| `RTSP/1.0` and `RTSP/2.0` | `rtsp` or `rtsps` | Not required |
| `RTP/2` and `MPEGTS-UDP` | `udp` | Required |
| `RTMP/1.0` | `rtmp` or `rtmps` | Required |
| `RIST-Simple/2020` and `RIST-Main/2024` | Any scheme except `file`, `data` and `javascript` | Not required |
| `HLS`, `DASH` and `HTTP` | `http` or `https` | Not required |

W63 in [xregistry/spec#721](https://github.com/xregistry/spec/issues/721) asks
whether an RTP session description can supply the destination instead of the
`udp` address and port.

Standalone Endpoint validation also checks the inherited `deprecated` object.
`effective` and `removal` use Core timestamp syntax, and `removal` cannot
precede `effective` when both are present. `alternative`, the model's `docs`
member and Core `documentation` use URI-reference syntax. Optional null values
and extension members remain unchanged. Validation does not expand templates
outside protocol options or acquire deprecation references.

URI-reference checks accept IPv6 and IPvFuture host literals. A port may be
empty or contain any number of ASCII digits. The checks reject IPv6 zone
identifiers and other port text. Concrete communication addresses also require
platform URI parsing and protocol-specific address checks.

SPEC-008 aligns Message declaration names and shapes with the domain prose:
`basemessage`, HTTP `status`, NATS `reply-to`, optional AMQP `subject`, and
Endpoint Group-target references. SPEC-008 also replaced the merged HTTP
`query` array with a string map. The packaged Message model now restores the
array of objects with `name` and `value` members. The selected protocol
definitions use `stringtemplate` for text such as HTTP status and MQTT topic,
`key_binary` for a binary Kafka key, and `correlation_data_binary` for MQTT.
The domain validator processes native declaration objects before their JSON
kinds or literal nulls can be lost. The Media include uses the
corrected Group target as described above. No compatibility alias bypasses
validation. W20 in
[xregistry/spec#721](https://github.com/xregistry/spec/issues/721) proposes
migration guidance that defines value preservation and conflict handling for
the legacy `basemessageuri` and NATS reply fields. The implementation does not
migrate them.
Message HTTP status literals must be 100-599 and cannot coexist with `method`.
Level-1 status templates are preserved for later substitution.

`python eng\sync_models.py --check` compares packaged resources with the pinned
corpus and explicit successor correction manifest. Intentional source updates use the reviewed specification workflow and
`python eng\sync_models.py`; do not edit copied resources directly.
The source Apache-2.0 license is included in the package.

## Compiler and metadata validation

A compiled `RegistryModel` retains both its supplied `Source` and its
include-resolved `ResolvedSource`. The latter retains Resource imports and
does not add Core defaults. A caller can capture both representations and the
original source URI to interpret the model later without acquiring includes.
When updating `/modelsource`, send the authored JSON to let the server resolve
includes. To resolve them locally, compile with your resolver and send
`ResolvedSource` instead. Do not send `EffectiveModel` for this: it expands
Resource imports as well, so it does not preserve shared type identity.

A model update that disables `hasdocument` for a Resource type with existing
Document-bearing Versions returns `hasdocument_violation`. This includes
zero-byte Documents and Documents stored externally. A Document URL cannot be
reclassified as a metadata extension by the same update.
The reverse change returns `model_compliance_error` while the type has
metadata-only Versions. It does not create Documents for existing Versions.
If existing Resource metadata cannot satisfy a proposed Meta attribute
definition, the update returns `model_compliance_error` and retains the current
model and metadata.

The Resource import depth limit counts every hop, including hops whose
target definitions were resolved by an earlier import. The caller's work
budget also covers import reference text and resolution lookups.

During include expansion, URI user information and IPv6 zone identifiers are
part of the document identity. References that differ in either component use
separate cache and cycle entries. Each distinct external document consumes one
include-document slot, and the supplied resolver controls acquisition.
Query-only includes replace the containing document's query while retaining its
authority, including an IPv6 zone. If the URI parser would reinterpret an
authored numeric host as IPv4, live expansion rejects references that use or
inherit that authority before invoking the resolver. An explicit canonical IPv4
reference does not reuse a source authored with a different numeric host.
Live expansion rejects malformed URL spellings, such as raw spaces and bad
percent escapes, before calling the resolver. It also checks the entire
include pointer before looking up any member or requesting an external document.
Within one `$includes` list, all entries are checked before any of its
targets are requested. Valid includes still expand in authored order.

`RegistryModel.CompileCaptured(originalSource, resolvedSource, options, token)`
interprets previously captured model material without any external resolver.
It preserves `Source`, verifies directive and JSON Pointer syntax, rejects
local cycles and overlong chains before following the disallowed hop, and
checks known local members using the normal local/earlier-include precedence.
Capture does not treat an ambiguous numeric authority as proof of a local
reference.
This also applies when another include is external: an unrelated external
reference cannot override locally known definitions. The resolved copy must
be include-free and satisfy the full model language.
With a `file:` source URI, both live expansion and capture recognize drive-qualified
Windows include paths and relative paths containing spaces. Backslash-relative
paths and native UNC paths require a Windows drive or UNC source URI. Rooted
POSIX paths containing spaces require a POSIX file source URI. A path that
identifies the source document is checked as local. Live expansion delegates
external paths to the configured resolver; capture does not open them.

Directory mappings and OCI use this shared interpretation. Capture validation
is bounded by the supplied JSON and work limits; it does not download a model,
authenticate a publisher, or reconstruct unretained external include contents.
An earlier external include can make later included members unknowable, but
explicit authored members still take precedence. A capture containing only
local includes is compared completely. Binding-specific URI access policies
remain separate from model-language validation.

Conditional Version extensions cannot shadow Resource-level navigation names,
even in inactive nested `ifvalues` branches. Model annotation references receive
URL/URI syntax checks without fetching; a supplied icon cannot be empty.
Imported collection overlays are checked after their system definitions exist,
so immutable collection URLs survive compilation and frozen-model restart
without weakening their flags or duplicating imported Resource type identity.

Flat-model peer-name processing retains measured allocations of roughly
1.1/2.1/4.2 MB for 256/512/1024 attributes. Expanded and effective JSON output
enforces committed-byte and output-capacity limits before retaining an
oversized result.
Exact-byte/+1, reentrant/independent-budget and owning-JSON regressions cover
these distinctions. Elapsed samples on this shared host are not a latency SLO.

`RegistryModelCompilationOptions.ChargeWork` charges expansion, effective-model
construction and the attribute and constraint checks to the caller's cumulative
budget. Repeated imported definitions and their strings are charged each time
they are written. `CompileCaptured` observes cancellation during these
operations. `RegistryMetadataValidationOptions.ChargeWork` charges the input and
retained PATCH context's JSON text lengths, in UTF-16 code units, before
copying them. These input charges include values of type `any`, whose contents
are not type-checked. Scalar validation and each strict enumeration comparison
are charged separately. The local node limit also bounds the comparison count
when no callback is supplied.

Engine metadata PATCH and Document-form PUT supply retained discriminator
context from the mutation snapshot. Header decoding without that context still
requires its own discriminator values. Resource
XID targets exclude Meta, built-in compatibility modes compare
case-insensitively without changing extension enums, and timestamp enums and
Group constraints compare exact normalized instants. `ValidateGroupConstraints`
provides a pure host-facing check for already-populated values: it neither
applies defaults nor mutates metadata or acquires references.
The compiler rejects two constraint keys that resolve to the same attribute,
such as `rs.color` and `rs['color']`. Group instance constraints match Group
type constraints by resolved segments, so either spelling replaces the type
constraint. W34 in
[xregistry/spec#721](https://github.com/xregistry/spec/issues/721) proposes
this rule.

For a resolvable one-hop alias, the engine checks each target Version against
the referring Group's `enum` and `equals` constraints. This check also applies
when the target is created or updated. Referring Group defaults do not change
the alias or target and do not supply a missing value for the constraint.
Creating or changing a constrained alias requires read access to its target
Resource, Meta and Versions. A rejected target update does not reveal the
identity of a referring Group. W33 in
[xregistry/spec#721](https://github.com/xregistry/spec/issues/721) proposes
requiring these checks at alias creation and making the checks after target
changes optional. The engine performs both.

Public TUnit tests compare all eleven built-in source hashes with independent frozen values,
check model-specific contracts, unknown-kind errors and ownership. The
`eng/test-model-packages.ps1` probe packs into a new local feed, uses a fresh
package cache and package references (not project references), and publishes and
runs real native consumers for both TFMs on the executing platform.
At `6b3aa35`, the fresh package-only consumer passed on Windows x64 under
.NET 8 and .NET 10, including Media dependency resolution and general-composite
isolation. Both JIT controls were rejected; this does not qualify other native
platforms or full Media behavior.

## Domain behavior and current boundaries

The actual Schema model supports mixed formats in an unconstrained Schema
Group, optional per-Group format defaults/constraints, wildcard extension
metadata and Core numeric Version generation. The domain tests cover the
9-to-10 ordering boundary, non-reuse after deletion, exact Documents and
concrete incompatible Avro evolution requiring a different Resource. Text
schemas sent as inline JSON strings need the appropriate non-JSON
`contenttype` (for example `text/plain` for Protobuf); `format` does not
silently change the Core media-type conversion contract.

CloudEvents composite exports use the allowed single-JSON-object form and
permit any of the three subregistries to be absent. This does not add a YAML
parser or establish that every illustrative document in the specification has
been semantically reviewed.

Registry-of-Registries publication has [pure catalog rules](catalog.md) shared
with Federation. Server writes opt in through the Resource's explicit
`modelcompatiblewith` identity, not through collection names or loading the
unmodified packaged model. Trusted hosts can deliberately select
`CompileForServer(RegistryModelKind.Registry)` or `CompileAllForServer()`; the
FileServer sample uses these for its Registry/all built-in choices. These
presets annotate model source while preserving packaged includes/imports and
leave the ordinary compilation and custom-model paths unchanged.
These checks preserve endpoint-free base entries
and unknown extensions and never authorize or acquire an advertised source.

Concrete Message `dataschemauri` selection is available through
[`SchemaObjectSelector`](schema-selection.md): JSON Pointer, Avro record,
Protobuf message and bounded XSD structural selectors retain the complete
authorized document context. When `dataschemaxid` identifies a local Schema
Resource, any `dataschemauri` must equal that Resource's complete self URL.
Use a URI alone for a fragment-selected object. Message inheritance and Endpoint authoring/consumer
materialization have separate [Message](message-materialization.md) and
[Endpoint](endpoint-templates.md) APIs. Neither definition materialization nor
schema selection sends runtime application messages or implicitly acquires a URI.

Some reviewed obligations remain explicit application/source/policy or
qualification duties. Non-identical non-Avro schema evolution remains
unsupported rather than declared compatible; YAML and arbitrary schema dialects
are not silently accepted. See the generated [conformance ledger](conformance.md);
these boundaries are not hidden behind successful model compilation. Related
qualification work is centralized in the [roadmap](roadmap.md).
