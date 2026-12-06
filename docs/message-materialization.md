# Message definition materialization

`XRegistry.Models` exposes `MessageDefinitionMaterializer.MaterializeAsync` as
a public, transport-independent package entry. It resolves canonical
`basemessage` chains and composes definition metadata. It does not implement a
broker, fetch schemas, render application-context templates, or publish runtime
messages. The timestamp sentinel remains a constraint, not a request to read a
clock during definition materialization.

## Explicit source and Registry context

A `MessageDefinition` contains owned `RegistryJson` metadata and the
caller-established `Location`. Optional `RegistryRoot`, `Model`, and `Path`
describe its actual Registry/type context. These values are independent of
untrusted `self`, `xid`, authorization or compatibility claims in metadata.

A Message Resource type is a Resource type whose `modelcompatiblewith` is
`https://xregistry.io/xreg/domains/message/specs/model.json`. The materializer
resolves one such type for a definition from its `Model`, or from the built-in
Message model when `Model` is absent. A `Path` must identify a Resource or
Version of a Message Resource type. Any other path, including a `$details` path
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
`dataschemaformat`. A pointer that completion removed has no entry.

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
copied unchanged, including any null inside it. An incomplete chain skips
completion and returns the merged overlays without defaults, inference or
validation.

Model completion validates property declarations but cannot change them.
Before validation, the materializer uses the domain rules to complete the
declaration containers that the effective selectors choose. An `envelope` of
`CloudEvents/1.0` selects the `envelopemetadata` object. A `protocol` selects
containers inside the `protocoloptions` object. `AMQP/1.0` selects the
`properties`, `application-properties`, `message-annotations`,
`delivery-annotations` and `footer` objects. `KAFKA` selects the `headers`
object, `HTTP` and `NATS` select the `headers` array, and `MQTT/5.0` selects
the `user_properties` array. An absent or null selector takes its model
default, and the comparison ignores case. Other values, such as `MQTT`,
`MQTT/3.1.1` and `HTTP/1.1`, select no declarations. A selected container
with another JSON shape, including null, fails with `invalid_attribute`.

The completed containers replace the model-completed ones before and after
validation. A caller's model therefore applies no defaults inside a
declaration, and an absent `value` stays absent. The domain rules supply the
`type` and `required` defaults instead. A literal null `value` survives only
where the domain rules accept it, such as an `any` CloudEvents extension
attribute or an `any` KAFKA header, and it keeps its source. Any other literal
null `value` fails with `invalid_attribute` at its own `/value` pointer.
Declaration errors from the domain rules surface before caller-model errors.
The full cross-aspect checks run after model completion.

Composed definitions must satisfy schema-format dependencies, schema locator
exclusions, selected protocol rules, literal property types and same-plane
content-type agreement. Changing a selector does not silently erase inherited
options. Contradictory composed declarations fail rather than being repaired
by dropping constraints. W15 in
[xregistry/spec#721](https://github.com/xregistry/spec/issues/721) proposes
that Message define this merge and an explicit result for an incomplete base
chain. The recorded design decision would reset selector-specific options when
a selector changes. The implementation keeps inherited options until Message
defines that reset.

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
`specversion`, `id`, `type` or `source` fails with `invalid_attribute`. The
Message specification states this `required` rule only for `id`, `type` and
`source`. The implementation also applies it to `specversion`, which
CloudEvents requires in every event. W50 in
[xregistry/spec#721](https://github.com/xregistry/spec/issues/721) proposes
adding `specversion` to the attributes that Message makes implicitly required.

Inference never replaces an authored `value`. When it infers a value, it adds
the declaration if that is missing. A string `dataschemauri` becomes the
`value` of the CloudEvents `dataschema` declaration unchanged. When
`dataschemauri` is present, an authored `value` in that declaration must equal
it exactly, or materialization fails with `invalid_attribute`. A value that
contains `{` is a URI template and is not compared. An inline schema in the
top-level `dataschema` attribute has no independently established URI, so the
materializer records a `message_schema_uri` obligation instead of inventing
one. If the `datacontenttype` declaration has no `value` and `dataschemaformat`
is a string, the materializer calls `PayloadContentTypeResolver` first. If the
resolver is unset or returns null, a format that starts with `JSONSchema/`,
ignoring case, maps to `application/json`. Any other format records a
`message_payload_content_type` obligation. Inferred values are validated like
authored values. W16 in
[xregistry/spec#721](https://github.com/xregistry/spec/issues/721) proposes
that Message permit only deterministic inference and otherwise require an
explicit value or report an unresolved outcome.

`IsComplete` describes base-chain availability, not proof of schema identity,
schema validity, transport support, endpoint reachability or discharged
`Obligations`. Inspect both the completeness result and outstanding obligations
before constructing or matching runtime messages. No Group metadata or broker
state is implicitly acquired.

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
