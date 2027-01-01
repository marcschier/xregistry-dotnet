# Message definition materialization

`XRegistry.Models` exposes `MessageDefinitionMaterializer.MaterializeAsync` as
a public, transport-independent package entry. It resolves canonical
`basemessage` chains and composes definition metadata. It does not implement a
broker, fetch schemas, render application-context templates, or publish runtime
messages. The timestamp sentinel remains a constraint, not a request to read a
clock during definition materialization.

Use `MessagePropertyBinding` after materialization to create or check concrete
properties. Before sending through a producer Endpoint, call
`EndpointDefinition.ValidatePublicationAsync` with the selected Message,
the actual outer content type and the decoded payload. These operations do
not send the message.

## Explicit source and Registry context

A `MessageDefinition` contains owned `RegistryJson` metadata and the
caller-established `Location`. Optional `RegistryRoot`, `Model`, and `Path`
describe its actual Registry/type context. These values are independent of
untrusted `self`, `xid`, authorization or compatibility claims in metadata.

A Message Resource type is a Resource type whose `modelcompatiblewith` is
`https://xregistry.io/xreg/domains/message/specs/model.json`. The materializer
resolves one such type for a definition from its `Model`, or from the built-in
Message model when `Model` is absent. A `Path` must identify a Resource or
Version of a Message Resource type. Any other path, including one with a view suffix
or a Version path with the ID `null` or `request`, fails with
`invalid_attribute`. Without `Path`, the model must declare exactly one Message
Resource type, and a type that other Groups import counts once. A model with no
such type, or with more than one, fails with `message_context_required`.

The `MessageDefinitionSource` callback is the only acquisition seam. It must
authorize the metadata read before accessing a source. It receives the authored
reference, resolved target URI, referring definition, local typed XID if any,
depth, and source JSON limits. It returns an owned definition with its actual
source context, or an explicit unresolved outcome.

```csharp
using XRegistry;
using XRegistry.Models;

var model = BuiltInRegistryModels.Compile(RegistryModelKind.Message);
var registryRoot = new Uri("https://registry.example/registry");
var baseUri = new Uri(
    "https://registry.example/registry/messagegroups/shared/messages/base");
var baseline = new MessageDefinition(RegistryJson.Parse("""
    {"envelope":"CloudEvents/1.0",
     "envelopemetadata":{"type":{"value":"example.created"}},
     "dataschemaformat":"JSONSchema/draft-07",
     "dataschemauri":"https://schema.example/created"}
    """), baseUri, registryRoot, model);
var authored = new MessageDefinition(RegistryJson.Parse("""
    {"basemessage":"/messagegroups/shared/messages/base",
     "protocol":"HTTP","protocoloptions":{"method":"POST"}}
    """), new Uri(
        "https://registry.example/registry/messagegroups/http/messages/created"),
    registryRoot, model);

var result = await MessageDefinitionMaterializer.MaterializeAsync(
    authored,
    (request, token) =>
    {
        token.ThrowIfCancellationRequested();
        // This example authorizes only one already-owned metadata object.
        if (request.TargetUri.AbsoluteUri != baseUri.AbsoluteUri)
        {
            return ValueTask.FromResult(MessageDefinitionSourceResult.Unresolved(
                MessageDefinitionSourceStatus.AccessDenied));
        }
        return ValueTask.FromResult(MessageDefinitionSourceResult.Found(baseline));
    });

if (!result.IsComplete)
{
    Console.WriteLine(result.UnresolvedStatus);
}
else
{
    Console.WriteLine(result.Constraints.BindingKind); // ExplicitProtocol
    Console.WriteLine(result.Constraints.PayloadContentType); // application/json
}
```

A client can implement the same callback using its own already-authorized
metadata reader, constructing `MessageDefinition` from the returned
`RegistryJson` and actual Registry/base-URI context. No Models dependency on
Client or Federation is needed. An acquiring callback should use
`request.JsonLimits` while reading rather than allocating an unbounded response
and waiting for the materializer to reject it afterward. Redirects, credentials,
transport trust, cancellation inside synchronous callback code and any I/O
deadline remain caller responsibilities.

