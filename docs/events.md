# Interaction events

The core `RegistryInteractionEvents` accumulator implements the scoped
`core/events.md` envelope and interaction-wide combination rules. It is not
a subscription service or a second mutation engine.

```csharp
var events = new RegistryInteractionEvents(
    publicRegistryRoot, uniqueInteractionId, processingTime);
events.Record(
    RegistryEventEntity.Group,
    RegistryEventAction.Updated,
    "/dirs/d1",
    ["epoch", "modifiedat", "name"],
    epoch: 1);

var batch = events.Seal();
// Persist the prepared events with the authoritative mutation before delivery.
foreach (var change in batch)
{
    var structuredCloudEvent = change.ToJson();
}
```

The host supplies the Registry root, processing timestamp and interaction ID.
It must guarantee that interaction IDs are **case-insensitively unique for the
Registry's lifetime**, including after restarts. The accumulator cannot prove
that property without authoritative storage. Its event IDs are stable
standard Base64 encodings of the UTF-8 bytes of `correlation:ordinal`. The
corresponding OPC UA `EventId` contains those bytes, so converting it back to a
CloudEvent preserves the event ID. Treat event IDs as opaque. The same
transaction ID appears in the mutation response's `xRegistry-txid` header
when events use it. If persistence reports a committed cleanup failure or an
unknown commit outcome after response preparation, the error header and body
carry that same ID. An ID does not establish whether the mutation committed.
`CorrelationHeaderValue` provides the shared HTTP codec's safe encoding.

All events use the same UTC interaction time, normally the timestamp assigned
to changed entities. Structured events use CloudEvents `specversion: "1.0"`
and `io.xregistry.<entity>.<action>` types. The `data` object always carries
`action`, `registry`, `xid`, `time`, and `txid`, including for deletions.
The payload timestamp uses the Registry's timestamp spelling. The CloudEvents
context carries the same instant and uses `xregtxid` for the transaction ID.
Hosts that send binary-mode CloudEvents can use `GetPayload()` for the JSON
body and map the CloudEvents context to their transport separately. No runtime
serializer discovery is needed.

## Combination and validation

For each subject, deleted outranks created, which outranks updated. Deprecation
is a separate event, deduplicated by subject/type. Known changed names merge
without duplicates. If any merged update observation omits its changed-name
knowledge, the resulting updated event omits the list rather than reporting an
incomplete subset. Created, deleted, deprecated, model and modelsource events
cannot receive changed lists, even an empty list.

Subjects are checked against their entity types and canonicalized without
folding case-sensitive IDs. Resource Meta changes are Resource events whose
subject is the Resource, with names such as `meta.defaultversionid`; no
`io.xregistry.meta.*` type is invented.

`RecordDefaultVersionChange` includes every non-null attribute name from both
the old and new Version metadata and the changed Resource Meta pointer/time
fields. It does **not** emit Version-updated events merely because the default
pointer moved.

Limits bound distinct events, raw observations, supplied/merged names, encoded
name lengths and aggregate retained names. Failed observations do not partially
modify earlier entries. `Seal` precomputes bounded owning JSON before returning
an immutable batch; it cannot be changed afterward.

## Host responsibilities

The lifecycle engine decides which entity changes actually occurred and
records all required parent/membership/model/deprecation observations.
Creating an accumulator does not generate those effects automatically.
It also owns per-entity authorization and whether exposing changed names is
appropriate for the event recipient.

For MQTT 5, `MqttRegistryEventSink` sends one structured CloudEvent per
non-retained QoS 1 publication (`application/cloudevents+json`). Configure
the TLS broker, Registry topic base, all RPC response topics, a separate
event topic and a delivery policy. The host checks the batch before sending
and waits for each PUBACK. The sink accepts at most 65,535 events and
64 MiB of prepared packets per batch. A broker acknowledgement does not
confirm subscriber processing. Deduplicate retries by CloudEvents source
and ID. No event topic is advertised by the Registry RPC binding.

The subscriber authorizes its topic and broker separately. Pass the topic,
Content Type and payload to `MqttRegistryEvent.Parse`. It verifies the MQTT
root read URI and payload and returns a metadata address without reading
it. Model, Model source and Capabilities use service read topics. The event
keeps the interaction's `xregtxid` and `data.txid`, not RPC Correlation Data.

For broadcast OPC UA events, the route resolver supplies the complete changed-name set
only when every subscriber to the notifier may see every name. Otherwise, it
returns `null` to omit `Changed`. The sink rejects a partial set.
For subscriber-specific delivery use `PublishToAsync` with the active
monitored item, event admission and individual name checks. A denied name
omits the entire list for that subscriber without dropping the event.
Before resolving routes, the sink rejects multiple lifecycle events for the
same canonical subject and duplicate pairs of event type and subject. A
deprecation event may accompany a lifecycle event, but the host must still
supply the complete event set for the committed interaction.
The configured RegistryType `EventSourceUrl` must match every event's `source`
exactly, including any trailing slash. The sink copies that value to
`SourceUrl` rather than rewriting the event's identity.

For an event-capable OPC UA host, call `OpcUaRegistryEventSink.Attach` while
building the AddressSpace. Supply the client-facing Registry root URL and a
unique Property NodeId. The sink installs the read-only `EventSourceUrl`
String in the companion namespace and links the Registry to the Server
Object. Register the subtree and the root notifier with the NodeManager.
Neither a UA endpoint nor the Registry's `registryuri` supplies this URL.
Hosts that do not serve events need not install the Property.

Call `LinkNotifier` for each direct Registry-to-Group, Group-to-Resource
and Resource-to-Version edge. Do not substitute a collection folder for
one of these links. The domain selects the metadata-only mapping and
declares the applicable `GeneratesEvent` references on its ObjectTypes.
For a deletion, `DeletionNotifierXid` identifies the closest ancestor
surviving the whole batch. Resolve it against the committed AddressSpace.
`/` means the Registry and `null` means the Server Object. Retain the deleted
Object's pre-delete `SourceNode` and `SourceName` separately. Subscribe to
the Server Object to observe whole-Registry deletion.

When the host owns Registry lifecycle, call `PrepareRegistryCreation` on
the new `OpcUaRegistryLayout` at creation, never on startup or recovery.
Call `PrepareRegistryDeletion` on the complete pre-deletion layout. It
includes Groups, document Resources and every retained Version. A budget
failure rejects the batch instead of silently dropping descendants.
Metadata-only Resources require a domain event mapping. These helpers
prepare events, not storage mutations. Commit the batch with the lifecycle
change and retain the pre-deletion routes until delivery.

Prepared events must be committed with their mutation, normally through a
durable outbox, before a delivery sink observes them. Delivery retries and
consumer deduplication do not authorize automatic mutation retries. This module
does not define SSE, watch endpoints, transport-specific subscription APIs,
cross-registry ordering or exactly-once delivery. End-to-end server/outbox
integration is not currently qualified; the outstanding evidence work is
tracked in the [roadmap](roadmap.md#integration-work).
