# Document validation

`IDocumentValidator` checks schema source documents, Avro IDL protocols, GraphQL
SDL and the declared gRPC source and descriptor-set profiles, not xRegistry
metadata or application data instances. `BuiltInDocumentValidator` returns `Valid`,
`Invalid`, `Unsupported` or `Indeterminate` with owned diagnostics. It never
turns an unsupported construct, exhausted budget or unresolved reference into
successful validation.

API storage, validation and operation selection are separate. The API model
accepts Documents without requiring an operation resolver. With
`validateformat: true`, the Registry uses its enabled `formats` and the
configured validator. A valid result sets `formatvalidated: true`. A profile
violation rejects the entire write, even with `strictvalidation: false`.
An unchecked Document is not a successful validation.

`ApiOperationDocumentResolver.Capabilities` lists the optional resolver's
formats, media types and selector forms. Select the API Version first, then
apply the profile's selector to that Document. A selector match does not
validate the whole Document or authorize a service call. The profile sections
below describe supported subsets and dependency limits.

`ResolveReference` receives the reference, which can include URI user information
or query data. If no Document is supplied, the `reference.unresolved` diagnostic
detail does not echo the reference value.
Cancellation stops the validator from waiting for the resolver. The callback
must still honor cancellation and enforce its own I/O deadlines.

| Format family | Current syntax policy |
| --- | --- |
| JSON Schema | draft-07, 2019-09, 2020-12 structural/keyword validation with explicitly resolved references; same-dialect embedded resources and draft-07 plain-name IDs. Undefined draft-07 ID fragments, dynamic evaluation and custom meta-schema processing are unsupported. |
| XML Schema | XSD 1.0 through hardened, preflight-bounded `XmlSchemaSet`; no DTD/external resolver. XSD 1.1 and unqualified constructs are unsupported. |
| Avro | `Avro/1.8.2` and `Avro/1.11.0` check grammar, names and references, unions, records, enums, fixed types and defaults. Logical annotations use underlying wire types. Valid decimal annotations retain precision and scale for resolution. `AvroProtocol/1.12.0` checks JSON protocol declarations and message contracts. `AvroIDL/1.12.0` checks IDL protocols and caller-resolved imports. Complete IDL grammar coverage remains open. |
| Protobuf | Proto2/3 lexer and declaration/type/field/default/enum/reserved/service checks, with explicit imports. Custom options, groups and extensions are unsupported. No protoc subprocess. |
| gRPC | `gRPC/proto3` uses the Proto3 policy and requires at least one service declared in the supplied root document. Imported source uses its declared syntax. `gRPC/descriptor-set` checks bounded Proto2, Proto3, Edition 2023 and Edition 2024 runtime descriptors, including selected field, enum and dependency rules and RPC message references. Full descriptor and option validation remains open. Operation selection is available separately through `ApiOperationDocumentResolver`. |
| GraphQL | `GraphQL/September2025` validates the SDL subset described below, using the charset in `DocumentContentType` when supplied. `GraphQLIntrospection/September2025` checks the UTF-8 JSON response and its reconstructed schema. |
| OpenRPC | `OpenRPC/1.4` checks UTF-8 JSON document metadata, reusable components, and every method contract without selecting an operation. Active method, descriptor, and external Draft-07 schema references use only the configured resolver and share the document limit. `ResolveApiDocumentReference` can supply each dependency's media type and effective URI; standalone schema dependencies accept UTF-8 `application/schema+json` or `application/json`. Reusable schemas share an index of `$id` resources within their owning document. Acquired standalone schema documents share a separate resource index. If the resolver returns no document for a URI, validation rechecks that URI against IDs declared by other acquired schemas without calling the resolver again. An explicit denial returns `Indeterminate` immediately. Relative IDs in imported documents resolve against their effective URI. Pointers into `components.schemas` must resolve to schema positions. External Draft-07 references are followed within depth and work limits; if a target remains unavailable, validation returns `Indeterminate`. Schema instances are not validated. |
| OpenAPI and Swagger | `OpenAPI/3.0`, `OpenAPI/3.1`, and `Swagger/2.0` check UTF-8 JSON or YAML entry documents, reusable schemas, and reached operation contracts. Standalone validation checks reusable OpenAPI parameters, headers, request bodies, responses, examples, links, and security schemes, and reusable Swagger body parameter and response schemas. It checks operations in unused reusable Path Items and Callbacks, including local and external aliases, without following operation-link targets or adding operations to the active inventory. It does not fetch example payloads or security service URLs. Set `DocumentContentType` for YAML and `ResolveApiDocumentReference` for dependencies with their own media types or effective URIs. Declared non-UTF-8 charsets are unsupported for entries and dependencies. A Responses Object is required in OpenAPI 3.0 and Swagger 2.0, but optional in OpenAPI 3.1. All acquisition uses the configured resolver. This does not establish full JSON Schema or API document conformance. |
| WSDL | `WSDL/1.1` checks abstract messages and operations, binding and port references, and the mapping of bound operations and faults to a port type. For SOAP 1.1 it also checks transport and style, `use` and abstract message-part references, fault names and cardinality, and the action and address rules for the standard HTTP transport. Actions and endpoint addresses are never fetched. It checks message part targets against built-in XSD types and supplied global declarations. When a target is missing, it follows XSD dependencies through the caller's resolver, within the shared WSDL document limit. Imports without a location may use an absolute namespace as a catalog key, but that key is not a retrieval base. Targets that remain unsupplied can return `Indeterminate`. It compiles dependency-free schema sets, but does not establish full SOAP binding conformance. `WSDL/2.0` checks abstract interfaces, native message patterns, and reachable XML Schema declarations. Both support declared media types and content-aware import resolvers without requiring an operation selector. |
| Smithy | `Smithy/2.0` assembles the supplied JSON AST or UTF-8 IDL document and checks every operation closure. Standalone validation checks service and resource traits and bindings, service errors, and resource identifiers and properties even outside operation closures. Missing targets return `Indeterminate`. Data shapes outside operation closures receive bounded structural, recursion, default, and trait checks. Use `DocumentContentType = "text/plain"` for IDL. Shape IDs do not trigger document acquisition. This does not establish full Smithy model conformance. |
| Apache Thrift | `Thrift` validates IDL against a subset of the Apache Thrift 0.25.0 grammar. It defaults to UTF-8 and accepts a supported `text/plain` charset from `DocumentContentType`. The operation resolver selects methods from `text/plain` entry documents. |
| JSON Structure | Draft-04 Core document/type/namespace/reference/union/compound grammar and bounded primitive restrictions. Required extensions, inheritance and unqualified extended primitive const/enum rules are unsupported. |

API operation resolution rejects malformed declared media types before parsing
the entry document. A declaration uses ASCII and names a concrete media type
without repeated parameter names or parameters without values.

For a standalone Avro data schema whose declarations are all vendor-owned,
call `BuiltInDocumentValidator.ValidateVendorAvroSchema`. For Avro 1.12.0
JSON or IDL protocols whose declared types are all vendor-owned, use
`BuiltInDocumentValidator.ValidateVendorAvroProtocol` or
`BuiltInDocumentValidator.ValidateVendorAvroIdlAsync`. IDL uses the caller's
reference resolver and checks type declarations during import validation,
including JSON protocols whose messages a schema-only importer does not export.
These validators reject named
type declarations whose effective namespace is `io.xregistry` or a child of it,
including nested types and types that inherit a protocol namespace. They do
not check aliases or protocol names against this type rule. Ordinary Avro
validation does not infer ownership or enforce the vendor namespace rule.