Local `/...` references require the referring definition's own `RegistryRoot`
and `Model`. The built-in Message model is not a fallback for local references.
They must identify Message Resources or Versions, including shared
imported Message types. Group, Meta, collection, `$details`, network-path and
server-generated pseudo-Version targets are rejected before acquisition.
Other relative forms are not guessed. Absolute locations use the BCL URI
representation and must not contain user information.
The selected Registry root retains significant empty path segments; only a
missing terminal slash is added for relative resolution. Server admission is
separate: it checks local base kinds/model types without requiring existence or
acquiring any definition.

## Composition and constraints

Acquisition proceeds from the authored definition toward the oldest base.
Composition then proceeds in reverse: derived values override inherited values,
objects/maps merge recursively by exact property name, and other JSON values
replace the previous value. Arrays are replaced atomically, preserving order
and duplicates; literal null is an overlay value, not an implicit JSON Merge
Patch deletion. Unknown/schema objects receive only this structural treatment.
Their contents do not become source references, templates, property declarations
or schema-language composition instructions.

The result preserves the original definition and returns the traversed
`Definitions`, the requested `References` and the `PropertySources` map. An
inherited relative schema or specification URI keeps the Registry and base-URI
context of the definition that declares it, which its `PropertySources` entry
names. It is not rebound to the derived Registry. URI normalization detects
repeated requests and aliases of the actual source, but it does not rewrite
retained metadata values. A fragment remains part of definition identity.

`PropertySources` has one entry for each JSON pointer in the returned
`Metadata`, including the root pointer `""`. Each entry names the definition
that supplied the value. A merged object takes the most derived definition
that contains it, and any other value takes the definition that set it last.
Values that the domain rules add, such as the `type` and `required` defaults
and the `specversion` and `time` values, take the source of their declaration.
Values that model completion adds take the authored definition. Inferred
`specversion`, `id`, `type`, `source` and `time` declarations take the source
of `envelope`. An inferred CloudEvents `dataschema` value takes the source of
`dataschemauri`, and an inferred `datacontenttype` value takes the source of
the Message's `datacontenttype`. A pointer that completion removed has no entry.

For a complete chain, the authored definition's Message type validates the
composed metadata once, after every overlay. No base is validated against a
model on its own. Reading a definition checks only its location, its object
shape, the configured limits, and, when it carries `Model` or `Path`, its
Message Resource type. A base's `RegistryRoot` and `Model` resolve its own
local `basemessage` reference. System-defined attributes such as `xid` and
`epoch` are validated only when present, so definition-only input does not
need to supply them. Supplied readonly Core attributes are still validated. An
attribute that the model does not declare fails with `unknown_attribute`, so a
custom model must declare its extensions.
`RegistryDomainRules.CompleteMessageMetadata` then applies the domain rules
and defaults to the inherited result, not to an individual overlay.

Outside property declarations, an absent or null value takes its model default
at every object level, when the model defines one. A required attribute that
is still absent or null fails with `invalid_attribute`. An optional nested null
is omitted. An optional top-level null without a default stays in the result
as an overlay value. A null item in a modeled array or map fails with
`invalid_attribute`, even when the item type is `any`. A value of type `any` is
copied unchanged, including any null inside it. An incomplete chain applies
declaration defaults to the available overlays without claiming that the
complete definition has been validated.

Model completion validates property declarations but cannot change them.
Before validation, the materializer uses the domain rules to complete the
declaration containers that the effective selectors choose. An `envelope` of
`CloudEvents/1.0` selects the `envelopemetadata` object. A `protocol` selects
containers inside the `protocoloptions` object. `AMQP/1.0` selects the
`properties`, `application-properties`, `message-annotations`,
`delivery-annotations` and `footer` objects. `KAFKA`, `HTTP` and `NATS` select
the `headers` array, `HTTP` also selects `query`, and `MQTT/5.0` selects
the `user_properties` array. An absent or null selector takes its model
default, and the comparison ignores case. Other values, such as `MQTT`,
`MQTT/3.1.1` and `HTTP/1.1`, select no declarations. A selected container
with another JSON shape, including null, fails with `invalid_attribute`.

The completed containers replace the model-completed ones before and after
validation. A caller's model therefore applies no defaults inside a
declaration, and an absent `value` stays absent. The domain rules supply the
`type` and `required` defaults instead. Only an AMQP `application-properties`
declaration can constrain a property to literal null. Any other literal
null `value` fails with `invalid_attribute` at its own `/value` pointer.
Declaration errors from the domain rules surface before caller-model errors.
The full cross-aspect checks run after model completion.

Composed definitions must satisfy schema-format dependencies, schema locator
exclusions, selected protocol rules, literal property types and same-plane
content-type agreement. A change of `protocol` discards inherited
`protocoloptions`. A change of `envelope` discards inherited `envelopemetadata`
and `envelopeoptions`. Neither change resets the other selector. An omitted
selector inherits the previous value. A case-only change does not reset it.
Core identity and management fields and the base's own `basemessage` reference
do not become part of the derived definition.

`Constraints` exposes envelope, protocol and payload views. An explicit protocol
has precedence over the envelope's implicit bindings. Envelope-only definitions
do not invent a concrete protocol. Structured CloudEvents distinguish the outer
representation's content type from the nested payload type.

When `envelope` matches `CloudEvents/1.0` without regard to case, the
materializer adds an empty declaration for each missing `specversion`, `id`,
`type`, `source` and `time` attribute, and the domain rules complete each one.
The `specversion`, `id`, `type` and `source` declarations become required. A
`specversion` without a `value` gets `1.0`, and a `time` without a `value` gets
the `0000-01-01T00:00:00Z` sentinel. Declaring `required: false` for
`specversion`, `id`, `type` or `source` fails with `invalid_attribute`.

Inference never replaces an authored `value`. A resolvable `dataschemauri`
supplies the CloudEvents `dataschema` URI, preserving the fragment that
selects the schema object. Registry-root-relative references use the declaring
Registry. If both references are explicit, they must identify the same object.
An inline schema or `dataschemaxid` alone does not supply a URI. An unresolved
schema template or missing base can leave a `message_schema_uri` obligation.

In binary mode the Message's `datacontenttype` describes the event data and
can supply a missing CloudEvents content type. Neither `dataschemaformat`
nor a structured envelope's media type supplies it. A required, unresolved
content type leaves a `message_payload_content_type` obligation.

`IsComplete` describes base-chain availability, not proof of schema identity,
schema validity, transport support, endpoint reachability or discharged
`Obligations`. Inspect both the completeness result and outstanding obligations
before constructing or matching runtime messages. No Group metadata or broker
state is implicitly acquired.

## Bind one runtime message

Use a CloudEvent's `type` as the Message ID when possible. Select the exact
ID and, if necessary, the supplying Group. If the two names differ, provide
an explicit mapping from a trusted discriminator to an ID and Group, then
check the actual `type` against the selected declaration. For non-CloudEvents
messages, choose a protocol discriminator such as an AMQP subject, not the
first definition in a collection. For a breaking wire change, publish a
new ID and type. Set the old Resource's `meta.deprecated.alternative` to the
replacement URL rather than changing the old wire contract.

```csharp
var endpoint = EndpointDefinition.Materialize(RegistryJson.Parse("""
    {"usage":["producer"],"protocol":"HTTP","messages":{"order.created":{
      "envelope":"CloudEvents/1.0","envelopeoptions":{"mode":"binary"},
      "envelopemetadata":{"type":{"value":"order.created"},
        "source":{"value":"https://shop.example/sites/{site}"}},
      "protocol":"HTTP","protocoloptions":{"method":"POST",
        "headers":[{"name":"X-Site","value":"{site}"}]},
      "datacontenttype":"application/json"}}}
    """));
var message = endpoint.SelectMessage("order.created");
var definition = await MessageDefinitionMaterializer.MaterializeAsync(
    new MessageDefinition(message.Metadata,
        new Uri("https://registry.example/endpoints/orders/messages/order.created")));
var properties = MessagePropertyBinding.Create(definition,
    values: RegistryJson.Parse("""{"/envelopemetadata/id":"order-42"}"""),
    variables: RegistryJson.Parse("""{"site":"west/1"}"""));
var payload = """{"order":42}"""u8.ToArray();
await endpoint.ValidatePublicationAsync(message.MessageId, properties,
    payload, "application/json");
```

`Values` maps a JSON Pointer to each property's concrete value. The pointer
names the declaration itself: `/envelopemetadata/id`, not
`/envelopemetadata/id/value`. For a list, `/protocoloptions/headers/0` names
the first occurrence. `Constraints` retains the associated names, types
and order. Match incoming names and occurrences to their declarations in
the transport adapter before calling `MessagePropertyBinding.Validate`.
Pass only declared properties and the applicable variable bindings.
Validation does not infer variables from the wire or fill missing values.
Literal null in AMQP application properties is distinct from absence.