Draft-07 `$ref` objects ignore all sibling keywords, following
[Core section 8.3](https://json-schema.org/draft-07/draft-handrews-json-schema-01#rfc.section.8.3).
Ignored `$id` values do not change the reference base, and ignored subschemas
do not dispatch additional callbacks. Referenced targets still undergo schema
checks, including targets located inside otherwise ignored sibling content.
Modern dialects continue to check `$ref` siblings. Dynamic reference evaluation
remains unsupported.

Keyword recognition follows the selected standard dialect. Draft-07 treats
later keywords, including `$defs`, `$anchor`, dependent/unevaluated keywords
and dynamic references, as unknown annotation content. The 2019-09 dialect
likewise ignores `prefixItems`, `$dynamicRef` and `$dynamicAnchor`; 2020-12
ignores `additionalItems`. Unknown content does not declare schema positions,
register anchors or acquire nested references, but still consumes the whole
Document's parsing budgets. Recognized keywords retain their shape checks,
and recognized dynamic constructs remain `Unsupported`.
The modern standard meta-schemas reserve `definitions` and `dependencies`
with their legacy shapes, so those checks remain in place. See
[draft-07 Core section 4.3.1](https://json-schema.org/draft-07/draft-handrews-json-schema-01#rfc.section.4.3.1),
the [2019-09 meta-schema](https://json-schema.org/draft/2019-09/schema)
and the [2020-12 meta-schema](https://json-schema.org/draft/2020-12/schema).
This policy does not implement custom vocabularies or instance annotation output.

Anchor spelling follows each Core meta-schema: 2019-09 requires an ASCII
letter first and permits colons thereafter; 2020-12 also permits an initial
underscore but forbids colons. Encoded references resolve those names after
one fragment decode. Dynamic references undergo URI checks and dynamic anchors
undergo anchor checks before their semantics report `Unsupported`.
The reserved 2020-12 `$recursiveAnchor` uses the standard meta-schema's anchor
string shape, not the 2019-09 boolean shape. Malformed values are `Invalid`;
well-formed dynamic constructs remain unchecked.

The validator processes supplied Documents as ordinary schemas, not as
meta-schemas selected by another schema. Modern `$vocabulary` declarations
therefore retain their URI-name and boolean-value syntax checks without
activating vocabulary support requirements, as required by
[Core section 8.1.2](https://json-schema.org/draft/2020-12/draft-bhutton-json-schema-01#section-8.1.2).
Unknown required declarations do not cause an ordinary schema to fail.
`$vocabulary` is forbidden in subschemas, and `$schema` requires a resource
root with an absolute URI declaration. Draft-07 forbids nested `$schema`
declarations even with `$id`; modern resource roots may repeat the selected
dialect, while differing embedded dialects remain unsupported.
Malformed dialect URIs are `Invalid`, while well-formed unrecognized dialects
remain `Unsupported`. No custom meta-schema is acquired or evaluated.

Modern root `$id` values are validated before identifier registration and must
resolve to absolute URIs. Empty fragments are removed from their canonical
identity; references to that identity reuse the supplied Document without
acquisition. Relative IDs require an absolute containing retrieval URI.
The retrieval URI remains a separate alias, with its fragment excluded from
the acquisition identity. Distinct captured Documents declaring the same
canonical ID are `Invalid`, including IDs differing only by an empty fragment.
Authored bytes and the caller's retrieval origin remain unchanged. This follows
[2019-09 Core section 8.2.2](https://json-schema.org/draft/2019-09/draft-handrews-json-schema-02#rfc.section.8.2.2)
and [2020-12 Core section 8.2.1](https://json-schema.org/draft/2020-12/draft-bhutton-json-schema-01#section-8.2.1).

Nonfragment `$id` declarations in recognized schema positions create embedded
resources. Each resource has its own canonical URI, relative-reference base,
anchor namespace and JSON Pointer root. Relative IDs resolve against the
nearest containing resource, not against a sibling's ID. A canonical-resource
pointer starts at that resource's root; a containing-Document pointer keeps
its authored structural path across resource boundaries. References within
the target use the nearest resource scope. Repeated and circular references
reuse registered resources, including forward references within one captured
Document and aliases registered by acquired Documents.

Resources may reuse anchor names in different scopes; duplicates within one
scope and conflicting canonical IDs are `Invalid`. Unknown annotation content
does not register embedded IDs during ordinary traversal. Source selection
retains the complete Document and owned dependency bytes, not a detached
resource serialization. Parsing charges the captured bytes and nodes once;
embedded URI registration, anchor names and reference-scope lookup consume semantic work.
All resource contents remain subject to the same operation-wide budgets.
This implements same-dialect static resource resolution, not instance
evaluation, cross-dialect bundles or dynamic references.

Draft-07 fragment-only `$id` declarations name schema positions within the
containing resource; they do not establish a new pointer root. Names begin with
an ASCII letter and may then contain letters, digits, hyphens, underscores,
colons and dots. Relative references within a named schema retain the
containing resource's base. Duplicate names within that resource are `Invalid`.
Pointer IDs and IDs combining another URI component with a nonempty fragment
are `Unsupported`: draft-07 leaves their effect undefined. A draft-07 `$ref`
object still ignores all siblings, including `$id`, so an ignored ID does not
register a resource or name. This follows
[draft-07 Core sections 8.2 and 8.3](https://json-schema.org/draft-07/draft-handrews-json-schema-01#rfc.section.8.2).

JSON Schema reference fragments undergo strict UTF-8 percent decoding once
before choosing JSON Pointer or plain-name anchor resolution. Encoded anchors
therefore resolve as anchors, and encoded leading slashes select pointers.
Raw whitespace and backslashes fail before callback dispatch, as do malformed
percent escapes and invalid UTF-8 in fragments. Callbacks receive fragment-free
references; alternate encoded spellings reuse the acquired Document. Generic
authority validation and platform-dependent resolution remain unverified. A
caller-supplied scoped IPv6 retrieval URI retains its zone identifier and user
information when a relative identifier or reference keeps the same authority.
The same address without the zone identifies a different Document. These
checks validate schemas, not application instances.

The shared bounded ECMA-262 pattern parser accepts two-digit `\xHH` and
four-digit `\uHHHH` escapes inside character classes, including range
endpoints. Range ordering compares decoded UTF-16 code units; escaped
controls and backspace have their character-class meaning. Reversed ranges
and malformed fixed-width escapes are `Invalid`. Character-set escapes can
appear in a class, but using them as range endpoints remains `Unsupported`,
as do Unicode property escapes, backreferences and legacy octal escapes.
Pattern processing charges the authored character count, not expanded range
size. This checks syntax only; it does not match application values or claim
complete ECMA-262 regex support. Smithy pattern traits use the same syntax policy.

Outside a character class, `\b` and `\B` are boundary assertions and cannot
take quantifiers. Inside a class, `\b` remains the backspace character and
can participate in a range. ASCII-letter `\cA` through `\cz` escapes outside
classes are parsed as single character atoms, including when quantified.
Legacy nonletter control escapes remain `Unsupported`. These distinctions
follow the ECMA-262 assertion and character-escape grammar; they do not add
pattern evaluation.

Standalone XSD imports, includes and redefinitions use only `DocumentValidationOptions.ResolveReference`.
Each location resolves against the retrieved containing schema's URI and
inherited `xml:base`, including a base on the dependency declaration itself.
Rooted and network-path locations require an absolute base; they never become
filesystem paths. Without a Document URI or XML base, ordinary relative locations
retain named-reference callback lookup. A relative XML base without a containing
absolute origin reports `Indeterminate`; an authored absolute XML base can
establish that origin. For a scoped IPv6 origin, accepted relative locations
that retain the authority preserve its zone identifier and user information.
Different zones, or an absent zone, identify different Documents. These cases
have not yet been validated on the target runtimes and platforms.

Locationless imports use the namespace as an explicit catalog key, not a
retrieval origin for the catalog's relative dependencies. Malformed retrieval
spellings fail before callback dispatch. Schema-location fragments select
captured schema elements by XML ID shorthand or XPointer `element()` parts,
using the same pointer grammar as WSDL. The callback receives only the
fragment-free Document reference. Multiple fragments share captured bytes;
different pointers selecting the same element share one compiled schema object.
The selected schema retains inherited QName namespaces and XML base for its
dependencies. A fragment-only location reuses its containing captured Document
unless XML base resolves it elsewhere. A fragment in `DocumentUri` can also
select the root schema from already supplied container bytes.

Every container remains subject to byte, node and nesting limits, including
unselected content, before schema selection. The compiler checks only the
selected declaration graph; it does not validate unrelated schemas in the
container. Missing targets remain unresolved, duplicate IDs and non-schema
targets are invalid, and malformed pointers fail before acquisition. Empty
fragments and pointers containing only unsupported schemes remain `Unsupported`.
Shared and circular dependencies reuse parsed schemas and input-byte charges.
The completed graph is depth-checked before native schema compilation, so
acquiring shorter paths first cannot hide a longer cached chain. XML parsing,
graph traversal and compilation consume the shared work budget. Cancellation
propagates without dispatching later references. These acquisition rules do not
enable additional XSD constructs or qualify complete XSD 1.0 conformance.

The bounded compiler accepts XSD 1.0 `xs:all` content models and checks their
native particle constraints: children are element declarations, the group occurs
at most once, and each child occurs at most once. Optional elements retain
`minOccurs="0"`; invalid group placement, duplicate element declarations and
illegal occurrence values fail schema compilation. This validates schema
declarations, not application instances. WSDL 2.0 element selection shares that
compiler and retains the authored `xs:all` rather than translating its children
into separate message choices.

Finite occurrence reservations parse both `minOccurs` and `maxOccurs` using
XML Schema integer syntax, including whitespace, signs and leading zeros.
Arbitrary-width values cannot bypass the budget through integer overflow.
The larger finite occurrence value contributes to the cumulative structural
reservation; `maxOccurs="unbounded"` still reserves a finite minimum.
Oversized reservations report `Indeterminate` with `limit.work` before
compilation. Malformed or negative occurrence values report `Invalid`.
This does not enable the explicitly unsupported compiler constructs.

XSD 1.0 union simple types can use ordered `memberTypes` QNames, inline simple
types, list members and nested unions. The native compiler resolves supplied
member types and rejects missing types, complex-type members and cyclic type
definitions. Unqualified pattern-value matching inside a member still prevents
compilation. Union member counts contribute multiplicatively to the
structural work reservation, including repeated references, so nested unions
cannot reach unreserved expansion. Exhausted reservations report `limit.work`.
This conservative bound can leave a valid schema unchecked.
WSDL selection retains authored union member order and complete schema context;
it does not select a runtime member type or rewrite unions as message choices.
Application instance validation and serialization remain outside this API.

XSD 1.0 choice content models retain native element, nested choice, sequence
and wildcard particles. The compiler checks unique particle attribution,
consistent element types and legal occurrence ranges; ambiguous wildcard
overlap and conflicting same-name declarations are invalid. Required empty
choices preserve native compiler warnings as `Indeterminate`, not successful
validation. Branch counts multiply the structural work reservation, including
nested and sequential choices; annotations do not count as branches. This
conservative policy can leave valid schemas unchecked when reservations exceed
the budget. Unsupported constructs inside a branch still prevent compilation.
WSDL selection returns one global message element with its owned choice XML,
without selecting an instance branch or creating additional operation candidates.

XSD 1.0 complex content uses native extension and restriction checks for
base types, particles, mixed content, attributes and derivation prohibitions.
Missing or cyclic bases and invalid restrictions fail compilation. Imported
bases use the same caller-resolved schema graph; the compiler cannot retrieve
them independently. Each complex-content declaration doubles the cumulative
structural reservation for base/local composition, bounding chains before
native compilation. This conservative reservation can leave valid derivations
unchecked. WSDL selection retains the authored base QName, local declaration
and complete schema context rather than flattening inherited particles.
Unqualified pattern-value matching remains outside the compiler policy;
extension does not bypass that boundary.

Named XSD model groups and attribute groups use native QName resolution,
including caller-resolved imported definitions. Model groups retain sequence,
choice and all particles; attribute groups retain their attribute declarations.
Missing and cyclic definitions, conflicting attributes and illegal particle
combinations fail compilation. Group and attribute-group names occupy separate
symbol spaces. Each reference doubles the cumulative structural reservation,
including repeated references and references within definitions, so cached
definitions cannot bypass expansion limits. Valid long chains may remain
unchecked under this conservative bound. WSDL retains references and complete
schema context without copying group members into the selected declaration.

XSD 1.0 `key`, `unique` and `keyref` declarations use the native compiler's
restricted selector and field XPath grammar. It rejects missing selectors or
fields, malformed paths, undeclared prefixes, duplicate constraint names,
missing referenced keys and unequal key/keyref field counts. Forward references
and caller-resolved imported keys remain available. XPath text reserves
`(character count + 1)^2` work before dependency acquisition; all
declarations share the cumulative work budget. Long paths can therefore remain
unchecked. WSDL preserves selectors, ordered fields and referenced QNames in
the owned schema declaration. This checks schema definitions only: it does not
evaluate XPath against application instances, enforce instance uniqueness or
establish that an instance's key references resolve.

XSD 1.0 redefinitions use caller-acquired schema dependencies and native
type/group derivation checks. A redefined type must derive from its original
name; group and attribute-group self-references retain their native occurrence
and uniqueness constraints. Missing originals, incorrect bases and namespace
contradictions fail compilation. No-namespace originals can adopt the containing
namespace through native chameleon processing. Each `redefine` doubles the
structural reservation in addition to its content's existing reservations,
so valid long chains can remain unchecked. This policy requires acquisition
even for annotation-only redefinitions; unavailable targets remain unresolved.
WSDL exposes original global elements while retaining both schema documents and
the authored replacement context. It does not rewrite retained element XML
with the effective redefined type or generate application instances.

XSD pattern facets undergo a grammar check before native compilation because
the native compiler also accepts .NET-only regex forms. Lookaround,
backreferences, lazy quantifiers and omitted lower repetition bounds are
invalid XSD patterns. The grammar check retains XSD escapes, Unicode categories,
character-class subtraction, alternation and grouped repetitions. Native
compilation checks character ranges and available Unicode properties.
Each pattern reserves `(character count + 1)^2` work; finite repetition bounds
multiply the existing structural reservation with overflow-safe parsing.
Pattern nesting shares the depth limit. Exhaustion leaves the schema unchecked
rather than reaching unreserved native compilation.

This policy does not match pattern values. Native schema compilation can
otherwise evaluate defaults, fixed values and enumeration facets against
patterns without a matching deadline. A schema graph containing both a pattern
and any enumeration or element/attribute default or fixed value therefore
reports `Unsupported` with `xsd.pattern_value_unsupported`, including when the
declarations are unrelated or occur in different acquired Documents.
WSDL retains authored pattern text and separate facets; it does not rewrite
anchors, combine facets or validate application values.

Avro 1.8.2 and 1.11.0 read logical annotations through their
underlying wire schemas, following the publisher's
[logical-type rules](https://avro.apache.org/docs/1.11.0/spec.html#Logical+Types).
Unknown names are ignored for reading; optional native UUID, date, time,
timestamp and duration representations are not supplied by this API.
Annotations cannot bypass underlying type, fixed-size or default checks.
Reader/writer compatibility uses the underlying schemas and retains its
directional promotion rules. Authored annotations are not rewritten.
Decimal annotations on bytes and fixed declarations retain valid precision
and scale for schema resolution. Precision is a positive JSON integer; scale
defaults to zero and must lie between zero and precision. Invalid annotations
fall back to their underlying schema rather than rejecting otherwise valid
wire declarations. Two valid decimal annotations require equal precision and
scale in addition to underlying reader/writer compatibility.
Fixed declarations use exact signed-byte capacity, without floating-point
logarithms: `10^precision` must not exceed `2^(8 * size - 1) - 1`.
Integer text, fixed size and precision reserve squared work before large
integer arithmetic. Oversized reservations remain `Indeterminate`; bytes
decimal precision does not acquire a host decimal range limit.
This policy does not validate application logical values or serialize them.

`AvroIDL/1.12.0` validation requires a protocol as the root document. A
schema-only root returns `Invalid` (`avroidl.schema_only`) even when Registry
validation is advisory, while a caller-resolved schema-only
import can supply named types. A protocol file cannot contain top-level
namespace, schema, import or named schema declarations. Protocol imports
belong inside the protocol body. A schema-only file can begin with an optional
namespace followed by an optional main schema, then imports and named schemas.
Imports are resolved while parsing, so a callback can run before a later
syntax error is reported. Imported schema graphs are checked in source order,
and imported messages use their defining protocol's namespace.
A schema-only import exposes named types but not messages from a protocol it
imports. Those messages are still checked in a separate protocol scope, but they
do not become selectable operations through that import. The checks use the
same work and node budgets without resolving dependencies again.
An import kind must be an unescaped `idl`, `protocol` or `schema` keyword.
An escaped kind is invalid before its reference is resolved.

Between tokens, only space, tab, carriage return, line feed and form feed are
treated as whitespace. Documentation comments may appear between tokens.
Comments at supported declaration and field positions are retained as
documentation. Comments at other token boundaries do not become metadata.
Qualified and annotation identifiers cannot contain whitespace or comments.
An unquoted `U+001A` at a token boundary ends the file. Subsequent source is
ignored, but an unfinished declaration is invalid.

Identifier parts use the Unicode 15.0.0 `XID_Start` and `XID_Continue`
properties. A leading underscore is also accepted under Avro's name rules,
despite the [1.12 IDL grammar regression](https://issues.apache.org/jira/browse/AVRO-4062).
Backtick-escaped parts use the same policy. Custom annotation names retain their
code points without normalization. Schema, message and field names still follow
Avro's ASCII name rules. Characters added after Unicode 15.0 are not recognized
as identifier characters. `NaN` and `Infinity` are numeric literals when used
alone without backticks. They remain valid as escaped names or as parts of longer
identifiers. Scanning identifier parts consumes work.

`record`, `error`, `enum`, `fixed` and `import` can also refer to named response
types. The parser distinguishes these references from declarations and imports.
The bare, unescaped `void` response denotes `null`. In a field, parameter or `void?`
response, `void` can refer to a named schema.

`array` and `map` start type constructors when followed by `<`. `union` and
`decimal` start constructors when followed by `{` and `(`, respectively.
Otherwise these keywords can refer to named schemas.

When an IDL field or parameter has a union type and a default, the default must
match the first branch. The `?` shorthand places `null` first when the default
is absent or null, and places the other type first otherwise. Imported Avro
Protocol and Schema JSON use the Avro 1.12 first-matching-branch rule. IDL
floating literals retain their floating JSON form, so `1.0` is not an integer
default.

Fixed declarations and enum defaults require semicolons. Record, error and
protocol declarations, and enums without a default, do not accept a
terminating semicolon. A trailing enum comma is invalid. The parser reports
`Unsupported` for repeated annotations on a declaration, annotations on
structural members or union types, conflicting annotations and enum symbol
annotations. An annotation matching a generated `logicalType`, `precision`
or `scale` value is accepted. A floating value such as `4.0` conflicts with a
generated integer precision or scale. Namespace annotations on protocols and
named types must contain strings. A fully qualified name overrides its
namespace annotation. Otherwise, the annotation must contain a valid
namespace. Aliases on named types and fields must be arrays of strings.
Field order must be `ascending`, `descending` or `ignore`. The `doc`
property of each IDL protocol must be a string when present, including for
imported protocols whose messages are not exposed.

Generated representations must satisfy the per-document byte and depth limits.
Their nodes and serialization work count against the operation-wide budgets.
Import materialization and schema traversal also consume work. Before copying
a field type, the parser bounds the cumulative number of copied type nodes
across the root and imported IDL documents and charges work for each copy.
If those copies alone exceed the node limit or exhaust the work limit, later
imports are not resolved. The total byte limit counts input documents, not
generated representations. IDL string decoding and numeric conversion consume
work as well. Integer literals in custom annotations and finite floating-point
defaults can exceed the signed 64-bit range, while `int` and `long` defaults
must fit their declared ranges.
Generated JSON numbers are limited to 1,024 characters, including the sign.
An oversized number or exhausted conversion work returns `Indeterminate`.
Non-finite numeric literals return `Unsupported`. Protocol JSON cannot represent
them as numbers. These checks do not establish full IDL grammar or API document
validation.

Protobuf map declarations reserve their synthetic entry symbol in the containing
message: `foo` reserves `FooEntry`, and `map_field` reserves `MapFieldEntry`.
An authored message, enum, field, oneof or another map cannot reuse that symbol,
regardless of declaration order. The reservation does not affect other message
scopes. This follows the [published map rules](https://protobuf.dev/programming-guides/proto3/#maps)
and applies to the shared gRPC source parser as well.

Underscores capitalize the next non-underscore character, but digits do not
capitalize the letter that follows. For example, `a1b` reserves `A1bEntry`,
while `a1_b` reserves `A1BEntry`. A source field such as `_1a` can produce a
digit-leading entry name such as `1aEntry`.

The descriptor-set parser accepts a digit-leading entry when its effective
`map_entry` option is true, it is nested, and it contains exactly two optional
fields, `key = 1` and `value = 2`, with an integer, Boolean or string key.
The entry cannot contain nested types or extension ranges. Its containing
message must contain one repeated field whose generated entry name matches the
message name. Repeated encoded options merge. The last `map_entry` value applies.
Validation and operation selection check supplied and caller-acquired entries,
including unselected messages, under the shared work budget.

The same key and value checks apply to an ordinary-name entry when an ordinary
message field references it and its effective `map_entry` flag is true. That
field must be repeated, and its generated entry name must identify a nested
message in the same scope. Multiple matching fields can refer to an ordinary
entry. Proto2 also accepts a group-typed reference. An ordinary entry without a
message-field reference receives ordinary message checks, but not map-specific
shape checks.

Proto2 and Proto3 validation and operation selection interpret one direct,
non-extension uninterpreted `map_entry` option with the identifier `true` or
`false`. Repeated or compound options and missing or non-Boolean identifiers
report `Invalid` with `protobuf.option`. If an encoded value is also present, the
uninterpreted value must match the last encoded value. A conflict reports
`Unsupported` with `descriptor.map_entry_option`. A `true` uninterpreted value
receives the same map checks as an encoded value, including in unselected and
caller-acquired messages. Other map-entry interactions remain open.

An explicit `jstype = JS_NORMAL` is valid for any field. `JS_STRING` and
`JS_NUMBER` require a 64-bit integral field, as in
[Protobuf's descriptor validator](https://github.com/protocolbuffers/protobuf/blob/v33.5/src/google/protobuf/descriptor.cc).
A descriptor field may supply one direct uninterpreted `jstype` identifier.
It must name a declared value and agree with any encoded `jstype`. A conflict
reports `Unsupported`; validation does not choose which value takes precedence.
`ctype` accepts the declared `STRING`, `CORD`, and `STRING_PIECE` values in
source and in descriptor fields, with the same encoded/direct agreement rule
for descriptors. This checks option values, not C++ storage behavior.
For Proto2 and Proto3 descriptor fields, `packed: true` requires a repeated
packable scalar or enum, while `packed: false` does not. Direct uninterpreted
`packed` options must be Boolean and agree with any encoded value.
Enabled `lazy` and `unverified_lazy` options require a message-type field in
both source and descriptors. Disabled flags do not impose that restriction.

Proto2 source oneof fields can declare type-checked defaults. Repeated and map
fields cannot declare defaults, and Proto3 source rejects explicit field
defaults. A oneof must contain at least one field. Empty statements inside it
are invalid. The gRPC source parser applies the same checks to caller-resolved
Proto2 imports.

The source and descriptor parsers use the same JSON-name rules. Proto3 checks
both the names derived from field identifiers and the effective names after
`json_name` overrides. Proto2 uses the publisher's best-effort policy for
collisions involving a derived name. Custom names cannot use bracketed
extension syntax. Setting the message option
`deprecated_legacy_json_field_conflicts` to `true` skips the uniqueness and
bracket checks, but does not permit NUL in a JSON name.
Enum values with different numbers cannot share a generated label after
removing a matching enum-name prefix and converting to PascalCase. Aliases
with the same number remain valid when `allow_alias` is enabled. The enum-level
`deprecated_legacy_json_field_conflicts` option permits these label collisions
in Proto2 only.

The gRPC source profile requires a service in the supplied source before
requesting imports. It checks import cycles in both document validation and
operation selection. A cycle reports `Indeterminate` with `dependency.cycle`,
never successful validation. The server adapter leaves such a document unchecked
in non-strict mode and rejects it in strict mode. Shared acyclic dependencies
remain valid and are retrieved once per distinct document.
The gRPC import depth limit applies to every path, including longer paths
through shared documents. The callback is not invoked for a document first
reached beyond the limit.
When `DocumentValidationOptions.DocumentUri` is supplied for gRPC source,
imports resolve against the URI of each importing document before the callback
is invoked. For a scoped IPv6 base URI, relative imports retain its zone
identifier and user information, including query-only and fragment-only
imports. Malformed URI spellings reject validation before normalization or
retrieval. Without a base URI, the document validator retains named-reference
lookup. The server adapter uses the same configured base and callback; it does
not acquire dependencies independently.
This URI mapping does not implement Protobuf source-tree search roots. The
same import path can resolve to different URIs when files in different
directories use it.

For gRPC Proto3 source operation selection, use `ResolveGrpcSourceTreeAsync`
to supply the entry filename and a callback for the virtual source tree.
Imports use exact, case-sensitive, slash-separated names relative to that
tree's root. The optional document URI is retained in the result and does not
affect lookup. Common dependencies are acquired once, the entry bytes are
never reacquired, and cycles report `Invalid`. The caller owns root lookup
and access policy. Set `DocumentValidationOptions.ProtobufSourceTree` for
built-in Protobuf or gRPC source validation, or via
`SchemaObjectSelectionOptions.Validation` for Protobuf schema selection.
Schema selection retains owned dependency bytes under their virtual filenames.
For binary descriptor sets, `ResolveGrpcDescriptorTreeAsync` and
`DocumentValidationOptions.ResolveProtobufDescriptorSet` request each missing
file by its exact virtual filename. The callback returns a serialized set
containing that file. A file with different casing does not satisfy the
request. The nesting limit counts every dependency path, including paths
through files already present in a set. The callback is skipped when the
acquisition path is already known to exceed the limit.
The supplied descriptor set must declare a service before any dependency
is requested; a service found only in a dependency does not satisfy this rule.
`BuiltInRegistryResourceValidator` can be configured with a callback
that supplies a source tree for each eligible, locally stored Protobuf or gRPC
source Version. If that callback has no mapping for a Version, the adapter
reports `Indeterminate` without consulting its URI resolver.
The adapter advertises binary descriptor-set format validation only when
configured with a per-Version descriptor resolver provider. A null resolver
for an eligible Version restricts that check to bundled files. The adapter
does not advertise or establish descriptor-set compatibility.
In built-in validation, an explicit virtual Protobuf resolver that denies a
dependency leaves the Version unchecked with `dependency.denied`. The
diagnostic does not include the resolver's exception text.
The explicit source-tree and descriptor-tree operation selectors report
the same denial code with status `Denied`, also without exception text.

The validator reports `Invalid` with `protobuf.import` when a source file
repeats a decoded import path. It reports `Invalid` with `descriptor.duplicate`
when a descriptor file repeats a dependency name. These comparisons are
case-sensitive within each file. Different files may import the same
dependency.

Source and descriptor-set field and RPC type names use scoped lookup from
their containing message or service outward. Only declarations in
the same file, a directly imported file or a publicly forwarded import are
visible. A nearer visible message, enum, service or package owns the first part
of a compound reference. Lookup does not fall back when the remaining path is
missing. Fields, oneofs, enum values and service methods do not own compound
prefixes. For a single-part RPC type, a method in that service blocks an outer
type with the same name. A leading dot starts lookup at the global namespace.
Selected gRPC request and response types use fully qualified names without a
leading dot. Scope lookup consumes the shared work budget. Exhaustion reports
`Indeterminate`.

An explicit named descriptor resolver can acquire a missing file by its
Protobuf import name without an absolute document URI. The URI resolver
instead resolves relative names against the containing descriptor document
and requires an absolute base for those names. Either resolver returns
serialized `FileDescriptorSet` bytes containing the requested file. Without
an available dependency, validation remains `Indeterminate`. When a URI
reference inherits a scoped IPv6 authority, the callback URI retains its zone
identifier and user information.

The parser checks Proto2, Proto3, and bounded subsets of Editions 2023 and
2024 descriptors. Unrecognized editions report `Unsupported`. It also
rejects cycles in the resolved file dependency graph, duplicate file names
and name collisions between packages, messages, enums and services.

In a Proto2 or Proto3 descriptor, each `public_dependency` or
`weak_dependency` index must identify an entry in that file's `dependency`
list. An invalid public index reports `Invalid` with
`descriptor.public_dependency`. An invalid weak index reports `Invalid` with
`descriptor.weak_dependency`. Repeated valid indexes are accepted. Missing
weak dependencies remain `Indeterminate` under the same acquisition rules as
other dependencies. Edition 2024 rejects weak imports, even if the named file
is present. It also rejects the legacy `java_multiple_files` option whether
explicitly true or false. An `option_dependency` entry is invalid before Edition
2024. In Edition 2024, option-only imports must have distinct valid names
and cannot duplicate regular imports. They grant no visibility to types
and do not trigger acquisition. When their files are already supplied, the
dependency graph checks those edges for cycles and, in virtual mode, depth.
Custom option interpretation remains unsupported. Validation and operation
selection check supplied and caller-acquired files.

For Proto2 and Proto3 files, the parser checks each message's ordinary field
identifiers and numbers, including nested messages and acquired dependencies.
Inspected field numbers and range endpoints decode each varint to its low
32 bits as a signed Int32. Repeated singular values use the last decoded
value before the field-number and range checks apply.
Field numbers range from `1` through `536870911`, excluding `19000` through
`19999`. Field names and numbers must be unique among the fields in their
containing message. Field, oneof, nested message and enum names also share that
message's scope. Enum value names belong to the enum's containing message or
package, not to the enum itself. Name comparisons are case-sensitive across
all supplied descriptor files. Separate message scopes may reuse names.
Reserved names must be distinct, and reserved ranges use an inclusive start and
exclusive end. Reserved ranges cannot overlap one another or extension ranges.
Extension ranges also cannot overlap one another. Adjacent ranges are allowed.
A field cannot reuse a reserved name, a reserved number or a number allocated
to an extension range. Validation and operation selection both reject violations.
Symbol registration and comparisons between fields and ranges, and between
ranges, consume work. Budget exhaustion returns `Indeterminate`.

Proto3 messages cannot declare extension ranges. This check does not reject a
Proto3 custom option extension solely because it extends a Proto2 message.
An ordinary Proto2 extension range must end at or before `536870912`. Its end
is exclusive. A Proto2 message with `message_set_wire_format = true` may use an
exclusive end up to `2147483647`. A message set cannot contain ordinary fields
and is invalid in Proto3. Repeated encoded message-set options use the last
value. One direct, non-extension uninterpreted `message_set_wire_format` option
can supply `true` or `false`. Repeated or compound options and missing or
non-Boolean values report `Invalid` with `protobuf.option`. If an encoded value
is present, it must match the uninterpreted value. A conflict reports
`Unsupported` with `descriptor.message_set_option`. The checks use each
declaring file's syntax, including for unselected messages and supplied or
caller-acquired files. Each extension range consumes work.
The local `protoc` 35.1 descriptor loader rejects overlapping extension ranges,
while Python Protobuf 7.36.2's descriptor pool accepts them. This parser follows
the compiler's rule.

Optional and repeated fields are accepted for both syntaxes. Required and group
fields are limited to Proto2. A missing label uses optional, and absent type
and type name use the descriptor's scalar default. Message, enum and group
types require a type name. A type name without an explicit type is resolved
to its declaration. Scalar types cannot have a type name, and named fields
must resolve to a visible declaration of the specified kind. Proto3 fields
cannot directly use Proto2 enums. An ordinary message field cannot declare
an `extendee`, including an empty one.

Proto2 descriptor fields can declare scalar or enum defaults, including
optional, required and oneof fields. Repeated, message and group fields cannot
declare defaults. Proto3 fields cannot declare any. An omitted type and type
name use the descriptor's `double` default. Repeated `default_value` entries
use the last decoded string. Each decoded string must contain valid UTF-8.
Booleans require `true` or `false`, strings retain literal UTF-8 contents and
enum defaults must match a value name in the resolved visible enum. Nested and
unselected messages and caller-acquired files are checked as well.

Integer defaults accept decimal, octal and hexadecimal text with an optional
sign and leading ASCII whitespace. The value must fit the field's signed or
unsigned 32-bit or 64-bit range. Unsigned negative zero is accepted. Floating
defaults accept decimal and hexadecimal numbers, infinities and NaNs, including
`nan(payload)`, but not a leading plus or whitespace. Floating checks do not
convert finite values to the target range. Numeric strings containing NUL are
invalid. Byte defaults use C escapes and must escape non-ASCII bytes. Malformed
escapes and invalid byte or Unicode scalar values are rejected.

The local `protoc` 35.1 descriptor loader accepts some out-of-range integer
strings, negative unsigned values, numeric strings containing NUL and
unescaped non-ASCII byte defaults. This validator rejects those inputs, except
unsigned negative zero. Default text and each enum-value comparison consume
the shared work budget. Exhaustion reports `Indeterminate`.

In Proto2 and Proto3 descriptor files, a field's `oneof_index` must identify a
oneof in the containing message, and each member must use the optional label.
Every oneof needs at least one field, and its fields must be consecutive in the
message's field list. A field marked `proto3_optional` must be the sole member
of a synthetic oneof in a Proto3 file. Synthetic oneofs follow real oneofs in
the message's declaration list. Repeated singular index and flag values use the
last decoded value. Validation and operation selection check nested, unselected
and caller-acquired messages. The membership checks consume the shared work
budget. These checks follow the
[descriptor definition](https://github.com/protocolbuffers/protobuf/blob/v33.0/src/google/protobuf/descriptor.proto)
and the descriptor-order policy enforced by `protoc`.

Proto2 and Proto3 descriptor enums must contain at least one value. Proto3
requires the first value's number to be zero. Numbers decode as signed Int32,
with omitted numbers defaulting to zero. A number may be reused only when
`allow_alias` is true. Repeated encoded enum options merge, with the last
encoded `allow_alias` value used. One direct, non-extension uninterpreted
`allow_alias` option can supply `true` or `false`. It cannot be repeated or
contain additional name parts. When the encoded and uninterpreted values
differ, validation and operation selection return `Unsupported` with
`descriptor.allow_alias_option` rather than choosing an interpretation.

Enum reservation ranges have inclusive endpoints across the signed Int32
domain. Ranges cannot overlap, reserved names cannot repeat and values cannot
reuse a reserved name or number. A reservation in one enum does not reserve
that name or number in another enum. Range comparisons and comparisons between
values and ranges consume the shared work budget. Exhaustion returns
`Indeterminate`.
Validation and operation selection check nested, unselected, supplied and
caller-acquired enums.

Feature sets are valid only in Protobuf Editions files, so validation and
operation selection reject them in Proto2 and Proto3 descriptor files. They
report `Invalid` with `protobuf.option` for an encoded feature set, including an
empty one, in file, message, field, oneof, enum, enum-value, extension-range,
service, method or extension field options. They report the same result for an
uninterpreted option whose first name part is the non-extension `features`,
including a compound name such as `features.field_presence`, because
[`protoc` interprets such an option as a feature set](https://github.com/protocolbuffers/protobuf/blob/eca5008a2b845aee8d6ccba99a982a0ffeafd11d/src/google/protobuf/descriptor.cc)
before it rejects the set. The check compares the whole first name part, so
`features_extra` and the extension option `(features)` do not trigger it. When a
file contains both forms, the diagnostic path identifies the encoded feature
set. Within a file, the feature check runs after the edition, syntax, naming,
dependency, enum and message checks, so an error from one of those checks,
such as `protobuf.extension` for a Proto3 extension range, is reported instead.
The feature check covers unselected declarations and both supplied and
caller-acquired files, and it runs on every file of the supplied document before
any missing dependency is resolved.

The descriptor parser identifies inspected fields by both field number and wire
type. It skips other fields, including records that reuse a known number with a
different wire type, when their wire data is valid. This also applies to groups
in parsed messages and options. Group end tags must match. Group nesting consumes
the shared depth, node and work budgets. Within those limits, unmatched,
truncated or stray group tags report `descriptor.wire`.
Supplied field `json_name` strings must be valid UTF-8 and cannot contain NUL.
Proto3 descriptor messages check for collisions in both derived and effective
JSON names. Proto2 permits conflicts with a derived name but checks for
conflicting custom names. Custom names cannot use bracketed extension syntax.
When the message sets `deprecated_legacy_json_field_conflicts`, these conflict
and bracket checks are skipped; the UTF-8 and NUL checks still apply.
Descriptor method `idempotency_level` accepts the three published enum
values. An unknown encoded value or conflicting encoded and uninterpreted
values report `Unsupported`. Selection does not infer a transport method or
retry policy from this option.
Field and enum-value `debug_redact` options check the native Boolean value.
Conflicting encoded and uninterpreted values report `Unsupported`. This
validation does not redact runtime values or change logging.
Source and descriptor validation apply `optimize_for` to regular imports and service
declarations. Only a `LITE_RUNTIME` file can import a `LITE_RUNTIME` file.
A lite file with services cannot enable C++ or Java generic services.
Uninterpreted aggregate option text must be valid UTF-8. The parser does not
interpret custom aggregate syntax, and byte values remain opaque.
Edition 2023 and 2024 files with `syntax = "editions"` support encoded `field_presence`
on files and fields. Files can default to `EXPLICIT` or `IMPLICIT`. A singular
field outside a oneof can override that default with `EXPLICIT`, `IMPLICIT`,
or `LEGACY_REQUIRED`. Repeated fields, oneof members, and message fields do
not inherit implicit presence. An explicit `IMPLICIT` override is invalid
on a message field. Implicit-presence fields cannot declare defaults or use
closed enums. Encoded `enum_type` can select `OPEN` or `CLOSED` on a file or
enum; an enum override takes precedence over the file default. The publisher
default is open, and only open enums must start at zero. The legacy `packed`
option, required label, and group type are invalid.
Encoded `repeated_field_encoding` accepts `PACKED` and `EXPANDED` at file or
field scope. An explicit field override requires a repeated field; `PACKED`
also requires a packable element type. A file default does not make
nonpackable types invalid or change runtime encoding.
Encoded `utf8_validation` accepts `VERIFY` and `NONE` at file or field scope.
An explicit field override is limited to strings and maps with string keys
or values. Neither mode changes UTF-8 requirements for the descriptor itself.
Encoded `message_encoding` accepts `LENGTH_PREFIXED` and `DELIMITED` at
file or field scope. An explicit field override is limited to non-map message
fields. Validation and selection do not encode RPC messages.
Encoded `json_format` accepts `ALLOW` or `LEGACY_BEST_EFFORT` on files,
messages and enums. Messages inherit the setting from their enclosing message
or file unless they override it. Best-effort mode permits conflicts involving
a derived field name, not conflicts between two custom names.
Edition 2024 field references honor `LOCAL` and `EXPORT` metadata and retained
file defaults `EXPORT_ALL`, `EXPORT_TOP_LEVEL`, `LOCAL_ALL`, and `STRICT`. An explicit
declaration overrides the file default. A local message or enum can be used
by fields in its own file but not in an importing file. `STRICT` defaults
to local and prohibits nested exports except for the publisher's top-level
local enum namespace pattern. RPC signatures retain ordinary message resolution.
Editions extension ranges are checked for valid bounds and overlaps with
other ranges, reservations, and ordinary fields. Retained range `declaration`
and `verification` metadata is checked for number, name, and type consistency.
This does not resolve or validate actual extension fields. Other range
options, message sets, other feature overrides, and custom option
interpretation remain unsupported.
Retained Edition 2024 `STYLE2024` checks names in its scope. A retained
`STYLE_LEGACY` override disables the check for that scope unless a descendant
selects `STYLE2024` again. Runtime descriptors may omit source-retained
features, so selection does not infer a missing naming style or visibility default. An empty encoded
feature set does not override the defaults. Other editions report
`descriptor.edition` without applying Proto2 or Proto3 feature rules.
This does not add Editions source validation.

An unrecognized numeric label or type reports `Unsupported`, even if a known
value is also present. Proto2 descriptor decoding retains such enum values as
unknown fields, so this policy can leave an otherwise loadable descriptor
unchecked. Extension declarations, oneof options and map-entry interactions,
complete extension-range semantics, other enum and descriptor options,
and explicit feature-set semantics remain open. A `Valid` result does not
establish complete descriptor validation.

These are declared policies, not claims of universal equivalence to every
upstream schema tool or version. All parsers share finite document, aggregate
byte, depth, node, reference and work budgets. JSON ingestion shares the core's
strict UTF-8, Unicode escape, duplicate-member and number checks.
Protobuf charges each field/value comparison against a reserved-number range to
the cumulative work budget. Exhausting that budget reports `Indeterminate` with
`limit.work`, rather than accepting a declaration whose reservation checks were
not completed.

For standalone OpenAPI validation, a Path Item and its `$ref` chain must not
repeat a fixed field. Validation returns `Indeterminate` rather than choosing
how to combine repeated fields. This check excludes `x-` extensions.

## GraphQL SDL validation and operation selection

`BuiltInDocumentValidator` accepts UTF-8 `GraphQL/September2025` SDL bytes.
The bounded subset contains an optional schema definition, object types, custom
scalars, enums, input objects, interfaces, unions, schema extensions and object,
interface, input object, enum and union type extensions.
Executable definitions, including shorthand queries, are outside this subset.
A spread or variable is not valid in an SDL type or constant declaration.
Output fields can return object, scalar, enum, interface or union types.
Arguments and input-object fields use scalar, enum or input-object types. List
and non-null wrappers are retained. Input objects must have at least one
uniquely named field. A cycle made entirely of required singular input fields
is invalid. Nullable or list fields break such a cycle.
A union must have at least one unique member, and each member must name a
defined object type without wrappers. Members may be declared later, and a
leading `|` is accepted. Unions cannot be input or root types. The validator
checks every declaration, including unselected fields, for unique names,
defined types and the applicable input and output kinds. An enum must define at
least one uniquely named value. `true`, `false`, `null` and names beginning
with `__` are reserved. A query root is required, and root operation types must
be distinct objects. An explicit schema definition does not infer omitted
mutation or subscription roots.

Schema extensions can add root operation types to an explicit schema
definition or to an implicit schema with a `Query` type. With an implicit
schema, `Query`, `Mutation` and `Subscription` are inferred when those types
are defined, and an extension that also declares one of those operation kinds
reports `Unsupported`. If there is no explicit schema definition, an extension
also reports `Unsupported` when `Query` is not defined. Definitions and
extensions can occur in either order. An extension cannot repeat an operation
kind from an explicit definition or another extension, and the resulting roots
must include a query and name distinct object types. An extension must add root
types or directives. Unknown directives remain unsupported. See the
[September 2025 schema extension rules](https://spec.graphql.org/September2025/#sec-Schema-Extension).

An interface must define at least one field. An object or interface can implement
interfaces declared before or after it, with an optional leading `&`. The
implementing type must declare each inherited interface explicitly, define all
of its fields, retain the same argument types and return the same output types
or subtypes. Additional arguments must be optional. A non-null argument is
optional when it has a default. An implementing field can be deprecated only
when the corresponding interface field is also deprecated. Invalid
implementations report `graphql.interface`. Cycles report
`graphql.interface_cycle`. Interfaces cannot be input or root types. These
checks follow the [September 2025 interface rules](https://spec.graphql.org/September2025/#sec-Interfaces).

Supported object and interface type extensions add fields or implemented
interfaces to a defined type of the corresponding kind. Definitions and
extensions can occur in either order. The validator applies all extensions
before checking the resulting type and its interfaces. Objects and interfaces
that implement an extended interface must satisfy its resulting fields.
An extension cannot repeat a field or implemented interface from the
definition or another extension, and it must add a field, interface or
directive. The resolver retains the authored definition of a selected object
field from an extension. Unknown directives remain unsupported. These checks
follow the [September 2025 object](https://spec.graphql.org/September2025/#sec-Object-Extensions)
and [interface](https://spec.graphql.org/September2025/#sec-Interface-Extensions)
extension rules.

Input object type extensions add fields to an input object defined in the same
document. The validator merges these fields before checking references, defaults
and required cycles. Added names cannot repeat those of the definition or
another extension. Extensions of a OneOf input object can add only nullable
fields without defaults. An input object extension cannot add `@oneOf`.
An extension must add fields or directives. Unknown directives remain
unsupported. These checks follow the
[September 2025 input object extension rules](https://spec.graphql.org/September2025/#sec-Input-Object-Extensions).

Enum type extensions add values to an enum defined in the same document.
Definitions and extensions can occur in either order. A definition without
values is valid only when extensions supply them. Added values are compared
case-sensitively with the definition and other extensions before defaults are
validated. An extension must add values or directives. These checks follow the
[September 2025 enum extension rules](https://spec.graphql.org/September2025/#sec-Enum-Extensions).

Union type extensions add members to a union defined in the same document.
Definitions and extensions can occur in either order. The resulting union must
contain at least one member. Added members are case-sensitive, must name defined
object types and cannot repeat members from the definition or another extension.
The validator applies extensions before checking interface field return types.
An extension must add members or directives. Unknown directives remain
unsupported. These checks follow the
[September 2025 union extension rules](https://spec.graphql.org/September2025/#sec-Union-Extensions).

Descriptions may precede the supported schema and type definitions, object and
interface fields, field arguments, enum values and input fields. Quoted and
block strings are checked for termination and valid Unicode scalar values.
Quoted-string escapes are checked as well. A malformed string reports `Invalid` with
`graphql.string`. Description values are not separately exposed or normalized.

Argument and input-field defaults accept `null` for nullable types, built-in
scalar and enum literals, lists and input objects. Each list item and
input-object field is checked against its own type and nullability. An
input-object value cannot repeat a field, name an undefined field or omit a
non-null field without a default. Explicit values take precedence over field
defaults. A non-list, non-null literal can be coerced to singleton lists
recursively.
Empty lists and nullable `null` items are accepted for custom scalar and
input-object element types. Input-object defaults cannot form an expansion
cycle through omitted fields. Nullable `null` values and empty lists terminate
expansion. Incompatible values report `Invalid` with `graphql.default`, and
default cycles report `graphql.default_cycle`.

`Int` defaults must fit a signed 32-bit integer, and `Float` defaults must
convert to finite IEEE 754 doubles without rounding a nonzero value to zero.
`ID` accepts strings and integer literals. Enum literals must match a declared
value case-sensitively. Non-null custom-scalar values report `Unsupported`
because their coercion rules are not known. Defaults are not applied or exposed
separately by the resolver.

SDL accepts standalone custom directive definitions. It checks unique names,
declared locations, argument input types, and constant defaults.
Declared custom directives can be applied to supported type-system
definitions, extensions, fields, enum values, and arguments. The validator
checks the declared location, repeatability, required and unknown
arguments, and constant argument types. A nonrepeatable directive cannot
appear more than once across a declaration and its extensions.
It rejects a directive definition that references itself directly or
through other directives or input types. A recursive input type alone does
not form a directive cycle. Explicit built-in definitions must match the
standard signature, defaults and locations. They do not change the built-in
application rules. Executable uses and undefined directives remain
`Unsupported`.

`@deprecated` is accepted on fields, field arguments, input fields and enum
values. It cannot be repeated at one location or applied to a non-null
argument or input field without a default. The
[September 2025 definition](https://spec.graphql.org/September2025/#sec--deprecated)
declares the optional `reason` argument as `String!`, so an explicit `null` is
invalid.
An invalid location, repeated directive or otherwise well-formed incompatible
reason reports `Invalid` with `graphql.directive`. An empty argument list or a
missing value reports `graphql.syntax`. An input-object value with repeated
fields reports `graphql.default`. A selected field retains its authored field
and argument directives without inserting the default reason. Deprecation on
enum values and input fields is validated but not separately exposed.

`@oneOf` is accepted on input-object definitions and cannot be repeated or
take arguments. Repetition, an argument or placement on another declaration
reports `graphql.directive`. Empty parentheses report `graphql.syntax`.
Each field must be nullable and cannot have a default. A default object value
for a OneOf type must supply exactly one field, and that field's value cannot
be null. The same value rule applies to OneOf objects nested in another object
or list. Violations of the field and value rules report `Invalid` with
`graphql.oneof`. Unknown fields and incompatible values retain
`graphql.default`. A nullable OneOf argument may still default to `null`.
The selected field preserves authored default text, while OneOf type
annotations are not separately exposed. These checks follow the
[September 2025 OneOf rules](https://spec.graphql.org/September2025/#sec-OneOf-Input-Objects).

`@specifiedBy` applies to custom scalar definitions and extensions. The validator
reports `Invalid` with `graphql.directive` when it occurs on another supported
declaration or a built-in scalar, is repeated, lacks its `url` argument, has an
unknown or repeated argument, or has a well-formed non-string `url` value.
Empty parentheses and a missing value report `graphql.syntax`. When reached, a
scalar extension without a name or directive also reports `graphql.syntax`, and
a name beginning with `__` reports `graphql.name`. A supported scalar extension
must target an existing custom scalar and cannot repeat the directive from its
definition or another extension. The validator decodes the GraphQL string
literal and checks that it is an absolute URI, but does not fetch it or infer
scalar coercion. Unknown scalar
extension directives remain `Unsupported`.

[`@skip`](https://spec.graphql.org/September2025/#sec--skip) and
[`@include`](https://spec.graphql.org/September2025/#sec--include) apply only
to executable fields and fragments, not SDL declarations. If no directive
definition has been recognized, either application reached on a supported SDL
declaration reports `Invalid` with `graphql.directive` in both validation and
operation selection. This validator does not execute operations.

`ApiOperationDocumentResolver` accepts this SDL as `text/plain` or
`application/graphql` and selects `#operations/query/<field>`,
`#operations/mutation/<field>` or
`#operations/subscription/<field>`. With no charset, the Document uses UTF-8.
An explicit charset uses the runtime's available strict text decoder.
Malformed or ambiguous media types and unavailable charsets report
`Unsupported` with `contenttype.unsupported`. Invalid UTF-8 reports `graphql.utf8`.
Invalid bytes for another supported charset report `graphql.encoding`.
The resolver does not fetch dependencies or execute an operation.

`GraphQlOperation` retains the root type, field name, authored field definition
with its descriptions, defaults and `@deprecated` applications, output type,
and ordered argument names and types. `IsStreaming` is true for a subscription
selection. `Operation` is undefined and `DocumentPath` is null. The resolver
does not fabricate a JSON operation or pointer. Missing roots and ordinary
fields report `NotFound` after the schema passes validation.

The [September 2025 scalar rules](https://spec.graphql.org/September2025/#sec-Scalars)
require schema documents to omit definitions of the built-in scalar names
`Int`, `Float`, `String`, `Boolean` and `ID`. An explicit definition without
directives, or a non-scalar type definition or extension that uses one of those
names, reports `Invalid` with `graphql.type`. The validator checks directives on
a built-in scalar definition first.

Unknown directives, introspection type references and extensions other than
those described above report `Unsupported`. Selection of
`__typename` on an existing root, or `__schema`
and `__type` on the query root, also reports `Unsupported`. These implicit
fields are not reported as missing.
Full SDL coverage remains open.

For `GraphQLIntrospection/September2025`, `BuiltInDocumentValidator` checks the
JSON response envelope. The root, `data` and `data.__schema` must be objects,
and the top-level `errors` member must be absent. The optional `extensions`
member must be an object. Its contents remain subject to the JSON and resource
limits. Unrecognized top-level members are ignored after JSON parsing.
Descriptions are optional. When returned, they must be strings or `null`,
and wrapping types cannot carry a description.
The validator checks the root and type inventories, complete type references,
interface relationships, and deprecation and OneOf rules. It reconstructs the
named types in memory and applies the same default-value, input-cycle, and
interface field rules as the SDL validator. The resolver applies these checks
before selecting an exact root field. Custom scalar defaults that need
application-defined coercion report `Unsupported`. Neither entry point fetches
URLs or checks schema details that introspection does not represent.

A standalone response cannot reveal a producer that filtered out an entire
deprecated field, argument, input field, enum value or unreferenced type.
Supply the authoritative UTF-8 SDL for the same revision in
`DocumentValidationOptions.GraphQlInventorySdl` or call
`ApiOperationDocumentResolver.ResolveGraphQlIntrospectionAsync` to compare
application inventories before accepting the export or selecting a field.
Both documents share the same limits. The comparison checks roots, type
kinds, interfaces, unions, member names, field and argument types, member
deprecation and OneOf status. It does not compare descriptions, defaults,
directive definitions or applications, or deprecation reasons.

When an introspection type declaration or reference includes a field that does
not apply to its kind, that field must be `null`. Only custom scalars can declare a non-null
`specifiedByURL`.
On the named type declaration, the non-null value must be an absolute URI; it
is not fetched. Supplemental fields on a root or type reference are checked
for their JSON shape. The named type inventory still supplies the definitions
used to reconstruct the schema.
When the response lists a built-in directive, the validator checks its September
2025 locations, repeatability, argument names and types, and whether an
argument default is required or prohibited. For `@deprecated`, it checks the
decoded default reason, `No longer supported`.
The type inventory must include the standard September 2025 introspection
objects and enums. Standard objects must use their specified field signatures,
including the `includeDeprecated` argument and its `false` default where
applicable.
Double-underscore names are reserved for standard introspection types.
Implicit introspection fields do not select an application operation.

`SupportsApiDocumentValidation` remains false for the operation resolver.
The opt-in server adapter advertises bounded GraphQL SDL and introspection
format validation, not compatibility. Byte, node, depth and work limits apply
to validation and selection. Cancellation propagates.

## Smithy operation selection

Standalone validation rejects extra members on service and resource binding
references and on resource identifier and property references. These
references may contain only `target`.
Standalone validation also checks `uniqueItems`, streaming placement, input
and output usage, structural exclusivity, and trait compatibility paths on
supplied shapes that no operation reaches.
It rejects resource properties that have no operation binding even if no
operation reaches the resource.
The caller's `MaxDepth` limits both shape-reference traversal and service
resource nesting, even when the JSON AST itself is shallow.
An optional service `version` must be a string. A `rename` map must map
absolute root shape IDs in the service closure to different local shape names
and cannot rename operations or resources. Renamed shapes cannot share a name
with any other shape in that closure, including the service itself, ignoring case. Unrenamed shapes may
share a name only when they are compatible simple types or lists of
compatible simple types with matching traits.

`Smithy/2.0` accepts a JSON AST with `application/json` or IDL text with
`text/plain` and UTF-8. The IDL reader accepts `$version: "2"` and
`$version: "2.0"` and uses the selected 2.0 profile when no version is declared.
It accepts namespaces, `use` aliases, service and resource declarations,
operation inputs, outputs, errors, and referenced data shapes, including
`enum` and `intEnum`. Inline inputs and outputs generate
specialized structures with the default or configured suffixes. The reader
supports common prelude traits including `http`, `error`, and `required`,
as well as custom traits defined in the supplied model. Local and imported
trait names resolve before prelude names.
It translates structured trait arguments and member defaults into the same
AST nodes that the JSON resolver checks. Consecutive `///` lines immediately
before a shape or member become its documentation trait, preserving their
line breaks and indentation. Unquoted shape IDs in node values resolve in
the declaring file's scope; unqualified IDs in metadata use `smithy.api`.
Text blocks remove incidental indentation and trailing spaces before decoding
escapes. Quoted strings and text blocks both support escaped line continuations.
It returns the checked operation as
a JSON AST shape, selected by its exact absolute shape ID.

Use `ResolveSmithyModel` to assemble shapes from explicitly supplied IDL and
JSON AST documents. The resolver binds local and imported shape names after
all supplied shapes are known. Equivalent definitions with the same exact ID
can merge traits, including repeated IDL shapes using the same resource
binding and elided members. Comparing explicit members against elided
members across repeated definitions is not supported. Case-only collisions
and conflicting definitions are rejected. The result identifies the
operation's source URI when unambiguous. Model
metadata arrays concatenate within an IDL file and across model documents;
other repeated metadata values must match. A JSON AST source can contribute
metadata without declaring `shapes`; a supplied `shapes` member must be an
object. The resolver does not retrieve files from shape IDs or infer a
deployment address or protocol. Missing
required shapes report `Indeterminate`. IDL `apply` statements and JSON AST
`apply` entries can attach supported traits to exact shapes and members,
in a single document or through `ResolveSmithyModel`. Repeated `auth`, `enum`,
`examples`, `references`, `suppress`, `tags`, and explicitly declared list traits concatenate
within IDL annotation blocks and across model overlays after names resolve to
exact trait IDs. The source that marks a repeated list definition as a trait
can appear before or after the sources that use it. An omitted IDL list trait value is an empty array, not an
empty object. The resolver validates the merged values. Repeated values of a
declared non-list trait must match, even if the value is a JSON array, as
with a `document` trait. Resource `references` check declared target kinds
and identifier mappings when the Resource is supplied. External Resource
and Service IDs are allowed as design-time references; no lookup is attempted.
`resourceIdentifier` requires a required string structure member. Its value
must name an identifier on the supplied Resource bound to the operation, and
the member must target the same string shape as that identifier.
An explicit binding can overlap an implicit same-name binding, but two
members cannot explicitly bind the same identifier.
The `property` trait on a top-level input or output member must name a
property on the supplied Resource bound to the operation. The member
and property must target the same shape.
Resource properties require named data shape references. On selected
instance operations, an implicit same-name property binding must also
target the exact declared shape. `notProperty` exempts an operation member
from implicit property binding, including when a custom annotation carries
the trait.
When a selected instance operation's Resource declares a property map,
an input or output member must bind a declared property or identifier
unless it is exempt. Members of an explicit nested property root must
match by name in a nested instance structure. An explicitly selected collection
element can rename a property with `property`, rename a required identifier with
`resourceIdentifier`, or opt out of property binding with `notProperty` or a
trait that carries it. Within one input or output, renamed and same-name
bindings must not claim the same property more than once. Element identifiers
do not replace the required top-level input bindings for a parent Resource.
For a `list` lifecycle output with no explicit `nestedProperties` marker,
the resolver infers the element only if exactly one member targets a list
of structures. It ignores unrelated element members and reports property
binding conflicts in the selected result's `Warnings` without rejecting the
operation. Other collection operations require an explicit marker.
For a Resource bound to the selected operation directly or by a lifecycle
association, the resolver also checks
that each declared property has a binding across its supplied operations.
It counts properties actually located by a lifecycle association, except when
the association repeats the Resource's own lifecycle binding of the same kind.
It does not report unused properties when a relevant shape is unavailable.
Lifecycle association declarations on the selected operation
check Resource identity and declared member names. Explicit locators resolve
against the trait's input or output side and must match the declared member's
base shape. They support field access, list wildcard and flatten projections,
and the current node. Inferred locators must select a nested structure or
a projection of structures. The resolver checks names, aliases, exemptions,
and matching base shapes; explicit locators override inference for the same
Resource member.
Explicit composite identifier locators must use the same ordered list shapes
when they produce multiple values. Scalar locators can supply a shared value
for every projected element.
`nestedProperties` selects one explicit property root per operation input
or output: a structure for an instance operation, or a list of structures
for a collection operation. When present, same-name property bindings
are checked in that structure rather than in adjacent top-level members.
A supplied child Resource must declare every parent identifier with the
same name and target shape. The resolver does not fetch absent children.
Resource identifiers must have valid names and absolute target IDs. A
supplied identifier target must be a string shape.
A Resource property cannot reuse an identifier name, even with different casing.
A selected instance operation must bind every identifier on its supplied
Resource to a required input member with the same target shape. Explicit
bindings take precedence over implicit same-name bindings.
A selected collection operation (`list`, `create`, or `collectionOperations`)
must omit at least one identifier of its Resource while binding every
identifier declared by a supplied parent Resource.
For supplied lifecycle operations, `read` and `list` require `readonly`;
`put` and `delete` require `idempotent`. Write lifecycle operations cannot
declare `readonly`. The `noReplace` annotation requires a Resource with a
`put` operation. These declaration checks also cover unselected operations.
Explicit `paginated` settings on an operation check input member names,
nested output paths, and token, page-size, and item target shapes. The input
token cannot be required. For an operation bound directly or through nested
Resources, the validator checks the effective settings in each owning
Service. Operation settings override Service defaults, and both tokens
must be configured. Selection retains the authored operation trait.
Within each supplied Service closure, nested Resources and operations
cannot have multiple binding owners. Different Services may bind
the same operation independently.
Service binding lists require distinct absolute IDs, and supplied targets
must have the declared operation or Resource kind. This check does not
acquire absent targets.
Resource containment cannot form a cycle or bind a child more than once
within one Resource closure, even when no Service is supplied.
The assembler
flattens mixins across IDL and AST definitions. Operation mixins contribute
errors and traits and can specify only `Unit` as input or output. Service
mixins merge references and renames without changing operation selector IDs.
Resource mixins contribute traits only. The assembler rejects cycles and
conflicting member targets. The nesting limit counts the whole mixin and
resource binding chain, including previously flattened shapes. `localTraits`
accepts absolute shape IDs. An overlay on an inherited member overrides that
copy's traits before descendants inherit it. IDL structures, including inline
operation structures, can bind a resource with `for` and use `$member` to
reuse exact resource identifiers, properties, or mixin member targets. This
does not validate the full service and resource model.

## Thrift operation selection

Use `#services/Child/operations/Get` to select an exact, case-sensitive method
from an entry-file service or its `extends` chain. Target-language
namespaces are not part of the service name. Thrift language keywords cannot
name services, methods, constants, types, enum members or annotations, or stand
alone as namespace targets, namespace names or base service references.
Fields can use keywords such as `oneway` and `required`, but not `true`,
`false`, `cpp_type`, or the XSD annotation keywords. Qualified names cannot contain
empty segments. The result retains the declaring
service and document URI, source declaration, `oneway` flag, and declared
exception fields. The deprecated `async` spelling has the same semantics as
`oneway` and is preserved in the source declaration. Parameters retain source
order, native type names, explicit IDs and requiredness, and authored default
literals. The resolver does not
assign omitted IDs or apply defaults. Parameters and exception fields preserve
the native `&` field reference marker separately from the declared type name.
The [Thrift IDL reference](https://thrift.apache.org/docs/idl) allows a
`cpp_type` hint on `set` before `<`. The validator accepts that spelling, but
the [0.25.0 compiler grammar](https://github.com/apache/thrift/blob/v0.25.0/compiler/cpp/src/thrift/thrifty.yy)
does not. This does not establish compiler portability.
Duplicate method names in any inheritance chain, missing bases, and inheritance
cycles report `Invalid`, even in services not named by the locator. The resolver
reads UTF-8 includes with portable relative
`.thrift` paths only through the supplied dependency callback and resolves
nested paths against the including document. An included-only service is not
selectable from an entry document; use the included document's own API Resource.
The include depth limit applies to every path, even when a shorter path already
loaded the same documents. The validator does not request documents beyond that
limit.
`ResolveWithContentTypesAsync` accepts Thrift dependencies declared as
`text/plain` with a supported encoding. A caller-supplied effective retrieval
URI sets the base for nested includes and identifies inherited declarations.
Routes to the same effective document share its parsed representation only
when the bytes and character encoding agree. Cycles and conflicting routes
are rejected. URI-based lookup does not perform redirects or search native
include directories. With `ResolveThriftSourceAsync` or
`DocumentValidationOptions.ResolveThriftInclude`, the caller receives the
containing document's effective URI and the exact authored path. The caller
can apply the compiler's containing-directory-first search and configured
include directories. It must return an absolute effective URI for each
resolved include; that URI controls nested search, cycle detection, and
declaring-document metadata. The include-search selector reports a denial
without including the resolver's exception text. This mode accepts slash-separated native paths,
including absolute paths and directories with spaces. For a `file:` result,
the effective filename determines the include qualifier, including a renamed
symlink target. Other results use the authored filename. In both cases the
last extension is removed. Backslash paths remain outside this profile.
The resolver checks `typedef` targets and cycles, including aliases used in
`throws`, while preserving the original type names in the result.
The nesting limit counts the full service inheritance and alias chains,
including aliases already validated in another chain.
It rejects exception types used directly as record members, method parameters,
or method returns, including through `typedef` aliases.
It checks literal kinds in constant declarations and field defaults, including
list and set elements, map keys and values, and literal record fields. Integers
must fit the signed width of the resolved type, even inside containers or
when supplied by a named constant. Decimal floating-point literals must
convert to finite doubles. A `uuid` constant or default must contain a
hyphenated hexadecimal UUID, with or without enclosing braces. Named constants resolve in the file
that supplied the value rather than the file that supplied its type. Missing
or cyclic references and invalid enum values report `Invalid`. Enum values
use signed 32-bit integers; an implicit value increments the preceding value
and cannot overflow. The resolver also accepts the compiler's `false` and
`true` spellings for `0` and `1` in explicit enum values and field IDs.
It preserves the authored declaration and checks field IDs for numeric
duplicates. It accepts decimal
integers and signed `0x` hexadecimal literals for constants, field IDs, and
enum values. The resolver
requires union literals to initialize exactly one declared member and allows
at most one field default per union declaration. It does not validate
generator settings.
Unsupported IDL features report `Unsupported`. This is not complete IDL validation.
`BuiltInDocumentValidator.ThriftGrammarRevision` identifies the reference
grammar from the [Apache Thrift 0.25.0 release](https://github.com/apache/thrift/releases/tag/v0.25.0).
The standalone validator uses the same checks without an operation selector.
This does not enable or advertise server-side API document validation.

## WSDL 1.1 operation selection

Standalone validation also checks native HTTP bindings: the method token, the
relative operation location, the HTTP(S) port address, and whether the input
declares competing URL encodings. It does not expand replacement templates or
contact service endpoints. These checks do not change abstract operation selection.
MIME content and XML declarations, including alternatives inside multipart
bindings, must identify parts of the bound abstract message. An omitted part
is allowed only for a single-part message; content types can use wildcards.
SOAP 1.1 body declarations inside MIME parts use the same body checks as
direct SOAP bodies.

Standalone validation compiles dependency-free schema sets and fully acquired
graphs with includes, imports, and XSD 1.0 `redefine` declarations. A chameleon include adopts the including
schema's namespace; the same acquired schema can be included in multiple
namespaces. A locationless import can participate when exactly one supplied
schema matches its namespace, including when all message-part targets are
already supplied and no acquisition is needed. Graphs with unresolved links or XSD 1.1
`override` receive message-part target checks instead.
An explicit schema location can reuse a schema already acquired through a WSDL
import, by its requested or effective URI, without another resolver call.
An effective document URI cannot also be an alias for a different document.
If a complete graph supplies a namespace but has no matching declaration in
it, validation rejects the message part. An unresolved link can leave the
result `Indeterminate`.

`ApiOperationDocumentResolver` selects abstract operations from `WSDL/1.1`
XML Documents with `application/xml` or `text/xml` media types. The locator
uses the expanded port type name, independent of XML prefix spelling:
`#interfaces/%7Burn:users%7DPort/operations/Read`. Operation names remain exact
local names; selection does not choose a service address or protocol binding.

A name-only locator reports `Ambiguous` for overloaded operations. The
`input/<name>/output/<name>` suffix selects both effective message names,
including the defaults in
[WSDL 1.1 section 2.4.5](https://www.w3.org/TR/2001/NOTE-wsdl-20010315).
Use `!` for an absent input or output. Names use XML NMTOKEN syntax, so a
colon or leading digit is not rejected by an invented NCName restriction.
Effective input and output names must be unique within each port type,
including collisions introduced by defaults or between different operations.

`WsdlOperation` retains the native operation XML with its in-scope namespaces,
expanded message and fault QNames, effective names and transmission pattern.
One-way, notification, request-response and solicit-response remain distinct.
No JSON operation or JSON Pointer is fabricated. Malformed XML, DTDs,
wrong WSDL roots, missing message references, duplicate port types and
indistinguishable overloads fail before selection.

WSDL 1.1 imports use only the explicit caller dependency resolver.
Each `location` resolves against its containing Document URI and inherited
`xml:base` values. Rooted and network-path references retain the authored
authority; they are not converted to local file paths. Shared imported Documents
are parsed once, while every import declaration must agree with the acquired
target namespace. An operation selected from an imported WSDL retains that
Document's URI. No callback means an unresolved dependency, not implicit network
access or a successful partial selection. For both WSDL versions, accepted
locations that retain a scoped IPv6 authority preserve its zone identifier and
user information. Different zones, or an absent zone, identify different
Documents, including schema-fragment containers. These cases have not yet been
validated on the target runtimes and platforms.

Imported XML Schema Documents are acquired, parsed with DTD processing prohibited,
and checked for the declared target namespace. Their definitions remain schema
data; this selector does not compile schemas, validate message parts or follow
schema imports/includes. Required WSDL extensions and other imported document
kinds report `Unsupported`. Unavailable, denied, malformed or cyclic imports
prevent selection even when the entry Document contains a matching operation.
The callback owns authorization, redirects, bounded I/O and credential policy.
Its bytes are associated with the requested import URI; the callback contract
does not return a distinct post-redirect origin.

`SupportsCallerProvidedWsdlImports` is true; `SupportsApiDocumentValidation`
remains false. Embedded schema validity and complete binding/service
validation remain unsupported. All acquired Documents share byte, node, depth,
work, dependency-count and deadline limits; cancellation propagates without
dispatching later dependencies.

The HTTP workflow acquires an older exact API Version after its default changes
and selects the retained WSDL operation through an explicitly authorized relative
message import after source and host disposal.
It preserves entry bytes and native operation meaning without asserting that
registration or selection establishes full document validity.

## WSDL 2.0 operation selection

`WSDL/2.0` XML selection uses expanded QNames for both interface and operation,
for example `#interfaces/%7Burn:api%7DPort/operations/%7Burn:api%7DRead`.
The WSDL 1.1 input/output overload suffix is not accepted. An inherited operation
retains its declaring interface and namespace; a derived interface does not
rename it. Diamond inheritance reaches the same component once. Distinct
declaring interfaces are different parent components, so operations with the
same QName conflict even when their XML declarations look alike.

WSDL 2.0 accepts `application/wsdl+xml`, `application/xml` and `text/xml`.
For both WSDL versions, an entry Document's byte-order mark overrides the MIME
charset, which overrides its XML encoding declaration. An unavailable MIME
charset reports `Unsupported` unless a byte-order mark identifies the encoding.
An entry Document whose XML declaration names an unavailable encoding reports
`Unsupported` when neither a byte-order mark nor a MIME charset overrides it.
Without either, UTF-16 and UCS-4 byte signatures identify the byte order. A
conflicting declaration reports `Invalid`, and an EBCDIC XML signature reports
`Unsupported`.
XML 1.0 and RFC 7303 require a byte-order mark for generic UTF-16, so successful
selection of an unmarked generic UTF-16 Document does not establish producer
conformance.
Ambiguous charsets report `Unsupported`. Invalid encoded bytes report `Invalid`.
An encoding declaration whose name violates the
[XML 1.0 encoding-name grammar](https://www.w3.org/TR/2008/REC-xml-20081126/#NT-EncName)
reports `Invalid`, even when a byte-order mark or MIME charset determines the
byte encoding.
The dependency callback returns bytes without media types, so each import or
include uses its own XML encoding information rather than the entry Document's
charset. When decoding reaches an unmarked XML declaration that names an
unavailable encoding, the dependency reports `Unsupported`. When its bytes
decode successfully, a byte-order-marked dependency reports `Unsupported` if
the XML reader rejects a syntactically valid but unavailable encoding
declaration. An EBCDIC signature reports `Unsupported`. Other malformed XML
and invalid encoded bytes report `Invalid`.

String-inlined XML Documents use the same decoding precedence. If their bytes
cannot be decoded, the inline representation uses base64 of the original bytes.
Read responses use base64 for a JSON Document whose value is `null`, with
or without surrounding whitespace. This preserves its bytes on replay. A
null Document field in a metadata write requests an empty Document. The JSON
string `"null"` can still be inlined as a string.
An inline string write uses the MIME charset. Without one, it uses the XML
declaration's encoding, or UTF-8 when neither is present. An unavailable
encoding or an unrepresentable character rejects the write. Raw Document reads retain the
original bytes. A malformed XML declaration does not prevent storing a generic
text Document, but WSDL operation selection still requires well-formed XML.

`Wsdl20Operation` owns the native operation XML, declaring interface, expanded
operation name, message-exchange-pattern IRI and effective style set. Omitted
patterns retain WSDL's `in-out` default. Omitted styles use the declaring
interface's `styleDefault`, not a derived interface's defaults; an explicitly
empty style overrides that default. Selection does not choose a binding or
endpoint, invoke a service or translate the operation into JSON.

This policy checks the three message-exchange patterns in
[WSDL 2.0 Adjuncts](https://www.w3.org/TR/2007/REC-wsdl20-adjuncts-20070626/)
and the five patterns in the
[additional-MEP Note](https://www.w3.org/TR/2007/NOTE-wsdl20-additional-meps-20070626/)
with `#any`, `#none` or resolved XSD element content. The Note is non-normative; support for
its named patterns is part of this implementation's declared policy.
Placeholder labels and directions retain
their native meaning; XML child order does not substitute for those labels.
Only interface faults and operation input/output declarations activate schema
references. Lookalike markup in documentation or optional extension content
does not. Malformed content QNames are rejected before schema imports or
includes are requested.
Invalid names, duplicate or missing interfaces, inheritance cycles, conflicting
operations and malformed placeholders fail before returning a match.
For message and fault `element` attributes, `#other` (including an omitted
attribute) identifies an unsupported type system. Other `#` tokens besides
`#any` and `#none` are invalid XML representations.
Pointers containing only unimplemented schemes, other type systems, custom patterns and required extensions report
`Unsupported`, never a successful unchecked selection.
For both WSDL versions, extension markers apply to foreign elements attached
to WSDL declarations, not to markup inside documentation or an optional
extension's payload.

Fault references resolve against the operation's declaring interface and its
extended interfaces, not every interface visible from the selected derived
interface. `Faults` retains each fault's expanded name, declaring interface,
owned declaration XML, native content model, direction and effective
message label. Diamond paths retain the same fault component; different
declaring parents with the same fault QName conflict.

The native propagation rule determines each fault's applicable placeholder.
`in-only` and `out-only` prohibit faults. Replacement faults use the direction
of the second message; triggering faults use the opposite direction from the
associated message. Omitted labels use the single applicable placeholder.
Explicit labels must match that placeholder, and each fault-name/label pair
must be unique within an operation. Malformed names, unavailable fault
components and invalid directions or labels prevent partial selection.
XML name, QName, label and IRI attributes use their native whitespace
facets without normalizing the resulting namespace or pattern identity.

WSDL 2.0 selection shares the hardened XML reader and finite byte, node, depth,
work and deadline limits. Inheritance is bounded separately at 64 edges,
including cached chains; declaration order cannot bypass that limit.
WSDL 2.0 imports and includes use the explicit caller dependency callback.
Includes require matching target namespaces; imports require foreign target
namespaces. Location hints resolve against each containing Document and
inherited `xml:base`. Shared and circular includes reuse the same parsed
Document without duplicating its declarations, as required by
[WSDL 2.0 sections 4.1 and 4.2](https://www.w3.org/TR/2007/REC-wsdl20-20070626/#includes).
Foreign QNames require an import in the Document that authors the reference;
an included Document's import does not grant that permission to its includer.
Documents importing the same namespace share its acquired components.

An import without a location uses already acquired namespace components or
asks the callback for that namespace URI. Such a catalog lookup does not
establish a retrieval origin; relative dependencies still need an explicit base.
Unavailable import hints do not invalidate an otherwise resolved operation.
If missing namespace information prevents resolving an authored component,
selection reports `Indeterminate`, not an invented missing-component result.
Includes still require their Documents. Denied dependencies,
namespace contradictions, malformed XML and exhausted aggregate budgets prevent
partial selection. The callback owns redirect and credential policy, and its
bytes remain associated with the requested location rather than an inferred
post-redirect URI. Selected operations retain their declaring Document's origin.

Message and fault element QNames resolve to named global elements in inline
or explicitly imported XSD 1.0 schemas. WSDL includes expose their schemas;
WSDL imports do not expose the imported Document's schemas to the importer.
Direct `types/xs:import` declarations expose the imported namespace. An inline
schema's `xs:import` supplies compiler dependencies without making foreign
elements referenceable by the containing WSDL. Multiple visible schemas can
share a namespace, but cannot duplicate global elements or global types.
Element and type names occupy separate symbol spaces, so a type cannot satisfy
a message's element reference, even when it has the same QName.

`SchemaElements` retains each referenced global element's expanded name,
declaration XML, declaring schema origin and complete acquired schema context.
`SchemaDocumentUris` records each context Document's origin in the same order as
`SchemaDocuments`; a namespace catalog lookup retains a null origin rather than
treating the namespace as a retrieval location.
Fault references expose their element through `SchemaElement`; `#any` and
`#none` have no schema element. The shared bounded XSD compiler checks the
explicitly linked schema graph before selection, with its network resolver
disabled. Input bytes and nodes already charged
by WSDL acquisition are not charged again; copying, reparsing and compilation
still consume cumulative work. Schema imports/includes use the same caller
callback, distinct-acquisition limit and aggregate budgets as WSDL dependencies.
Locations use the containing schema's origin and inherited `xml:base`. Shared
and circular dependencies are acquired once; cached chains cannot bypass the
64-edge depth limit. Includes expose declarations, including native chameleon
adoption of a no-namespace schema into each containing namespace, without
rewriting the retained schema. Imports require their declared namespace;
direct WSDL imports cannot import a no-namespace schema.

Locationless schema imports use resolved namespace Documents, including all
matching inline Documents needed by the compiler, or ask the callback for the
namespace URI. Declared location hints are acquired before their dependency
graphs; unavailable import hints can use resolved namespace Documents or an
explicit catalog, while includes still require their location's Document.
Missing schema information reports `Indeterminate`; denied
dependencies, malformed XML and namespace contradictions prevent partial
selection. XSD constructs outside the bounded compiler
policy report `Unsupported`. These checks do not establish full schema or WSDL
validation.

Schema locations can select an embedded schema with an XML ID shorthand
fragment, such as `other.wsdl#payload`, or the W3C
[`element()` scheme](https://www.w3.org/TR/2003/REC-xptr-element-20030325/).
An ID matches an XSD `id` or
`xml:id` and must identify one schema element; duplicate IDs and targets of
the wrong kind prevent selection. Fragment decoding does not change the
schema's namespace identity. The callback receives only the fragment-free
retrieval URI. Multiple fragments and whole-schema references reuse one
captured Document and share the distinct-acquisition count.

A fragment-only location uses the containing Document's effective XML base;
it does not necessarily identify the authored Document when `xml:base` changes
that base. Without an origin or XML base, a fragment-only reference can select
the authored Document's own inline schema without acquisition. Retained schema
context includes inherited XML bases when known. An external XML container
supplies only the selected schema, not its WSDL interfaces. Missing Documents
or selected elements report `Indeterminate`.

`element(payload)` selects an ID; `element(payload/2)` selects its second
element child, and `element(/1/2)` selects the root's second element child.
Text, comments and processing instructions do not count as children.
Following the
[XPointer Framework](https://www.w3.org/TR/2003/REC-xptr-framework-20030325/),
pointer parts are tried in authored order. Unknown schemes are skipped;
invalid `element()` data and missing targets permit the next part to run.
The first located element stops evaluation, even when it is not a schema.
An out-of-range ordinal never selects a nearby element. Percent decoding occurs
once before framework parsing; scheme data accepts balanced parentheses and
the `^^`, `^(` and `^)` escapes. Malformed framework syntax is invalid before
retrieval. If no supported part locates an element, selection is indeterminate;
empty fragments and pointers containing only unsupported schemes remain
unsupported. This policy does not evaluate XPath `xpointer()` expressions,
process DTD IDs or infer ID types from application schemas.

The actual HTTP workflow retains an older exact Version and selects its inherited
operation, fault and externally imported element declarations through explicit
relative WSDL and `element()` schema-fragment dependencies after default change and
source disposal.

## Compatibility

`IDocumentCompatibilityValidator.CheckAsync` accepts candidate bytes and
authoritative ancestors in **nearest-first** order. `backward` means the new
reader can read the previous writer; `forward` reverses that relationship;
`full` requires both. Transitive modes examine every supplied ancestor rather
than only the nearest one.

The built-in Avro policy implements reader/writer resolution, numeric
promotions, unions, named/field aliases, record defaults, enum symbol/default
resolution, fixed sizes and recursive types. Other format families currently
provide only validated document identity. A changed document returns
`Unsupported`. An identical document with a non-fragment JSON Schema reference,
an XSD dependency that names a document or uses `xml:base`, a Protobuf import,
or another resolved external dependency returns `Indeterminate` when an
ancestor is compared. The checker
does not retain each Version's dependency content or document base, so root
bytes alone cannot establish that the referenced contracts are unchanged.
Local JSON Pointers and fragment-only XSD dependencies without `xml:base`
remain eligible for identity comparison. With
no ancestor to compare, a valid first Version remains compatible. Hosts may
inject separately qualified policies.

The result distinguishes `Compatible`, `Incompatible`, `Unsupported` and
`Indeterminate`. Invalid schema input cannot be used to prove compatibility.
History and recursive work are bounded.

## Applying the core model policy

`DocumentValidationPolicy.EvaluateAsync` composes format, compatibility and
strictness settings. Invalid format or proven incompatibility always rejects
publication. Unsupported/indeterminate results are accepted only when the model
is non-strict, with explicit diagnostics and unchecked metadata.

`formatvalidated: false` and `compatibilityvalidated: false` mean **not checked**,
never "checked and failed". Rejected checks do not become false-success fields.
Absent format disables both checks; absent compatibility mode disables that
check. The host still owns authorization, entity lifecycle, correct ancestor
selection and atomic publication.

Managed tests run on both TFMs; the syntax/compatibility slice has also executed
as an actual Windows x64 native binary. All-platform and final package-consumer
qualification are not complete; see the [roadmap](roadmap.md#native-platforms-and-package-consumers).