`Create` uses the same variable for every occurrence, encodes URI variables
once, and substitutes text variables literally. In the example, `source`
ends in `west%2F1` and `X-Site` contains `west/1`. CloudEvents `string`
values are literal. An unresolved placeholder, invalid rendered HTTP status,
incomplete base chain or missing required value fails before publication.
Use `timeProvider` to supply a clock. All current-time declarations in one
message use the same UTC instant. Neither operation mutates the definition.

Supply HTTP query names and values as unescaped strings. `GetHttpQuery()`
percent-encodes each component, including literal `%`, `&` and `#`, preserves
repeated names and omits the leading `?`. `GetAmqpMessageId()` returns the
native `ulong`, `Guid`, bytes or string selected by the declaration. Supply
a fresh ID when the definition leaves it open. `GetAmqpUserId()` returns
bytes, decoding Base64 for `binary` and encoding text as UTF-8. Multipart
media types require one MIME boundary of 1 to 70 characters.

When the transport selects the CloudEvents mode, pass `cloudEventsMode:
"binary"` or `cloudEventsMode: "structured"` to `Create` or `Validate`.
In structured mode, the outer type does not determine the event data type.
The publication check compares the actual outer type with the Endpoint and
Message declarations even when no HTTP header was declared.

Materialize the selected candidate's `Metadata` directly, not a reparsed
copy. The publication check ties the result to that exact candidate and
rechecks both Group and Endpoint selectors after inheritance. A schema
reference or inline schema requires an explicit `validatePayload` callback.
The callback receives the binding, decoded payload and cancellation token.
Use `binding.Definition.PropertySources` to establish the declaring context.
For a URI, authorize acquisition, select the concrete object with
`SchemaObjectSelector.SelectAsync` from `XRegistry.Validation` using the
full selector and the exact acquired document reference, then validate the
payload against the selected object. For example, a Protobuf document URL
alone is not a message selector. A JSON Schema pointer can select an object
that refers to another document. Authorize that dependency separately in
`Validation.ResolveReference`; never use a different schema when the host
denies access. Selecting a schema is not evidence that the payload matches it.
A missing validator, negative decision or
exception prevents acceptance. Do not change the bytes between validation
and delivery. The host still owns transport encoding, credentials, external
trust and any format-specific obligations.

## Unavailable sources, bounds and failures

The Message specification permits dangling, unreachable and unauthorized bases
without a resolution error. A source reports `NotFound`, `Unavailable`, or
`AccessDenied` explicitly; the materializer stops and returns `IsComplete=false`
with the first unresolved reference/status and available overlays. Missing
callbacks return `SourceNotConfigured`. These are not empty successful
definitions, and no alternative source is tried. Incomplete metadata does not
claim complete constraint validation.

Unexpected callback exceptions propagate. Invalid JSON/model/domain metadata,
cycles and exhausted limits fail with structured `RegistryException` diagnostics;
they are not converted into tolerated missing-base outcomes. Cancellation is
observed before source calls, during traversal/composition, after acquisition
and while awaiting an asynchronous callback that ignores its token.

`MessageMaterializationOptions` supplies inclusive finite limits:

- `MaxDepth`: base-reference depth, with the authored root at zero; defaults to 16.
- `MaxTotalBytes`: aggregate UTF-8 metadata bytes across acquired definitions;
  defaults to 16 MiB.
- `MaxWork`: explicitly charged data traversal, merge, copying, inference and
  provenance work; defaults to 1,000,000 units.
- `JsonLimits`: Core per-definition/output bytes, nesting, nodes and exact
  number-token limits. Generated defaults must fit the output limit too.

Model compilation/validation also retains its own Core limits. These limits
bound this operation's work and metadata; they are not a promise to preempt
arbitrary synchronous caller code or to cap the complete process heap.

Materializer diagnostics include `message_cycle`, `message_depth_limit`,
`message_byte_limit`, `message_work_limit`, and `message_context_required`.
Core/domain errors such as `invalid_attribute`, `byte_limit` and `node_limit`
retain their precise paths. Returned metadata is independently owned and remains
usable after input buffers/documents are released.

This is definition materialization evidence, not a claim of complete Message
instance generation/matching, schema-language execution, native qualification,
or overall client/server completion.
