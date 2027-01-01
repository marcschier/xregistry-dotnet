# Consumer embedding and role-oriented migration

For a new application, start with
[Integrate xRegistry into ASP.NET Core](aspnetcore-integration.md). This
document focuses on deeper role boundaries and migration decisions.

This guide describes the current standalone interfaces and the executable,
package-reference-only consumer. It is not a drop-in binary compatibility
promise, an OPC UA migration layer, release qualification, or a claim of
complete xRegistry conformance.

## Roles, not old type substitutions

| Consumer role | Current standalone choice | Important distinction |
| --- | --- | --- |
| Endpoint/value/model/path/codec concerns | `XRegistry`: `RegistryJson`, `RegistryModel`, `RegistryId`, `RegistryPath`, `RegistryHeaderEncoding`, `RegistryHeaderMetadata`; `XRegistry.Models` for packaged model sources | A domain Endpoint Definition is not an HTTP route. IDs follow the standalone Core grammar; native identifiers require explicit mapping. |
| Media Endpoint definitions | `XRegistry.Models.EndpointDefinition.MaterializeMedia` and `RegistryDomainRules.ValidateMediaEndpointMetadata` | Validates the working-draft producer/consumer and protocol-option rules. Codec identifiers remain open and case-sensitive; the validator rejects recognized codecs assigned to the other media kind. Pinned canonical vectors exercise both paths and check the model's declared stream-format enums. A model-driven matrix checks all 30 directly declared protocol-option fields; signaling and description-reference checks retain their direction and HTTPS constraints. Materialization rechecks option constraints after Level-1 expansion. Protocols without a stream-format declaration do not acquire producer support. The draft defines no codec/format compatibility matrix. |
| WoT Version selection | `XRegistry.Models.WotVersionResolver.Resolve` and `SelectVersionId` | Applies the captured Resource's explicit profile, floors, pins and sticky defaults. SemVer retains prerelease policy; incremental selection requires an exact compatibility line and optional numeric floor. `SelectVersionId` does not assert byte provenance; `Resolve` requires the captured digest and origin. Neither method parses reference URIs or acquires documents. |
| WoT Registry acquisition | `XRegistry.Federation.WotRegistryResolver.ResolveAsync` | Resolves a parsed, nonlocal reference within one authorized source and Group Resource collection. Requires a captured WoT model with supported profile controls, rejects competing Resources, and returns exact bytes with their computed SHA-256 digest, effective line and Registry origin. |
| WoT containing-revision resolution | `XRegistry.Federation.WotRegistryResolver.ResolveLocalAsync` | Resolves a parsed local reference against an already acquired `WotResolvedDocument`. Uses its retained bytes and kind. SemVer floors check the authored version; incremental requirements check the captured revision number and line. It cannot select another Registry Version. |
| WoT JSON Pointer selection | `XRegistry.Federation.WotRegistryResolver.SelectFragmentAsync` | Applies an RFC 6901 URI-fragment pointer to the acquired document after Version or local-revision selection. Returns the selected JSON value with the containing document's full-byte digest and origin. |
| CloudEvents WoT source | `XRegistry.Models.WotCloudEventSourceQuery.ParseSource` and `EncodeSource` | Reads or writes the standardized parameters in an absolute or relative source URI-reference. The encoder keeps the path, any additional query parameters, and the fragment as authored. Use `Parse` and `Encode` for raw queries. These helpers do not select a TD or establish a resolved view. |
| CloudEvents WoT producer addressing | `XRegistry.Federation.WotRegistryResolver.PrepareCloudEventAddressAsync` | Supplies `source`, `subject` and a fragment-free `describedby` URL. The Descriptor identifies the resolved Thing Description and optional affordance. The helper does not publish the view or determine the event payload contract. |
| CloudEvents WoT structured JSON | `XRegistry.Federation.WotRegistryResolver.PrepareStructuredCloudEventAsync` | Prepares an `application/cloudevents+json` envelope with the checked address, a caller-assigned ID, and a versioned payload type. An optional `dataschema` must be an absolute URI. The helper does not fetch it or use it to assign the type. A null argument omits `data`; a JSON null document emits explicit null. |
| CloudEvents WoT payload-contract revisions | `XRegistry.Models.RegistryDomainRules.FingerprintDescriptorWotPayloadContract` and `AssignDescriptorWotEventType` | Hash a JSON declaration of the payload contract, then reuse a known type or assign the next revision. Declare the envelope and members, including their types, optionality, and meaning. Leave out event values and Thing Description Versions. Append new fingerprints atomically before sending. |
| CloudEvents WoT retained revisions | `XRegistry.Publication.Server.WotPayloadContractRevisionStore.AssignAsync` | Commits a new type revision before returning it, or returns the existing revision for the same declared contract. Reuse the same durable persistence for one publisher's namespace. Each type family can retain up to 2,048 revisions. If a commit outcome is unknown, repeat the same assignment to reconcile it before sending. |
| CloudEvents WoT resolved-view publication | `XRegistry.Server.RegistryEngine.PublishResolvedWotDescriptionAsync` | Use a dedicated resolved Resource and supply a fresh profile-valid `version.instance` for each changed view or closure. The same commit retains the Document, its WoT identity, media type, and format. Later writes cannot replace or remove the view, including through pruning. Bookkeeping edits remain available. Retain authored sources separately. |
| WoT captured closure change detection | `XRegistry.Federation.WotRegistryResolver.FingerprintCapturedDependencyGraph` and `XRegistry.Server.RegistryEngine.PublishResolvedWotDescriptionIfChangedAsync` | Fingerprint the captured inputs, then pass the digest and resolved view bytes to the server. It compares both against the last producer publication, not the current Core default. Identical inputs return the retained Version; a change publishes a new one. Retry a concurrency conflict with a fresh stream. The fingerprint does not establish that the graph includes every composition input. |
| WoT publication from a captured model | `XRegistry.Federation.WotRegistryResolver.PublishCapturedThingDescriptionAsync` | Derives and completes one Thing Description using the concrete Thing's absolute identifier, not the model's identifier. Pass whole-affordance pointers to omit declared optional affordances; leave those out of the completion data. The helper validates through the caller and publishes only when the view or closure changes. It supports the partial derivation subset and never fetches or rewrites source Documents. |

If you supply an authored SemVer `version.instance` when completing a Thing
Description, use a new value when the resolved view or captured closure changes.
The publisher rejects reuse of an existing Version ID, even if only the closure
changed. Existing event addresses still select the Version they name.
With an Incremental Registry, the publisher uses that Registry's numeric
revision allocator instead of assigning SemVer IDs.
The captured-model publisher checks write access before deriving and validating
the view. If access is withdrawn during validation, the Registry rejects publication.
Cancellation stops waiting for validation. A late validation result cannot
publish the view.
If the destination model changes during validation, the publisher reports a
concurrency conflict instead of writing or reusing a Version under the new model.
Before reusing a Version, the server verifies its stored bytes. If they differ,
it reports an integrity error without publishing a replacement.
| CloudEvents WoT subject selection | `XRegistry.Federation.WotRegistryResolver.AcquireCloudEventSubjectAsync` | Selects the exact `wotversion` or captured Core default in one authorized TD Resource collection, then applies the subject pointer to that Version's Document bytes. The selected Version must contain the published resolved TD view; this method does not compose authored sources or resolve live dependencies. Both operations share one finite read budget. |
| Structured CloudEvents input | `XRegistry.Federation.WotRegistryResolver.AcquireStructuredCloudEventSubjectAsync` | Checks the CloudEvent routing attributes and calls the authorized reader for `describedby` and the selected Thing Description. Neither `source` nor `subject` substitutes for the Descriptor. |
| Exact published Registry TD | `XRegistry.Federation.WotRegistryResolver.AcquirePublishedCloudEventSubjectAsync` | Supply an independently authorized published TD, its exact document URL and whole-object validators for the Descriptor and resolved TD. The method reads only the Descriptor, checks the selected URL, `version.instance`, optional `id`, forms and security, then applies the affordance selector to the original bytes. It never reconstructs the view or fetches live dependencies. |
| WoT incremental assignment calculation | `XRegistry.Models.WotIncrementalVersionAllocator.Assign` | Calculates a new integer revision from explicit durable high-water state. It does not publish, persist a counter, activate an incremental endpoint or implement compatibility-line selection. |
| WoT incremental publication | `XRegistry.Models.WotRegistryProfiles.Compile(WotVersionProfile.Incremental)` with `RegistryEngine` | Provisions a separate fixed-profile model. Publication commits the counter with Documents, metadata and Core state; revision bytes and compatibility lines cannot change. |
| Generic operation dispatch | `RegistryEngine.ExecuteAsync(RegistryOperation, RegistryOperationContext, CancellationToken)` in `XRegistry.Server` | The engine owns model, lifecycle, versions, validation and atomic change preparation. |
| HTTP client | `XRegistry.Client.XRegistryHttpClient` | One explicit HTTP operation, unchanged status/headers and bounded metadata/Document consumption. |
| HTTP serving | `XRegistry.AspNetCore.MapXRegistry` | Maps a concrete `RegistryEngine`; it does not start or secure a host. |
| Transactional persistence | Application-owned `IRegistryPersistence`, or `LocalRegistryPersistence` over `LocalFileStore` | Storage generations are not entity epochs or remote Registry revisions. |
| Schema-source validation | `XRegistry.Validation` | Supported schema formats and policies, not OPC UA NodeSets/sessions/projection. |
| API Registry and operation references | `XRegistry.Models` (`RegistryModelKind.Api`), `XRegistry.Validation` (`ApiOperationReference`, `ApiOperationDocumentResolver`) and `XRegistry.Federation` (`ApiRegistryDocumentAcquirer`) | The parser accepts operation, service, interface, GraphQL and JSON Pointer selectors. The resolver supports OpenAPI 3.0/3.1 and Swagger 2.0, OpenRPC 1.4, Avro Protocol and IDL 1.12.0, assembled Smithy 2 JSON AST, gRPC Proto3 source and binary descriptor sets, WSDL 1.1/2.0, and bounded GraphQL September 2025 SDL and introspection. It selects declared and inherited methods in a subset of Thrift 0.25.0 and retains their native parameter and exception metadata. See [validation profiles](validation.md) for selectors, dependency policies, and unsupported constructs. Operation selection does not establish full API document validation. |
| Federation read acquisition | `IFederationReadSource` / `HttpFederationReadSource` | A read-source seam, not a write dispatcher or immutable live snapshot. |
| OPC UA access and federation reads | `XRegistry.Bindings.OpcUa` | Uses OPC UA Client Stack 2.0.2 to discover endpoints, apply caller policy, open a Session, remap the portable root through `NamespaceArray` and verify Registry type and Core version. `OpcUaRegistryReadSource` maps Registry, Group, Resource, Meta, Version and collection views, and reads local FileType Documents or returns external-reference descriptors. `OpcUaRegistryWriter` updates Properties and calls Methods, including Resource Document replacement. Callers supply Group, Resource and ResourceVersions ObjectType mappings. Fake-Session tests cover reader, source and writer behavior. In-process server tests cover Session establishment, XREG-Events subscription management, writes, methods and document transfer. Two-server tests cover trusted external Resource and Version resolution. Core API views and NodeSet projection remain unimplemented. Optional typed native document methods and Session-bound native snapshots are also unimplemented. Endpoint security policy is caller-selected. Generic packages remain free of OPC UA types. |

Draft-07 schema validation now ignores `$ref` sibling keywords, including
`$id` and nested reference declarations. The referenced target still receives
schema checks; ignored siblings remain unchanged in captured Document bytes.
Modern dialects retain sibling validation. JSON Schema references decode
fragments once before choosing pointer or anchor resolution, so encoded anchor
names no longer enter the pointer path. Raw whitespace and backslashes fail
before acquisition, as do malformed percent escapes and invalid UTF-8 in
fragments. Callbacks receive fragment-free references. Generic authority
validation and platform-dependent resolution remain unverified.

Keywords absent from the selected JSON Schema dialect now remain annotation
content instead of being interpreted under another draft's rules. Draft-07
ignores later `$defs`, dependent/unevaluated and dynamic keywords; 2019-09
ignores `prefixItems`, `$dynamicRef` and `$dynamicAnchor`; 2020-12 ignores
`additionalItems`.
Their contents cannot be selected as declared schema positions and do not
register anchors or dispatch dependency callbacks. Whole-Document budgets
still apply, and recognized keywords retain their checks. Modern reserved
`definitions` and `dependencies` shapes remain checked. Recognized dynamic
reference semantics remain unsupported; this is not custom-vocabulary support.

Anchor names now follow the selected Core grammar. The 2019-09 dialect accepts
colons after an initial ASCII letter but rejects initial underscores; 2020-12
accepts initial underscores but rejects colons. Dynamic URI/anchor syntax is
checked before reporting unsupported evaluation. Reserved 2020-12
`$recursiveAnchor` values must be anchor strings, unlike the 2019-09 boolean
values. Applications must not interpret these syntax checks as dynamic resolution.

Supplied schemas are checked as ordinary schemas, so `$vocabulary` no longer
activates support requirements from authored declarations. Unknown vocabulary
URIs remain data; URI-name and boolean-value syntax checks still apply.
Modern nested `$vocabulary` declarations fail, as do `$schema` declarations
outside resource roots. Draft-07 forbids nested dialect declarations entirely.
The validator does not acquire custom meta-schemas, and an unrecognized
well-formed `$schema` still reports unsupported processing.

Modern root schema IDs must resolve to absolute URIs; originless relative IDs
now fail instead of becoming named canonical identities. Empty ID fragments
are removed for internal lookup, so a reference to the canonical ID reuses
captured bytes without a callback. Retrieval identity and canonical identity
remain aliases of one supplied Document; selection preserves authored bytes
and the caller's retrieval origin. Conflicting canonical IDs fail even when
one spelling ends with an empty fragment.

Nonfragment embedded schema IDs now establish resource-local reference bases,
anchors and pointer roots. Canonical pointers address the embedded root;
containing-Document pointers retain their structural path. Resource scopes
do not leak across siblings, and circular or repeated references reuse
captured resources. Different resources may use the same anchor name, but
duplicate names within one resource and conflicting IDs fail. Selection
preserves whole-Document bytes and owned dependency context; it does not
extract a standalone resource. Registration and scope lookup consume work,
while captured byte/node budgets remain shared. Same-dialect resource-root
declarations are supported; differing embedded dialects and dynamic evaluation
remain unsupported.

Draft-07 fragment-only IDs now register plain names within the containing
resource, without changing its pointer root or relative-reference base. Names
may contain colons after their initial ASCII letter. Duplicate names fail.
IDs combining another URI component with a nonempty fragment, and pointer
IDs, remain unsupported because draft-07 leaves their effect undefined.
Ignored `$id` siblings of draft-07 `$ref` do not register identifiers.

Legacy prepare/replay/incarnation/generation extensions are not standard
xRegistry HTTP. The in-process persistence/response preparation methods do not
imply proprietary wire endpoints.

Standalone XSD validation resolves caller-supplied dependencies with each
containing schema's retrieval URI and inherited XML base. Namespace catalogs
do not supply retrieval origins; named-reference lookup remains available when
no origin or XML base is supplied. Shared/circular schemas reuse acquired bytes,
and cached chains still undergo the complete graph-depth check. Standalone
location fragments now select captured schemas by XML ID or XPointer
`element()` parts, sharing the WSDL pointer rules. Callbacks receive fragment-free
Document references; multiple fragments share acquired bytes and pointers to the
same element share one schema object. Selected schemas retain inherited QName
namespaces and XML base. Containers remain subject to the complete byte, node
and nesting budgets, including unselected content, while compilation checks
only the selected declaration graph. Empty fragments and unsupported schemes
remain unchecked. See [the validation policy](validation.md).

The shared bounded XSD compiler accepts `xs:all` with native optional/required
element and group-placement checks. WSDL selection retains those declarations
as schema data. Finite minimum and maximum occurrences use overflow-safe XML
integer parsing and cumulative work reservations; values beyond the budget
remain unchecked rather than reaching unreserved compilation.

Union simple types use the native XSD compiler with ordered named, inline,
list and nested members. Missing or invalid member types fail compilation;
unsupported member constructs still report unsupported. Multiplicative member
reservations bound transitive expansion before compilation. Selection retains
the union XML without choosing a runtime value type or serializing values.

Choice content models retain native particles and ambiguity checks. Branch
counts, including nested choices, contribute to the bounded compiler's
structural reservation; compiler warnings remain unchecked results.
WSDL selection retains the choice XML within one global message element,
without choosing instance content or adding operation candidates.

Complex content supports native extension and restriction checks, including
caller-resolved imported bases. Base/local composition contributes a factor
of two per declaration to the cumulative structural reservation; long chains
can therefore remain unchecked. WSDL selection preserves base references and
complete schema context without flattening inherited particles. Unsupported
constructs within derived content still prevent compilation.

Named model-group and attribute-group references use native schema resolution.
Imported definitions require caller acquisition; QName text is not a retrieval
URL. Missing, cyclic or conflicting definitions fail compilation. Every
reference contributes a factor of two to the structural reservation, including
repeated uses, so valid large expansions can remain unchecked. WSDL retains
authored references and the complete schema context rather than flattening
group definitions into the selected element.

Identity-constraint declarations now compile through the native XSD 1.0
selector/field grammar and key-reference checks. Every XPath expression reserves
`(character count + 1)^2` work before dependency acquisition; exhausted budgets
leave the schema unchecked. Imported keys require caller acquisition, and
referenced QNames are not retrieval URLs. WSDL retains authored selectors,
ordered fields and key references. Schema compilation does not evaluate
instance uniqueness, required key values or referential integrity.

Schema redefinition now shares explicit caller acquisition and native XSD
derivation checks. Every `redefine` contributes a factor of two to the cumulative
structural reservation; long chains can remain unchecked. Missing originals,
wrong bases, repeated group self-references and namespace contradictions fail
compilation. Caller acquisition is required even for annotation-only
redefinitions. WSDL exposes original global elements and retains the replacement
and original schema context without flattening the effective type into the
selected declaration. This does not add instance validation.

Pattern declaration compilation now checks XSD grammar before native compilation
to reject .NET-only lookaround, backreferences and lazy quantifiers. Text,
finite repetition and nesting consume bounded work. WSDL retains separate
authored facets without matching application values. Schema graphs combining
patterns with any enumeration or element/attribute default or fixed value remain
unsupported, even when those declarations are unrelated. This prevents native
compilation from entering pattern matching without a qualified deadline.

For `Protobuf/2` and `Protobuf/3`, schema validation checks declaration names
in their containing scope. Fields, oneofs, nested types and enum values cannot
reuse a name in the same message; enum values share their enum's containing
scope. Package-level types, services and enum values are also checked across
caller-supplied imports. Collisions report `Invalid` with `protobuf.duplicate`,
regardless of declaration order. Names remain case-sensitive, and reuse in
different containing messages or packages is valid. Registering a service name
does not make it a message type.
Relative compound type names stop at the nearest declaration owning their
first component. If that owner lacks the requested nested type, lookup reports
`protobuf.type` rather than falling back to an outer declaration with the same
prefix. A leading dot still selects the outermost scope, and import visibility
remains required. This follows the publisher's
[inner-to-outer name-resolution rule](https://protobuf.dev/programming-guides/proto3/#packages-and-name-resolution).
Fields, oneofs and enum values can also own that first component; they cannot
provide a nested type or be bypassed by an outer relative declaration.
These checks do not depend on declaration order.
Package prefixes from supplied documents participate in the same lookup. A
nearer package with no requested child prevents outer fallback, including when
only a deeper package prefix was declared. A complete match still requires a
visible type; package registration does not expose private imported types.
Package prefixes cannot reuse a declaration's qualified name, and declarations
cannot reuse an existing package prefix. Either import order reports
`protobuf.duplicate`. Multiple files can contribute distinct declarations to
the same package; package and declaration names remain case-sensitive.
The [Proto2](https://protobuf.dev/reference/protobuf/proto2-spec/#message-definition)
and [Proto3](https://protobuf.dev/reference/protobuf/proto3-spec/#message-definition)
specifications define the message-name rules; the publisher also explains
[enum-value scoping](https://protobuf.dev/programming-guides/style/#enum-value-prefixing).

Each Protobuf document can use its own types, directly imported types and types
forwarded through an unbroken chain of `import public` declarations. Loading a
private transitive dependency does not expose its types to the root, and sibling
imports do not grant each other visibility. An inaccessible field or RPC type
reports `Invalid` with `protobuf.type`, including during message selection.
Dependencies are still acquired only through the caller's resolver; URI-backed
selection applies visibility after resolving import document identities.
See the publisher's [import rules](https://protobuf.dev/programming-guides/proto3/#importing-definitions).
Type checks retain each file's syntax. A Proto3 field cannot directly use a
Proto2 enum, including through a public import; this reports `Invalid` with
`protobuf.enum_syntax`. A missing syntax declaration identifies Proto2.
Messages can cross either syntax boundary and retain their own enum fields.
These checks follow the publisher's
[cross-syntax rules](https://protobuf.dev/programming-guides/proto3/#using-proto2-message-types).
Adjacent quoted literals are concatenated for imports, reserved names and
supported string-valued options or defaults, as defined by the
[string-literal grammar](https://protobuf.dev/reference/protobuf/proto3-spec/#string-literals).
Path and duplicate-name checks use the combined value before acquisition.
The `syntax` discriminator still requires one literal; concatenation does not
add escape decoding or unsupported option policies.
Hexadecimal string escapes accept one or two digits after `\x` or `\X`;
following characters remain literal content. A missing first hexadecimal digit
still reports `protobuf.string`, and `\u`/`\U` retain their fixed four/eight-digit
checks. This lexical-width correction does not complete decoded string or bytes
semantics.
Character escapes `\a`, `\b`, `\f`, `\n`, `\r`, `\t` and `\v` now produce
their ASCII control characters rather than their escape letters. Escaped quotes
and backslashes retain their decoded values. Import acquisition receives the
decoded, concatenated path; `child\n.proto` does not resolve `childn.proto`.
The caller still owns acquisition policy, and backslashes remain invalid in
import paths. Raw line breaks/NUL and unknown escapes remain lexical errors.
Unicode escapes decode their four/eight hexadecimal digits to Unicode scalar
values, including supplementary characters, before concatenation, reserved-name
comparison and import-path validation. Surrogates and values above U+10FFFF
report `protobuf.string`; separate surrogate escapes cannot form a scalar pair.
Decoded values are not Unicode-normalized and remain string tokens, so escaped
text cannot satisfy Boolean or enum constants. The `syntax` discriminator still
requires literal `proto2` or `proto3` text without escapes. These rules use the
publisher's string-literal grammar and
[Unicode interpretation](https://protobuf.dev/reference/protobuf/textformat-spec/#string-literals).
Hexadecimal escapes consume one or two digits and octal escapes consume up to
three; following digits remain literal content. Each octal value must fit one
byte. Literal parts retain decoded bytes until concatenation, so a UTF-8 sequence
can span adjacent literals or combine hexadecimal and octal escapes. Imports,
reserved names, supported text options and string defaults require valid UTF-8;
bytes defaults permit arbitrary octets. Invalid text reports `protobuf.string`
without replacement characters or dependency acquisition. Decoded paths retain
the relative-path constraints. Parsing and concatenation consume the shared
work budget; this does not add runtime message serialization or gRPC selection.
Option and default checks distinguish quoted strings from native constants.
For example, `"true"` cannot satisfy a boolean option, and `"ZERO"` cannot
satisfy an enum default. This also applies when adjacent literals produce the
same text. Boolean options report `protobuf.option`; malformed defaults report
`protobuf.default`. String and bytes defaults retain their quoted representation.
Reserved-number ranges cannot overlap, including at a shared endpoint or across
separate statements. Duplicate singleton reservations also fail with
`protobuf.reserved`; adjacent nonoverlapping ranges remain valid. Checks retain
the distinct message-tag and signed enum-number bounds and charge each interval
comparison to the validation work budget. The publisher's
[descriptor schema](https://github.com/protocolbuffers/protobuf/blob/v33.0/src/google/protobuf/descriptor.proto)
defines these range constraints.
Supported file-only options, such as `java_package` and `optimize_for`, cannot
appear inside messages, oneofs, services or RPC methods. Misplacement reports
`Invalid` with `protobuf.option_scope`. The `deprecated` option remains valid
on its supported declarations but not on a oneof. Unknown and custom options
still report `Unsupported`; placement checks do not assign them a policy.
The same placement checks now apply to field and enum-value option lists.
Known field-only options, enum `allow_alias`, RPC `idempotency_level` and
generated message `map_entry` also report `protobuf.option_scope` on every
other declaration kind. A misplaced supported option therefore reports
`Invalid`, not an unsupported policy; unknown and custom options retain their
existing outcome.
File options `php_class_prefix` and `swift_prefix` accept quoted strings;
`java_string_check_utf8` and the deprecated, no-effect
`java_generate_equals_and_hash` option accept native booleans.
Message option `no_standard_descriptor_accessor` also accepts a native boolean.
These descriptor-defined hints retain scope and singular-assignment checks,
including in imported files. Validation does not generate language-specific
classes, remove accessors or change runtime wire-format UTF-8 checking.
Proto2 floating defaults accept leading-decimal forms such as `.5` and
`-.5e+2`, as specified by the
[floating-point grammar](https://protobuf.dev/reference/protobuf/proto2-spec/#floating-point-literals).
Malformed decimal neighbors remain invalid, and leading-decimal tokens cannot
satisfy field numbers, enum numbers, reservations or integer defaults.
Floating defaults also accept decimal, octal and hexadecimal integer literals
and the case-sensitive `inf` and `nan` constants with an optional unary sign.
Integer spellings retain their radix rules, so `09` is invalid while `09.0`
and `09e1` are decimal floating literals. Hexadecimal floating notation and
quoted numeric or special constants remain invalid. These distinctions follow
the publisher's integer, floating-point and constant grammars.
RPC method bodies accept empty semicolon statements before, after or between
supported options in both syntax profiles, as specified by the
[Proto2](https://protobuf.dev/reference/protobuf/proto2-spec/#service-definition)
and [Proto3](https://protobuf.dev/reference/protobuf/proto3-spec/#service-definition)
service grammars. This applies to unary and streaming declarations without
relaxing method-name, message-type or option-policy checks; each empty statement
consumes validation work.
Quoted strings cannot substitute for grammar keywords, field labels, signs or
separators. For example, `"optional"` is not a field label, and `"="` cannot
separate a field name from its number. Such documents report `Invalid`; real
custom-option syntax still reports `Unsupported`. Strings retain their value
semantics: `import "public" "other.proto";` acquires `publicother.proto` through
the caller's resolver rather than treating `"public"` as an import modifier.
The package applies to every declaration in its file, including declarations
before the `package` statement. Validation and message selection therefore use
the same fully qualified names regardless of that statement's position;
imported files determine their own package scope. Package names require a
full identifier without a leading dot, and duplicate package statements remain
invalid. These rules follow the
[Proto2](https://protobuf.dev/reference/protobuf/proto2-spec/#proto-file)
and [Proto3](https://protobuf.dev/reference/protobuf/proto3-spec/#proto-file)
file grammars and their package declarations. Package discovery consumes the
same finite work budget as declaration validation.
Setting `packed=true` requires a repeated numeric, boolean or enum field.
On other fields it reports `Invalid` with `protobuf.packed`. An explicit
`packed=false` does not enable packed encoding and is accepted, as in protoc
33.5.
The [publisher's option guidance](https://protobuf.dev/programming-guides/proto3/#options)
defines packed and unpacked encoding for repeated basic numeric fields.
Enabling `lazy` or `unverified_lazy` requires a resolved message-type field,
including map fields represented as messages. Scalar and enum fields report
`Invalid` with `protobuf.lazy` only when either option is `true`. Imported
message fields retain their normal type-visibility checks. The publisher's
descriptor schema defines these message-parsing hints. Each accepts a native
boolean and may appear once per field; the two options remain independent.
Validation does not implement lazy runtime parsing or change wire verification.
The `jstype` option accepts native `JS_NORMAL`, `JS_STRING` and `JS_NUMBER`
constants only on `int64`, `uint64`, `sint64`, `fixed64` and `sfixed64`
fields. Other types report `protobuf.jstype`; quoted, unknown or duplicate
values report `protobuf.option`. Repeated and oneof fields retain the same
type restriction. This checks the descriptor's declared JavaScript hint
without generating code or choosing the implementation-dependent `JS_NORMAL`
representation.

Supported singular declaration options can be assigned only once within their
containing file, message, enum, service or RPC method. Repeating the same value
or assigning a conflicting value reports `protobuf.option`, including repeated
enum `allow_alias` statements. Separate declarations and imported files retain
independent option sets; entering a nested declaration does not reset its parent.
The publisher's descriptor schema declares these options as singular fields.
Unknown and custom option policies remain unsupported.

Option names use the publisher's
[Proto2](https://protobuf.dev/reference/protobuf/proto2-spec/#option) and
[Proto3](https://protobuf.dev/reference/protobuf/proto3-spec/#option) grammar at
every declaration target, including fields and enum values. Unbraced names
cannot begin with a dot or contain empty or quoted segments; these report
`Invalid` with `protobuf.identifier`. Dotted names such as `unknown.member`
remain syntactically valid but report `Unsupported` when no policy is implemented.
A braced custom-option segment, including in `features.(custom.flag)`, reports
`Unsupported`; this does not add extension lookup or complete custom-option
validation.

Explicit `json_name` values cannot contain U+0000, as required by the publisher's
[ProtoJSON field-name rules](https://protobuf.dev/programming-guides/json/#field-names).
The check runs after escape decoding and adjacent-literal concatenation;
violations report `Invalid` with `protobuf.json_name`, including in imported
schemas. Other decoded characters and literal backslash spellings remain valid.
NUL remains permitted in string and bytes defaults and other string-valued
options. This does not implement ProtoJSON serialization or message parsing.
Decoded explicit `json_name` values must also be unique within their message,
including across ordinary fields, maps and separate oneofs. Collisions report
`protobuf.json_name`; exact case and independent message scopes remain
significant. This check does not yet compare explicit names against derived
lower-camel names or implement the legacy conflict option.

RPC method `idempotency_level` options accept the native `IDEMPOTENCY_UNKNOWN`,
`NO_SIDE_EFFECTS` and `IDEMPOTENT` constants defined in the publisher's descriptor
schema. Quoted, numeric, signed or unknown constants report `protobuf.option`;
placement on another declaration kind reports `protobuf.option_scope`.
Assignments remain singular within each method, while sibling methods and
imported files can declare independent values. Unary and streaming methods use
the same policy. This validates the declared hint without selecting HTTP verbs,
implementing transport behavior or adding gRPC operation selection.

The descriptor's `debug_redact` option accepts native `true` or `false` on
fields and enum values. Other declaration kinds report `protobuf.option_scope`;
non-boolean values and repeated assignments report `protobuf.option`.
Imported schemas retain the same checks. This validates the authored hint,
but does not redact runtime values or implement debug-output formatting.

Explicit message `map_entry` assignments report `Invalid` with
`protobuf.map_entry`, whether the value is `true` or `false`. The publisher's
descriptor schema prohibits setting this generated option in `.proto` files
and requires native `map<...>` syntax instead. Nested and imported messages
retain the same restriction; ordinary map declarations remain valid.
This does not generate synthetic map-entry descriptors.

Enum and enum-value options use the same explicit policy boundary as other
declarations. Unknown option names or actual custom-option syntax report
`Unsupported`, rather than treating an unimplemented option as malformed solely
because its value is not boolean. Supported enum `allow_alias` and `deprecated`
options and enum-value `deprecated` and `debug_redact` still require native
boolean constants.
Duplicate enum-value options report `Invalid` with `protobuf.option`; quoted
parentheses cannot stand in for custom-option syntax.
Editions, custom extensions and complete weak-import semantics remain unsupported.

`BuiltInDocumentValidator` accepts `gRPC/proto3` source under the same bounded
Proto3 declaration policy, with an additional requirement for at least one
service in the supplied root document. An imported service alone does not
satisfy that requirement; imported message types remain available according to
normal import visibility, including types declared in Proto2 dependencies.
The root must explicitly declare Proto3 syntax. Missing dependencies remain
`Indeterminate`, while unsupported constructs remain `Unsupported`.
This document-validation profile does not add binary descriptor validation or
a gRPC transport.
The opt-in `BuiltInRegistryResourceValidator` also advertises this profile.
Successful source checks produce `formatvalidated: true`; invalid source
rejects publication without adding a Version or event. Compatibility retains
an exact-byte identity policy for source without imports: changed source is
unchecked in non-strict mode and rejected in strict mode, even when only
whitespace changes. When an ancestor is compared, identical source with imports
is also unchecked because the adapter does not retain the imported content for
each Version. The format check can still succeed using the caller's resolver.

`ApiOperationDocumentResolver` accepts `gRPC/proto3` as UTF-8 `text/plain`.
Its service locator selects an RPC declared in the entry source by exact
package-qualified service and method name, without a leading dot on the service.
The resolver validates all supplied dependencies before selecting the method.
Dependency cycles produce `Indeterminate`; shared acyclic imports are fetched
only once.
`GrpcOperation` returns immutable method information: resolved request and response
message names and both streaming flags. `Operation` remains undefined and
`DocumentPath` remains null; no JSON operation or JSON Pointer is fabricated.
Relative imports require an absolute `documentUri`; only the caller's resolver
can retrieve dependencies. Imported services are not selectable through the
entry source's locator. Descriptor-set selection remains unsupported.
RPC request and response types resolve from their containing service scope.
A nearer RPC name owns the first component of a relative compound type name,
so a missing child cannot fall back to an outer declaration. A leading dot
selects an absolute type name; methods in another service do not affect lookup.
Import URI spellings are checked before URI normalization or retrieval, including
imports in dependency documents. Raw whitespace, controls and malformed percent
escapes report `Invalid` with `dependency.uri`; valid percent-encoded paths remain
available to the caller's authorization callback.

`ApiOperationDocumentResolver` matches supported format identifiers without
regard to case. Its capabilities list uses canonical spellings, while selectors
and operation names retain their specified case sensitivity. Acquired API Version
metadata keeps its authored format spelling.

For `GraphQL/September2025`, the document validator checks a bounded SDL subset
of schema, object, scalar, enum, input-object, interface and union definitions.
Input objects are accepted in arguments and nested input fields, but not as
output types. Interfaces and unions are output types. Union members must be
defined objects. Interface implementations are checked for inherited
interfaces, fields, argument types, output subtypes and field deprecation. The
resolver selects an exact query, mutation or subscription root field from
`text/plain` or `application/graphql` and returns its authored field definition,
including any description, alongside its declared types and argument order in
`GraphQlOperation`. Descriptions on supported definitions can use quoted or
block strings. Scalar, list and input-object defaults are checked against their
declared types. Cycles in input-object default expansion are rejected. Non-null
custom-scalar values remain unsupported. The validator accepts `@deprecated`
on fields, arguments, input fields and enum values. Non-null inputs require a
default before they can be deprecated. Input objects marked `@oneOf` require
nullable fields without defaults, and their object defaults must supply exactly
one non-null field. Subscription selections retain
`IsStreaming`. Declared text charsets use the runtime's strict decoder.
Unavailable or ambiguous charsets do not produce a selection.
For `GraphQLIntrospection/September2025`, the resolver selects an exact
root field from a UTF-8 `application/json` response. It checks the schema
inventory, including that every reported built-in scalar is referenced and
every referenced scalar is declared. Root type metadata, when supplied, must
describe the declared Object. It also checks type chains, interface
implementation lists, and OneOf and deprecation constraints before selection.
Standard introspection enum members and field arguments cannot be deprecated.
It shares the SDL validator's
checks for interface fields, input cycles, and default values. `FieldDefinition`
retains the original introspection field JSON. Full SDL and custom scalar
default coercion remain unsupported. See
[the GraphQL policy](validation.md#graphql-sdl-validation-and-operation-selection).

`ApiOperationReference.Parse` checks the URI-fragment syntax before decoding
UTF-8 and JSON Pointer escapes. It rejects raw characters outside that syntax,
malformed percent escapes and invalid UTF-8. For document-view references, it
separates the Registry pointer at the first literal colon before decoding it.
The pointer's `/apigroups/` prefix can itself be percent-encoded. Parsing does
not resolve or authorize the referenced Registry entity. A non-document-view
reference must start with an absolute URL or a Core Resource or Version XID;
the parser preserves that prefix without decoding it.
For an OpenAPI or Swagger operation without an `operationId`, use
`ApiOperationReference.FormatJsonPointerReference` with the API entity
reference and the decoded pointer tokens. It applies JSON Pointer escaping
before URI encoding and does not retrieve the API Document.
For a document-view reference, use `FormatDocumentViewJsonPointerReference`
with the included API Resource or Version path. It encodes colons in entity
identifiers, leaving the literal colon as the separator.
For an `operations/<name>` selector, use `FormatNamedOperationReference`
or `FormatDocumentViewNamedOperationReference`. Pass the original name,
not a pre-encoded fragment.
For a `services/<service>/operations/<operation>` selector, use
`FormatServiceOperationReference` or `FormatDocumentViewServiceOperationReference`.
For gRPC, pass the fully qualified service name without a leading dot when
the `.proto` file declares a package.
For WSDL, use `FormatInterfaceOperationReference` or
`FormatDocumentViewInterfaceOperationReference`. Pass expanded XML names
where the profile requires them. For a WSDL 1.1 overload, pass both input
and output names, using `!` for an absent input or output.
For GraphQL, use `FormatGraphQlFieldReference` or
`FormatDocumentViewGraphQlFieldReference` with `query`, `mutation`, or
`subscription` and the case-sensitive root field name.

`ApiRegistryDocumentAcquirer.AcquireDocumentViewAsync` takes the decoded
`RegistryEntityPointer` and a caller-authorized `CapturedRegistryReadSource`.
The pointer must identify an included API Resource or exact Version in that
capture. A Resource selects its recorded Core default, including one local
same-type alias. An exact Version does not fall back. The result retains the
associated Document, format, digest and source context for operation selection
with `ApiOperationDocumentResolver`. A missing target or Document reports
`not-found`. Document and navigation URLs are not followed. Pointer evaluation
and acquisition use the supplied read budget and cancellation token. This path
does not support live document-view sources or authorize API dependencies.
For Thrift, pass the captured Document origin to `ResolveWithContentTypesAsync`
and supply each authorized include's media type and effective retrieval URI.
Nested includes and inherited method provenance then use the effective URI,
not the original include request or the Registry Version path.

For source-owned bytes, acquisition requires any supplied Document base and
retrieval origin to be absolute. An invalid value rejects acquisition even
when the other value is valid. If no base was supplied, a retained absolute
origin can supply it.
Acquisition checks the selected Version's `contenttype`, if present, before
requesting the Document. The acquired Document's media type must be valid if
supplied, even when the selected Version metadata omits `contenttype`.
API acquisition checks the remaining object budget before requesting
metadata or Document bytes and again before calling an external resolver.
When an external descriptor supplies a size and digest, the declared size
must fit the remaining read budget before the resolver is called. Returned
bytes must fit the acquisition budget and match that size before the reader
checks the resolver's reported origin or computes the digest.

For a mutable source, `AcquireAsync` and `AcquireDefaultAsync` recheck the
selected Version's metadata after reading the Document, whether the bytes
come from the source or a caller-authorized resolver. Changed or unavailable
metadata reports `InconsistentSnapshot`. Default acquisition also rechecks
the Resource's default and any alias used to select it. If that metadata
disappears or the selection changes, the reader reports `InconsistentSnapshot`
without retrying or selecting another Version. Authorization denials remain
denials. These checks do not provide an atomic snapshot.

Set `FederationReadBudget.AcceptApiDocument` to apply consumer policy to
the acquired entry after integrity and selection checks. For example, check
each effective service URL against approved API destinations and each OAuth
URL against the approved identity provider. Return `false` for an untrusted
description (`PolicyDenied`). Apply the same rules to imported descriptions
and expanded server templates before use. Without a callback, acquisition
returns untrusted data. Registry credentials are not API credentials.
Neither acquisition nor operation selection authorizes a network call.

`ApiOperationDocumentResolver.Capabilities` advertises finite parser and retrieval
budgets: 1 MiB per document, 4 MiB total, 100,000 parsed JSON values or source
tokens, document nesting and reference-chain limits of 64, at most 32 external
documents, and a 30-second
operation deadline. Dependencies are acquired only through the caller's callback;
the callback owns authorization, redirects and credential policy. Returning null
reports an unavailable dependency; throwing `UnauthorizedAccessException`
reports `Denied`. A required dependency failure prevents selection even if an
earlier method matched. Caller cancellation propagates; deadline expiry reports
`Indeterminate`. Resolution never invokes an API.

For reproducible resolution, publish references to explicit dependency versions.
An API `versionid` identifies the entry Document. It does not freeze a document
hosted outside the Registry or its unversioned dependencies. The dependency
callback chooses the content returned for each reference.

`WSDL/1.1` selection accepts `application/xml` and `text/xml`.
The interface token uses `{namespace}local`, percent-encoded as URI-fragment
data, not an XML prefix. An overloaded local operation name requires both
effective input and output names; `!` identifies an absent input or output.
The returned `WsdlOperation` retains native XML, expanded message references
and its one-way, notification, request-response or solicit-response pattern.
DTD processing is prohibited. WSDL imports resolve against each containing
Document and inherited `xml:base` through the explicit dependency callback.
Unavailable or denied imports prevent selection, and shared dependencies are
acquired once. WSDL message parts must have distinct names within their
message and any supplied `element` or `type` must be a QName. Selection does
not resolve those QNames to schema declarations.
For a two-way operation, a supplied `parameterOrder` must name distinct parts
of its input or output message. The resolver preserves the authored order
without inferring an RPC return value or validating the binding signature.
See [the bounded WSDL policy](validation.md#wsdl-11-operation-selection).

`WSDL/2.0` selection uses expanded interface and operation QNames.
`Wsdl20Operation` retains the declaring interface, native operation XML,
message-exchange-pattern IRI, effective styles and resolved fault references. Interface inheritance does
not change an operation's declaring namespace; diamond paths to the same
component collapse without merging conflicting components.
Faults retain their declaring interfaces, owned XML, expanded names, native
content models, directions and effective message labels. A fault must be visible
from the operation's declaring interface; a sibling interface visible only from
the selected derived interface cannot supply it. Native propagation rules
reject forbidden directions and duplicate fault-name/label pairs.
The policy supports the published Adjuncts patterns and the named additional-MEP
Note patterns with `#any`, `#none` or resolved XSD element content.
Imports and includes use only the caller's dependency callback, with per-Document
URI and `xml:base` resolution. Circular includes reuse declarations; foreign
QNames require an import in their authored Document. Locationless imports use
acquired namespace components or a namespace-URI catalog lookup, which does not
invent a retrieval origin. Unavailable import hints do not block already resolved
components; unresolved component references and unavailable includes still
prevent selection. `SchemaElements` retains named global elements and their
complete acquired schema context; `SchemaDocumentUris` retains the matching
origins, and fault references expose their `SchemaElement`.
WSDL includes expose schemas, while WSDL imports do not. Direct `types/xs:import`
exposes its namespace; inline-schema imports supply compiler dependencies
without exposing foreign elements to WSDL references. Includes expose their
declarations, including native chameleon namespace adoption, without changing
the retained source XML. Types and local element declarations cannot substitute
for global elements. Caller-resolved schema imports/includes reuse acquired
schemas and share the WSDL budgets, distinct-acquisition count and 64-edge depth limit. Compilation uses explicit
schema links with network resolution disabled, without recharging acquired
bytes or nodes. Namespace catalogs retain unknown origins; missing dependencies
prevent partial selection. Schema locations can select an embedded schema by
XSD `id`, `xml:id` or the W3C `element()` scheme's ID and positive child
sequences. Absolute sequences start at the Document root with `/1`;
only element children count. Pointer parts use first-success evaluation,
skipping unknown schemes and nonmatching `element()` data. A located element
of the wrong kind is invalid and cannot fall through to a later schema.
Percent decoding precedes framework parsing and its circumflex escapes.
Malformed framework syntax is invalid before acquisition; no matching
supported part is indeterminate. The callback receives the fragment-free URI; multiple
fragments reuse captured bytes, and relative dependencies keep the selected
schema's containing origin and inherited XML base. Fragment-only references
without an origin or XML base use their authored Document. Missing IDs are
indeterminate; duplicate IDs and wrong-kind targets are invalid. Empty
fragments, XPath `xpointer()` expressions, other type systems,
custom patterns and unimplemented XSD constructs remain unsupported; see
[WSDL 2.0 selection](validation.md#wsdl-20-operation-selection).

OpenAPI, Swagger and OpenRPC dependency references reject raw whitespace and
control characters before base-URI lookup or acquisition. The document portion
checks generic authority syntax and rejects malformed percent escapes and
backslashes instead of letting `System.Uri` repair them.
Explicit `http` and `https` references also require an authority with a
nonempty host. A network-path reference inherits that requirement when its
containing-document base uses either scheme.
Fragments use RFC 3986 URI-fragment syntax and must decode once to valid JSON
Pointers before the resolver requests an external document.
Brackets, backslashes, additional `#` characters and non-ASCII characters
must be percent-encoded. After the document portion and whitespace checks pass,
dependency resolution reports `Invalid` with `dependency.pointer` for a
malformed fragment. Declaration validation can reject the reference earlier.
Valid network-path references such as `//other.example/shared.json` inherit the
referring document's scheme; absolute paths such as `/shared.json` retain its
origin. Both require a base URI and are never inferred to be filesystem URLs.
Without a base, either form reports `Indeterminate` with `dependency.base_uri`.
Percent-encoded paths and percent-encoded UTF-8 JSON Pointer fragments retain
their existing resolution behavior. After any required base is available, a
valid document reference that `System.Uri` cannot represent or resolve reports
`Indeterminate` with `dependency.unresolved` before acquisition. Fragment-only
references select from the containing document without constructing a platform
URI or acquiring another document. The callback receives the resolved,
fragment-free document URI, including user information and any IPv6 zone carried
through from the base. The caller owns acquisition policy. Syntax checks do not
authorize a scheme, origin or credentials.
Missing and denied dependency diagnostics omit the URI and the callback's
denial message.

For API metadata fields checked as URI references, explicit `http` and `https`
schemes require an authority with a nonempty host. A scheme-relative metadata
reference remains unresolved and uses generic URI-reference syntax. Admission
does not derive its scheme or fetch its target.

For OpenAPI JSON, the root `openapi` value must identify the selected `3.0` or
`3.1` feature set with a numeric patch component. Patch numbers are not bounded
to the releases known by this library. A nonempty hyphen suffix is accepted as
in the publisher's document schemas; this check does not impose SemVer rules
on `info.version`. Malformed root versions fail before dependency acquisition,
including when selection uses a JSON Pointer.
Present HTTP `info` declarations must be objects with string `title` and
`version` fields. Optional descriptions and Terms of Service are strings;
OpenAPI 3.1 also checks `summary`. Contact declarations are objects with string
`name`, `url` and `email` fields when present. Contact email must be a single
mailbox address, not a display name with an address. License declarations require a
string `name`, accept an optional string `url`, and in OpenAPI 3.1 accept a
string `identifier` mutually exclusive with `url`. The identifier must use
SPDX expression syntax; the check does not consult the SPDX license or
exception lists or resolve custom licenses. Info, Contact and License Objects
permit only fields defined by the selected version and lowercase `x-`
extensions. Contact and license addresses, and OpenAPI Terms of Service,
receive URI-reference syntax checks; Swagger Terms of Service may remain prose.
These checks precede selection and dependency acquisition. Empty titles and
other valid metadata, including non-SemVer versions and extension values, are
preserved as authored.
Metadata addresses are not fetched or copied into the selected operation, and
retrieved Path Item fragments do not become complete API documents subject to
root Info admission. This is declaration admission, not complete document
validation: required root `info` presence remains unverified.
OpenAPI and Swagger `paths` entries must start with `/`; `x-` entries are
specification extensions. Operation-ID selection ignores extension payloads,
including apparent operations or references inside them. Under `paths`, a JSON
Pointer must select an HTTP method beneath a slash-prefixed path, not extension data.
Root Path Items must be objects, including reference-only and empty items.
Malformed keys or item shapes fail before selection or dependency acquisition,
even when another operation matched or a pointer targets an unrelated valid
item. Paths extension values remain opaque. OpenAPI 3.1 applies the object
requirement to every root webhook, including `x-` names and documents without
`paths`; older formats leave the unknown `webhooks` field uninterpreted.
This preflight does not validate every Path Item field or retrieve dependencies
for pointer selection.
OpenAPI rejects templated paths with identical hierarchies that
differ only in placeholder names before named or pointer selection. Reversing
declaration order does not permit a partial result or dependency acquisition.
Literal path text remains case-sensitive, and concrete paths may coexist with
templates. Distinct ambiguous hierarchies such as `/{entity}/me` and
`/books/{id}` remain permitted; the resolver does not choose runtime URL
matching precedence. Swagger and OpenAPI require nonempty, balanced,
non-nested expressions in path keys. Literal parts must use URI path
characters and complete percent escapes; raw query and fragment delimiters
are not part of a path. Percent-encoded braces remain literal, and extension
keys and webhook names are not path templates. This does not establish
complete path-template or parameter-declaration validation.
Swagger 2.0 does not declare the same prohibition, so that format does not
inherit this OpenAPI rule.
HTTP method recognition also follows the selected format. OpenAPI 3.0 and 3.1
include `trace`; Swagger 2.0 does not. A Swagger `trace` field therefore cannot
create a named operation, introduce an operation-reference retrieval or become
a valid operation pointer, including when its containing Path Item is retrieved
through an authorized reference. This does not claim full validation of unknown
Path Item fields.
Swagger root and reached-operation `schemes`, `consumes` and `produces`
declarations must be arrays of strings. Scheme values are exactly `http`,
`https`, `ws` or `wss`. Empty operation arrays retain their override meaning;
selection does not copy root declarations into the selected Operation Object
or reorder or deduplicate authored arrays. Root checks precede selection and
retrieval; reached operations, including reference targets, retain the named
versus pointer boundaries below. OpenAPI does not inherit these Swagger fields.
Swagger `consumes` and `produces` entries also use the same bounded media-type
parser as Smithy declarations. Type and subtype names use the RFC 6838
character grammar and inclusive 127-character limits; parameters must parse
and have values. Unknown names, casing, vendor suffixes and quoted parameters
remain authored data. Wildcard ranges are not concrete MIME type declarations.
This does not check media-type registration, application support or full RFC
qualification.
Swagger root `host` and `basePath` declarations must be strings and cannot
contain unescaped template braces. A present `basePath` must start with `/`.
The `host` check accepts nonempty RFC 3986 registered names and bracketed IPv6
or IPvFuture literals, followed by an optional decimal port. It rejects
scheme/path separators, user information, query and fragment delimiters,
malformed percent escapes and unencoded non-ASCII characters. Port syntax does
not impose a transport-specific range: empty ports and values above 65,535
remain permitted. Base paths admit URI path characters and valid percent
escapes, without query or fragment components; encoded braces remain data.
These checks precede selection and dependency acquisition. Selection does not
construct an endpoint, normalize path segments or infer omitted deployment
fields. Operation-level fields and retrieved Path Item fragments do not inherit
these root-only checks, and OpenAPI does not inherit Swagger deployment fields.
Scoped IPv6 zone identifiers are outside this RFC 3986 grammar and are rejected.
DNS registration, percent-encoded UTF-8 semantics, deployment reachability and
complete RFC qualification remain unverified.
Named operation lookup checks uniqueness of every encountered `operationId`,
not only the requested name. Repeated unrelated IDs report `Invalid` rather
than returning an earlier match or `NotFound`; repeated requested IDs retain
the existing `Ambiguous` outcome. Names remain case-sensitive and IDs remain
optional. Repeated references create separate API occurrences even when their
document bytes are cached; unused component definitions remain inactive.
This applies across paths and, for OpenAPI, reachable callbacks and 3.1 webhooks.
JSON Pointer selection remains a direct selection, not a whole-operation-graph
validation pass.
HTTP operation metadata checks apply to every operation reached by named
lookup and to the selected operation and callback ancestors reached by a
pointer. Present `operationId`, `summary` and `description` values must be
strings; `deprecated` must be a boolean and `tags` an array of strings.
These fields remain optional, empty strings and tag arrays are permitted,
and tags need not be unique. A malformed unrelated operation prevents named
selection but does not invalidate a pointer to another operation. Extension
contents remain opaque. These checks do not establish complete Operation
Object validation.
Reached OpenAPI Path Items require string `summary` and `description` values
when present, and `$ref` must be a string URI reference. These are Path Item
fields, not version-dependent Reference Object siblings. Checks apply to named
traversal, retrieved Path Items, callback ancestors and the selected inline
pointer path. OpenAPI 3.1 webhooks follow the same rules; root reusable Path
Items receive metadata checks even when unused, without retrieving references.
Checked Path Items accept only fields defined by the selected format and
lowercase `x-` extensions. For example, Swagger does not define `summary`,
`description`, `servers`, or `trace` on a Path Item. Unrelated paths retain
pointer locality, and pointers still do not traverse Path Item references.
These checks do not define precedence for fields duplicated across a Path
Item reference.
OpenAPI Request Body Objects require a `content` map; an empty map remains
permitted. Optional `description` and `required` fields must be strings and
booleans, respectively. Other fields must be lowercase `x-` extensions.
Content entries receive the shared Media Type Object
and Example Object checks, including OpenAPI 3.1 boolean schemas. Reference
Objects require string URI references; OpenAPI 3.1 checks optional string
summary and description, while OpenAPI 3.0 ignores reference siblings.
Root reusable request bodies receive declaration checks even when unused.
Reached request bodies resolve references and nested example references using
containing-document bases, shared acquisition caches and bounded reference
chains. Dependency failures, malformed targets, cycles and depth exhaustion
prevent partial selection; unused reusable references remain inactive.
OpenAPI 3.0 request bodies are interpreted for POST, PUT and PATCH. Bodies on
GET, HEAD, DELETE, OPTIONS and TRACE are ignored without retrieval, including
through referenced operations and callback ancestors. OpenAPI 3.1 permits
request bodies on every supported method. Swagger rejects `requestBody` as
an undeclared operation field; `x-requestBody` remains opaque. Selection
preserves authored declarations without injecting defaults or replacing
references. These checks do not evaluate body schemas or send requests.
Request-body encoding entries receive Encoding Object checks only for
multipart and `application/x-www-form-urlencoded` media. These objects
accept only declared fields and lowercase `x-` extensions. Active `contentType`
values require comma-separated media types or ranges; quoted parameter commas
remain inside their media type. Serialization fields use query styles and
boolean flags. OpenAPI 3.0 interprets those fields only for URL-encoded bodies;
OpenAPI 3.1 also interprets them for `multipart/form-data` and ignores
`contentType` when a serialization field is explicitly present. Media-type
casing and parameters do not change these applicability rules.
Encoding headers receive Header Object checks only for multipart bodies;
`Content-Type` entries are ignored case-insensitively. Reached header references
and nested examples resolve through the shared bounded helpers, using the
containing request-body document's base and acquisition cache. Dependency
failures, malformed targets, cycles and depth exhaustion prevent partial
selection. Ignored fields and response encodings do not activate nested
retrieval. Unused reusable body references remain inactive, and selection
retains authored declarations without adding encoding defaults. Encoding-key
membership in the effective schema, serialization compatibility and runtime
body construction remain unverified.
OpenAPI operation and Path Item `parameters` must be arrays of Parameter or
Reference Objects. Root reusable parameters receive the same declaration
checks. Inline parameters require string names and native locations; path
parameters require `required: true`. Metadata types and location-specific
styles are checked, and `allowEmptyValue` is valid only for query parameters.
Schema/content exclusivity, a single concrete content media type and examples
use the shared Header Object serialization checks, including OpenAPI 3.1
boolean schemas. Defaults are not injected.
Reached parameter references and nested examples resolve through bounded
chains with containing-document bases and shared acquisition caches. Denied
or unavailable dependencies, malformed targets, cycles and depth exhaustion
prevent partial selection. Duplicate name/location pairs are rejected within
each list, including resolved targets; names remain case-sensitive and an
operation may redefine a Path Item parameter. Header parameters named
`Accept`, `Content-Type` or `Authorization` are ignored case-insensitively,
without acquiring nested examples. Unused reusable references remain inactive,
and operation pointers do not traverse referenced Path Items. Selection retains
authored parameter declarations. OpenAPI effective cross-level serialization,
schema evaluation and serialization compatibility remain unverified.
Swagger operation and Path Item parameter lists now receive native Parameter
declaration and bounded Reference Object checks. Parameters require a string
name and one of the `query`, `header`, `path`, `formData` or `body` locations.
Path parameters require `required: true`; body parameters require a Schema
Object. Parameter Objects accept only fields declared for their location
and lowercase `x-` extensions. Non-body parameters use primitive or array
types, with `file` permitted only in `formData`. Nested array items share the
Swagger Header type and format checks. `multi` collection format and boolean
`allowEmptyValue` are restricted to query or form parameters. Unlike OpenAPI,
Swagger does not exempt the reserved header parameter names from validation.
Swagger parameter names and locations define uniqueness within each list,
including resolved references. Operation declarations override inherited
parameters with the same pair; empty lists do not remove inherited parameters.
The effective set permits at most one body parameter and cannot combine body
and form parameters. Form parameters require nonempty effective `consumes`
containing only multipart/form-data or application/x-www-form-urlencoded media
types. Operation `consumes` overrides the root declaration, including an empty
array that clears it. Unused reusable parameters require inline Parameter
Objects; their body schemas and extension values do not trigger acquisition.
Selected operations retain authored parameters without injecting inherited
entries or defaults. Swagger body schema evaluation and runtime serialization
remain unverified.
For reached operations under OpenAPI or Swagger `paths`, every authored template
expression requires an exact, case-sensitive path parameter at the Path Item
or operation level. Conversely, declared path parameters must name expressions
in that path; a query parameter with the same name does not satisfy this rule.
Checks retain the authored path across referenced Path Items and operations,
using the containing documents to resolve inherited parameter references.
Repeated expressions may share one declaration, and an operation cannot remove
an inherited path parameter by declaring an empty parameter list. Empty Path
Items require no parameter declarations. Named selection checks every reached
method; pointers check the selected operation and its ancestors without
activating unrelated operations. Selected operations are not rewritten with
inherited parameters. If a Path Item and its referenced target both define
`parameters`, selection reports an indeterminate reference conflict rather
than inventing a merge for behavior the specification leaves undefined.
These checks do not establish complete path-template grammar or validate
runtime path values, callback URLs or webhook identities.
Present operation `responses` declarations must be nonempty response maps.
Keys are `default`, HTTP status codes from 100 through 599, or, for OpenAPI,
the uppercase ranges `1XX` through `5XX`. Specification extensions remain
opaque and do not satisfy the requirement for a response entry. Inline Response
Objects require a string `description` and accept only format-specific fields
and lowercase `x-` extensions. Structured fields must be objects. Empty
descriptions, default-only maps and unregistered status
codes within the HTTP range remain permitted. Selection retains explicit codes
and overlapping ranges without applying runtime precedence.
Response Reference Objects require string URI references. OpenAPI 3.1 checks
optional string `summary` and `description`; older formats ignore these siblings.
Unused reusable responses receive declaration checks before selection, but
Swagger's root response definitions require inline Response Objects rather than
Reference Objects. Reached operations, callback ancestors and retrieved Path
Items retain the named-versus-pointer traversal boundaries above.
Reached operation responses resolve Reference Objects through the caller-supplied
dependency resolver, including callback ancestors selected by pointers. Relative
references use their containing document's base URI; repeated document retrievals
share the existing cache. Each target receives response-declaration checks, and
cycles, denied or unavailable dependencies, malformed targets and reference-depth
limits prevent partial selection. Unused reusable response references remain
inactive. Selection retains authored reference strings and does not copy resolved
responses into operations.
Swagger response headers use native Header Objects rather than OpenAPI's
`schema`/`content` representation. Each header requires a `type` of `string`,
`number`, `integer`, `boolean` or `array`; arrays require an Items Object,
including nested arrays. Present `description` and `format` fields must be
strings, and `collectionFormat` is limited to `csv`, `ssv`, `tsv` or `pipes`.
Items receive the same type, format and collection checks. Header and nested
Items Objects accept only declared fields and lowercase `x-` extensions.
For example, `description` is a Header field but not an Items field. Unlike
OpenAPI, Swagger does not exempt `Content-Type` from these checks.
Inline headers, unused reusable responses and retrieved response or Path Item
targets receive declaration checks. Selection preserves authored declarations
without inserting defaults or acquiring extension values.
Swagger Header, non-body Parameter and nested Items constraint keywords receive
native JSON type checks. Numeric bounds must be numbers; exclusive-bound flags
must be booleans and require their corresponding bounds. Item and length limits
must be nonnegative integer tokens without fractional or exponent parts,
as defined by Swagger's referenced Draft4 core. `multipleOf` must be positive.
Numeric bounds and multiples preserve
exact values without conversion to floating point; numeric source tokens beyond
256 characters report an indeterminate limit instead of rounding or overflow.
`uniqueItems` is boolean, `pattern` is a string and `enum` is a nonempty array.
Checks reach unused reusable declarations and retrieved targets without
rewriting authored values. Pattern syntax and runtime constraint evaluation
remain unverified; contradictory bounds are not rejected merely because they
describe an unsatisfiable domain.
Swagger response example keys require concrete media types. For a reached
operation, each key must occur in the effective `produces` array: the operation
array replaces the root array, including an empty array that clears inherited
values. Membership compares authored strings without case or parameter
normalization. A shared response is checked against each operation that uses
it, including references to responses or Path Items in other documents; those
documents do not replace the API root's inherited `produces` declaration.
Unused reusable responses receive key-syntax checks without inventing an
operation context. Empty example maps remain valid without `produces`.
Example values retain arbitrary JSON, including null and reference-looking
objects, without acquisition or runtime-expression evaluation. Selection
preserves authored response references and does not insert media declarations.
Swagger enum values must be unique under Draft4 JSON value equality. Numbers
compare by exact mathematical value, so `1` and `1.0` are equal even though only
the first token satisfies an integer declaration. Object member order does not
affect equality; array element order does. Decoded strings compare without case
folding or Unicode normalization. Enum entries may have any JSON type, including
null, and cannot activate reference acquisition. Comparisons consume the shared
document work budget, including unused reusable declarations and retrieved
targets. Exhausted work or numeric comparison limits report an indeterminate
result at the enum declaration; a duplicate reports an invalid declaration.
Swagger scalar defaults must match their declared primitive type; array defaults
must also match nested Items types. Each nested Items declaration receives its
own default checks. The Draft4 integer rule also applies to defaults: `1.0`,
`100e-2` and `1e999` do not satisfy an integer declaration, even when their
mathematical value is integral. Signed zero remains valid. Integer defaults
retain the 256-character token limit; number defaults do not require conversion
to floating point. A file-typed default reports an indeterminate result because
Swagger does not assign a JSON representation for that type. Errors identify
the default or nested array value that fails its type check. These checks reach
unused reusable declarations and retrieved targets, while pointers retain
operation locality. Selection neither inserts default values nor evaluates
them against numeric bounds, patterns, enums or other constraints.
OpenAPI response `content` entries must be Media Type Objects. Media Type and
Example Objects accept only declared fields and lowercase `x-` extensions.
Present `schema`
values must be objects, with boolean schemas also permitted in OpenAPI 3.1.
Present `examples` and `encoding` values must be objects; `example` accepts any
JSON value but cannot coexist with `examples`, even when its value is null.
These checks apply to inline responses, unused reusable responses and resolved
response targets. Selection preserves authored declarations without retrieving
schema addresses or external example values.
Response content keys require media-type or media-range syntax, including
`type/*` and `*/*`. Parameters require values and accept HTTP tokens or quoted
strings with quoted-pair escapes; a trailing parameter separator is invalid.
A wildcard type cannot name a concrete subtype. Keys retain authored casing
and parameter spelling, and overlapping ranges remain declarations rather than
runtime response negotiation. These checks do not change the separate concrete
media-type rules for Swagger `consumes`/`produces` or Smithy declarations.
Response-media examples and root reusable examples require Example or Reference
Objects. Inline Example Objects permit optional string `summary` and
`description`, an arbitrary JSON `value`, or a string URI reference in
`externalValue`. The two value fields are mutually exclusive, including when
`value` is null. Reference Objects require a string URI reference in `$ref`;
OpenAPI 3.1 checks optional string summary and description, while OpenAPI 3.0
ignores these siblings. Other reference siblings and extension contents remain
opaque. These checks do not compare example values with schemas.
Reached response-media Example Reference Objects resolve through the same
caller-controlled dependency resolver as response references. Each chain target
receives Example Object declaration checks; relative references use the
containing document's base URI, including after a response reference crosses
documents. Repeated document retrievals share the existing cache, while each
occurrence consumes the shared work budget. Cycles, depth exhaustion, denied
or unavailable dependencies and malformed targets prevent partial selection.
Callback ancestors and unrelated operations retain the named-versus-pointer
traversal rules above. Unused reusable example references remain inactive;
selection retains authored references and does not retrieve `externalValue`
addresses. Format-specific response-presence requirements and schema evaluation
remain unverified.
OpenAPI response headers and root reusable headers require Header or Reference
Objects. Inline headers require exactly one `schema` or `content`; a content
map contains one concrete media type and receives the shared Media Type Object
checks. Schemas must be objects, with booleans also permitted in OpenAPI 3.1.
Headers cannot declare `name`, `in`, `allowEmptyValue` or `allowReserved`.
Header and Parameter Objects accept only declared fields and lowercase `x-`
extensions; native ignored-header rules still apply.
Present metadata receives its declared string or boolean type checks, and
`style` permits only `simple`. Singular and plural examples are mutually
exclusive; example declarations receive the shared Example Object checks.
Response `Content-Type` declarations are ignored by case-insensitive name,
including malformed values and references, without altering the authored data.
Reached Header Reference Objects resolve through the bounded chain helper.
Header examples and content-media examples also resolve their Reference Objects,
using the containing header document's base URI and shared acquisition cache.
Dependency failures, malformed targets, cycles and depth exhaustion prevent
partial selection; unused reusable header references remain inactive. Selected
operations retain authored headers without injected defaults or resolved copies.
These checks do not evaluate header schemas, serialize headers or compare
example values with the selected serialization strategy.
Response links and root reusable links require Link or Reference Objects.
Response link names follow the component-name character rules. OpenAPI 3.1
requires exactly one string `operationId` or URI-reference `operationRef`;
OpenAPI 3.0 permits neither, in which case there is no target to resolve.
Link Objects accept only declared fields and lowercase `x-` extensions.
Optional descriptions are strings and parameters are objects whose values
remain arbitrary JSON. Request bodies also retain arbitrary JSON values.
Present servers receive the same URL-template, variable and metadata checks
as other Server Objects. Reference declarations require string URI references;
OpenAPI 3.1 checks optional string summary and description, while OpenAPI 3.0
ignores these siblings. Extension contents remain opaque.
Reached response Link Reference Objects resolve through the same bounded
chain helper as responses and examples. Targets receive Link Object and
server declaration checks; containing-document bases, acquisition caches and
work budgets remain shared. Dependency failures, malformed targets, cycles
and depth exhaustion prevent partial selection. Unused reusable link references
remain inactive. Selection retains authored references and never retrieves
server addresses.
OpenAPI selection checks each reached Link `operationId` against the
operation occurrences discovered by description-wide traversal, including callbacks,
retrieved Path Items and OpenAPI 3.1 webhooks. The identifier must resolve to
exactly one occurrence, with case-sensitive matching. Missing targets report an
invalid link at its `operationId`; duplicate operation IDs or ambiguous linked
occurrences also prevent selection. A referenced Path Item mounted at two paths
counts twice even when its document is acquired once. Self-links remain valid
when the operation occurrence is unique.
Unused reusable links and unreferenced reusable Path Items do not establish
operation occurrences.
Pointer selection first validates its selected operation locally. When that
operation reaches an `operationId` link, selection also traverses the
description's paths, callbacks and OpenAPI 3.1 webhooks to establish target
existence and uniqueness. This can acquire additional Path Item or declaration
dependencies through the caller-supplied resolver, using the existing shared
cache and budgets. Missing, denied or malformed dependencies prevent partial
selection. Unrelated paths in documents acquired only for Link or response
declarations do not become operation occurrences. Pointers without reached
`operationId` links retain local traversal.
Reached `operationRef` links resolve from the containing Link document through
the caller-supplied resolver and the same acquisition cache and budgets.
Fragment-only references remain document-local; relative document references
require an absolute containing-document URI. A reference can select a JSON
Pointer target or a whole document containing an Operation Object. Non-object
targets, Reference Objects and fields outside the Operation Object vocabulary
or `x-` extensions are invalid. OpenAPI 3.0 targets require responses; OpenAPI
3.1 targets can omit them. Present native metadata, response and parameter
declarations, callback-map types and servers receive bounded shape checks.
Acquisition failures report the authored link's `operationRef`; malformed
targets report the resolved target's path. Selected operations retain their
authored links and response references.
Target admission does not recursively follow the target's response links,
establish an invocation URL for multiply mounted Path Items,
evaluate schemas or runtime expressions, or invoke the operation.
An authored operation `callbacks` value must be an object for both OpenAPI
versions. Named selection, direct pointers and linked-target admission report
`Invalid document.callbacks` at the operation's `callbacks` member for other
JSON types. Empty maps remain valid. This container check does not make direct
pointers traverse unselected callback references or evaluate callback URLs.
For OpenAPI 3.0 targets with `requestBody`, admission derives the HTTP method
only from a supported Paths or Callback operation location. POST, PUT and PATCH
bodies receive Request Body Object checks; bodies on other methods remain
ignored under the selected 3.0 profile. A detached target or arbitrary property
named `post` does not establish a method. When the method cannot be established,
admission returns indeterminate at the target's `requestBody` instead of
claiming a completed check. Targets without request bodies do not need this
context; OpenAPI 3.1 checks request-body shape independently of method.
Applicable linked request bodies use the same bounded reference-chain,
content, example and encoding-header validators as directly reached operation
bodies. References resolve from the target operation and then each containing
declaration document, sharing acquisition caches and cumulative budgets with
the source operation. Missing or denied body dependencies, malformed targets
and reference cycles prevent selection; diagnostics retain the failing
reference or resolved declaration path. Multiple links to one target reuse
the acquired body, example and header documents. Example payload data remains
opaque. OpenAPI 3.0 bodies ignored for their method are not acquired; OpenAPI
3.1 acquires and checks them. The selected source operation retains its
authored response and link declarations.
Linked operation parameters and responses also use the existing bounded
declaration pipelines. Parameter references resolve from the target operation;
resolved duplicate name/location pairs are invalid. Response references,
headers and media examples retain their own containing-document bases, with
shared acquisition caches across repeated links and declarations. Missing,
denied or malformed dependencies and reference cycles prevent selection
without returning the source operation as a partial result. Further Link
references in target responses are not acquired, so declaration checks do not
recurse through the linked-operation graph. Detached path parameters receive
native declaration checks without inventing a URL path or a Path Item
parameter inheritance context. Source operations and opaque example payloads
remain authored data.
When a linked target has an explicit `paths/{path}/{method}` location, admission
resolves that containing Path Item through the existing bounded validator.
Path Item metadata, servers and inherited parameter declarations receive their
existing checks. Each template expression must have a matching Path Item or
operation parameter, and path parameters cannot name absent expressions.
Operation-level overrides remain permitted; duplicate entries within either
list are invalid. Path Item references retain containing-document bases,
shared acquisition and existing conflict diagnostics rather than combining
undefined declarations. JSON Pointer tokens are decoded once. Detached and
reusable targets do not supply a concrete path template, and admission does
not search for mounts or infer an invocation URL.
Supported reusable Path Item, webhook and callback operation locations also
identify their immediate containing Path Item. Admission validates that Path
Item's metadata, servers and parameter dependencies through the same bounded
resolver, including nested callback locations. Ancestor maps must be objects;
an array index cannot substitute for a map entry name. Missing dependencies
and malformed parent declarations prevent selection with their existing
diagnostic paths. These locations do not establish concrete URL templates, so
inherited path parameters receive declaration checks without fabricated
template correspondence. Detached operations outside supported locations
retain their existing local checks.
Linked targets also use the selected entry-document security policy. Explicit
Security Requirement names must identify schemes in the selected API root,
not substitute declarations in the document holding the target operation.
Referenced scheme declarations resolve through the existing bounded chain
validator, sharing acquisition caches across repeated links. Non-OAuth scope
arrays retain the selected version's rules. Empty requirements and explicit
empty security arrays remain unchanged and do not acquire unused scheme
references. Missing, denied or malformed scheme dependencies and cycles
prevent selection with the existing security or dependency diagnostics.
Admission does not retrieve discovery, token or authorization addresses,
authenticate a caller or evaluate whether the caller can invoke the target.
The source operation's security declaration remains absent when unauthored.
Linked targets' callbacks use the existing bounded Callback and Path Item
traversal. Callback reference chains and Path Item references resolve from
their containing documents; callback operations receive the existing metadata,
parameter, request-body, response and security checks. Nested callbacks retain
cycle detection and shared work, depth and acquisition limits. Malformed
expressions, invalid declarations and unavailable dependencies prevent source
selection with the failing declaration's diagnostic. Callback extensions remain
opaque. Response links inside these callback operations remain inactive,
including named links and referenced Link Objects. Callback occurrences reached
only through a linked target do not become members of the selected entry
description's operation-ID lookup. Admission neither evaluates callback
expressions nor sends callback requests.
Unused reusable Link references remain inactive. These checks do not qualify
the complete linked description.
OpenAPI response header names and applicable multipart encoding header names
must be nonempty HTTP tokens. Spaces, control characters, non-ASCII characters
and HTTP separators report `Invalid document.header_name` at the header map
entry before its reference is acquired. Valid token punctuation remains
permitted. Case-insensitive `Content-Type` entries retain their specified
ignored behavior, and encoding headers on non-multipart bodies remain inactive.
This check validates authored names without normalizing casing or changing the
selected operation.
OpenAPI header Parameter Object names use the same HTTP token grammar, including
declarations reached through references and linked operations. Invalid names
report `Invalid document.header_name` at the declaration's `name` field. The
specified ignored `Accept`, `Content-Type` and `Authorization` header parameters
remain ignored before other declaration checks, without fetching their examples.
Query, cookie and path parameter names do not acquire header-name restrictions.
Swagger 2.0 response header map keys and header parameter names also require
HTTP tokens, including reusable declarations and acquired reference targets.
Invalid names report `Invalid document.header_name` at the map entry or
parameter's `name` field. Swagger does not inherit OpenAPI's ignored-header
rules: `Content-Type` response headers and `Accept`, `Content-Type` and
`Authorization` header parameters retain their native declaration checks.
Form and query parameter names remain unaffected; selection preserves authored
names and metadata.
Header-based API-key Security Scheme names also require HTTP tokens in Swagger
and OpenAPI. Invalid inline declarations or acquired scheme targets report
`Invalid document.header_name` at `name`. Query and OpenAPI cookie API-key names
retain their native string rules. Special header names remain valid here; the
Parameter Object ignore rules do not suppress a Security Scheme declaration.
These checks do not retrieve credentials or authorize requests.
For OpenAPI 3.1, an authored root `jsonSchemaDialect` must be a string
containing a URI, not a relative URI reference. Invalid JSON types, relative
values and malformed URI syntax report `Invalid document.schema_dialect` at
`$/jsonSchemaDialect` before selection or dependency acquisition. The same
check applies to a reached dependency that declares an OpenAPI 3.1 version.
When a reached description declares an OpenAPI or Swagger version alongside
description-level fields, that version must match the selected profile.
An entry or reached description cannot declare both `openapi` and `swagger`.
An unversioned fragment uses the OpenAPI base dialect unless its Schema Object
declares `$schema`; a fragment's `jsonSchemaDialect` does not set the default.
Valid custom dialect URIs remain metadata and are not retrieved. HTTP and HTTPS dialect
URIs require an authority with a nonempty host. An absent declaration does not
add fields to the selected operation. This check neither evaluates schemas
under that dialect nor changes a Schema Object's authored `$schema` override.
Reached HTTP Schema Objects also reject a malformed `$schema` in OpenAPI 3.1
or a `$schema` declaration in a concrete OpenAPI 3.0 or Swagger 2.0 Schema
Object. These checks also apply to reusable schema declarations without
following references from unused schemas. For reached or reusable OpenAPI 3.1
Schema Objects using the OAS base or JSON Schema 2020-12 dialect, the selector
allows a nested `$schema` only where a valid `$id` identifies an embedded
resource. It also checks URI-reference syntax for `$ref`, `$dynamicRef`, and
`$id` at declared schema positions. An `$id` cannot include a nonempty fragment.
`$anchor` and `$dynamicAnchor` must be valid JSON Schema 2020-12 plain names.
Both keywords share one name space within the reached schema resource.
An embedded resource starts a separate scope; `$id: "#"` does not.
Reference fragments must decode as UTF-8; JSON Pointer fragments must also
use valid tilde escapes after one percent-decoding pass.
The same traversal checks `type`, `required`, and `dependentRequired`,
numeric constraints, and the declared types of standard annotations without
evaluating them against an instance.
Under the OAS base dialect it also checks `discriminator`, `xml`, and
`externalDocs` annotations without fetching their targets.
The selector follows subschema keywords, not examples or extension fields.
It checks the reserved `dependencies` forms as schema positions or lists of
distinct property names.
It checks the reserved `$recursiveAnchor` and `$recursiveRef` spellings
without evaluating them. A root `$vocabulary` declaration must map absolute
URIs to booleans; it does not activate or fetch vocabularies.
Within a schema resource with an explicit `$id`, fragment-only `$ref` and
`$dynamicRef` plain names must identify a declared anchor in that resource,
and JSON Pointers must reach an object or boolean at a declared schema position
in that resource. Objects in examples and extension fields are not schema targets.
Without an explicit `$id`, fragment-only JSON Pointers are checked against
the containing Document, including an acquired unversioned response fragment.
Pointers within the selected operation's attached schema must likewise
identify declared schema positions.
In a versioned OpenAPI Document, pointers under
`/components/schemas/` must identify a component or a declared subschema, not
example or extension data. Checks start at the owning component's root so
nested targets retain its dialect and `$id` scope.
The selector follows references to other components without revisiting cycles.
It also checks an absolute reference's fragment when its URI matches a
reached resource's `$id` in the same traversal. Resource identity uses the
same URI comparison rules as standalone JSON Schema validation; equivalent
IDs cannot identify two reached resources. Schema components in the entry
Document share one resource index, including their embedded resources. Schemas
reached from an operation in that Document can use those indexed IDs.
The same index includes schemas reached in already acquired dependencies.
An earlier reference is checked when a later reached schema declares the
referenced ID. A duplicate ID in different Documents is rejected even when
both declarations occupy the same JSON Pointer in their own Document.
Relative IDs and references use the
nearest explicit HTTP or HTTPS resource base, or the containing Document's
effective retrieval URI when there is no explicit `$id`. Unknown identifiers
are not fetched. A JSON Pointer reference naming the containing Document's
retrieval URI also checks the target in that Document when no reached
schema resource has that ID. In the entry Document and in an already acquired
versioned OpenAPI Document, pointers into `/components/schemas/` must still
target a declared schema position.
For `$dynamicRef`, these checks establish only the initial target. The
selector does not resolve document-wide plain names, evaluate dynamic scope,
retrieve external schema targets, or interpret core keywords under unknown
dialects.
To acquire OpenAPI 3.1 schema dependencies explicitly, use
`ResolveWithOpenApi31SchemasAsync` with a caller-provided content resolver.
The resolver receives Document URIs without fragments. The selector checks
anchor and pointer targets, uses effective retrieval URIs for relative
references, and applies the same operation deadline and dependency budget.
A dependency whose URI cannot be represented without rewriting an escaped
dot segment is not sent to the callback. Dependency URIs with user information
and relative HTTP authority references without a host are not dispatched.
In an acquired schema dependency, a JSON Pointer must target a declared
schema position, not an object in example or extension data. A reference
to a reached resource with an unrecognized dialect reports `Unsupported`
without reacquiring that resource or interpreting its keywords.
This also applies to an opaque schema attached to the selected operation or
referenced by it, including schemas that inherit `jsonSchemaDialect`. An
unused opaque subschema does not prevent resolution. Ordinary operation
selection can retain these schemas without interpreting their dialect.
This opt-in path does not fetch dialect URIs, evaluate instances or dynamic
scope, or validate an entire external OpenAPI description. In an acquired
OpenAPI description it validates the schema components and supports pointers
under `/components/schemas/`, not pointers into other parts of the description.
For the two legacy formats, nonempty schema reference fragments must decode
to JSON Pointers even when the target is not retrieved. The selector ignores siblings of `$ref`
and checks bounded, fragment-only chains from reached declarations, including
references within an already acquired Response or Parameter document. It
traverses the formats' schema-valued keywords, accepts structural recursion,
and does not interpret examples or extension fields as schemas. Ordinary
operation resolution does not retrieve external schemas. To check reached
external schemas in OpenAPI 3.0 or Swagger 2.0, use
`ResolveWithLegacySchemasAsync` and supply the content-aware dependency
callback. It uses each document's effective retrieval URI as its base and
shares the operation's limits. Denied or missing dependencies are reported.
An absolute self-reference to that effective URI uses the retained Document
instead of calling the resolver again. Within a content-aware resolution,
an effective Document URI cannot also be returned as an alias for a different
URI. The resolver reports `dependency.inconsistent` in either discovery order.
An OpenAPI, Swagger, or OpenRPC entry document and each dependency returned
by the content-aware callback must declare a well-formed media type. Parameter
names cannot repeat, regardless of case. The resolver rejects these errors
before parsing the bytes.
This opt-in path also checks the allowed Schema Object keywords and their
basic value shapes for the selected format. For example, Swagger 2.0
allows a list of types, but OpenAPI 3.0 requires a single type. JSON Schema
keywords outside the selected dialect, such as `$defs`, are rejected.
Swagger 2.0 allows `type: file` at the response schema root, including a root
reached through a reference, but not in a type list, a subschema, or a body schema.
Defaults must match the type declared in the same Schema Object. OpenAPI 3.0
honors explicit nullability, while Swagger 2.0 accepts a match against any member
of a type list. An OpenAPI 3.0 schema cannot be both read-only and write-only.
Swagger 2.0 exclusive-bound flags require the corresponding bound.
The Swagger 2.0 check requires a declaration in `properties` and an entry in
`required`. The schema and its resolved `allOf` members can supply these
separately. The OpenAPI 3.0 check requires a string property name and mapping values
that are schema component names or URI references.
The resolver does not follow discriminator mapping targets.
The opt-in check validates XML Object fields, rejects `wrapped` when a
schema's declared types exclude arrays, and requires an absolute namespace
URI in OpenAPI 3.0. Swagger 2.0 enums must contain distinct JSON
values; object member order and numeric spelling do not make values distinct.
Schema `externalDocs` requires a URL. OpenAPI 3.0 accepts relative references,
but Swagger 2.0 requires an absolute URI. Documentation is not fetched.
The resolver never fetches a dialect URI and does not establish complete
schema compatibility, instance validity, or API document validity.
Root and reached HTTP operation `externalDocs` values must be objects with a
string `url` and, when present, a string `description`. An External
Documentation Object is not a Reference Object: a `$ref` alone cannot replace
its required `url`. Documentation addresses and extension contents are retained
as authored data and never passed to the dependency resolver. Root checks run
before named or pointer selection; operation checks retain the traversal
boundaries above. These checks do not resolve documentation addresses.
Root HTTP `tags` declarations are optional arrays of Tag Objects with required
string names and optional string descriptions and External Documentation
Objects. Tag and External Documentation Objects accept only declared fields
and lowercase `x-` extensions. Tag names must be unique by ordinal comparison;
an empty name is still a string and cannot appear twice. These checks precede
selection and dependency retrieval. Operation tag lists remain separate: repeated names are
permitted, and a name used by an operation need not have a root declaration.
Selection preserves operation tags without adding root metadata or fetching
tag documentation; extension contents remain opaque.
Root and reached HTTP operation `security` values must be arrays of Security
Requirement Objects whose scheme values are arrays of strings. Every property
inside a requirement names a scheme, including `x-` names; these are not
extension payloads or reference objects. Empty requirement objects, empty
operation overrides, alternative ordering and repeated scope strings remain
authored data. Root checks precede selection and retrieval; operation checks
retain pointer locality and validate reached callback ancestors and reference
targets. Requirement names must identify declarations in the entry document's
`securityDefinitions` for Swagger or `components.securitySchemes` for OpenAPI.
OpenAPI uses entry-document lookup for implicit names, including operations
retrieved from another document; a same-named declaration in that retrieved
document cannot supply a missing entry declaration. Names remain case-sensitive.
Missing names report `Invalid` at the requirement property without acquiring
scheme references. Declared reference objects are not dereferenced by this name
check, and unused reference declarations remain inactive. Effective scheme
validation follows that name check; it does not authorize requests.
Inline Security Scheme declarations are checked before selection, even when
unused. Types follow the selected format: Swagger supports `basic`, `apiKey`
and `oauth2`; OpenAPI supports `apiKey`, `http`, `oauth2` and `openIdConnect`,
with `mutualTLS` added in 3.1. Optional descriptions must be strings. API keys
require string names and format-specific locations; HTTP schemes require a
string scheme. Only case-insensitive `bearer` permits the string
`bearerFormat`. Security Scheme Objects accept only fields declared for their
type and lowercase `x-` extensions. OpenID discovery addresses must be
strings, not retrieval requests.
Swagger OAuth declarations require a recognized flow, its required URL fields
and a scopes object. OpenAPI OAuth declarations require a flows object with
declared flow names or lowercase `x-` extensions. Named flow entries must be
objects with their required URL fields and scopes.
Each flow accepts only its own declared fields and lowercase `x-` extensions.
Scope descriptions are strings; Swagger scopes retain opaque `x-` extensions,
whereas OpenAPI scopes treat every key as a scope name. Empty flow and scope
maps remain permitted. OpenAPI Reference Objects are not resolved by this
inline check; Swagger Security Definitions do not permit a Reference Object
in place of a Security Scheme. Inline checks do not validate scope membership
and never retrieve discovery or OAuth addresses.
Inline OpenAPI HTTP authentication scheme names must be nonempty RFC 7235
tokens. The shared token check also serves callback header expressions; spaces,
controls, non-ASCII characters and token separators are rejected without
dependency retrieval. Unknown schemes and all permitted token punctuation
remain accepted, and authored case is not normalized. Registration and runtime
authentication support are not checked. Swagger basic authentication does not
inherit the OpenAPI `scheme` field.
Security requirements at the root and each reached operation resolve their
used OpenAPI schemes through the caller-supplied dependency resolver. This
includes selected pointer operations and callback ancestors; pointers still do
not traverse Path Item or Operation references. Scheme references use the
containing document's base URI, shared document cache and existing acquisition
policy. Unavailable targets, policy denial, malformed targets, cycles and
reference-depth limits prevent a partial operation result. Unused scheme
references remain inactive. Referenced schemes receive the same format-specific
type, required-field and token checks as inline schemes; authored operations
retain their original security arrays without inherited data or resolved
scheme objects being copied into them.
Scheme Reference Objects require string `$ref` values. OpenAPI 3.1 also checks
optional string `summary` and `description`; 3.0 ignores these siblings.
Swagger and OpenAPI 3.0 require empty requirement arrays for non-OAuth schemes.
OpenAPI 3.1 permits non-OAuth role names, while OAuth and OpenID requirements
retain authored scope names in both OpenAPI versions. Scheme classification
uses the resolved target, not reference siblings. These checks do not validate
scope membership, retrieve OAuth or discovery metadata, or enforce runtime
authorization.
HTTP External Documentation addresses and OpenAPI Security Scheme reference,
discovery and OAuth addresses must have URI-reference syntax. The bounded
check rejects whitespace, controls, backslashes, non-ASCII URI characters,
malformed percent escapes, invalid document syntax and invalid fragment
characters. Relative references, empty references and encoded UTF-8 remain
permitted; authored casing and encoding are not normalized. Fragment syntax
uses the same helper as Smithy namespace references.
These checks apply to root and tag documentation, reached operations and
callback ancestors, and inline or used referenced schemes. Unused OpenAPI
scheme references receive syntax checks without acquisition. Metadata
fragments are not treated as JSON Pointers, and documentation, discovery and
OAuth addresses are never retrieved. Swagger OAuth URLs retain the specification's
recommended URL form rather than inheriting OpenAPI's mandatory URI syntax.
Syntax admission does not materialize base-resolved metadata addresses,
authorize schemes or origins, enforce OAuth deployment TLS, or establish full
RFC qualification.
OpenAPI `servers` declarations at the root, reached Path Items and reached
operations must be arrays of Server Objects with string `url` values and
optional string descriptions. Server variables must be objects with required
string defaults, optional string descriptions and optional string-array enums.
OpenAPI 3.1 requires each enum to be nonempty and contain its default by ordinal
comparison; OpenAPI 3.0 treats those two constraints as recommendations and does
not reject an otherwise valid declaration for violating them.
Checks follow named traversal through references, callbacks and 3.1 webhooks.
Pointers check only their containing Path Items, callback ancestors and selected
operation, in addition to root declarations. Empty server arrays, duplicate enum
values and opaque extensions remain authored data. Server and Server Variable
Objects reject undeclared fields other than lowercase `x-` extensions.
Selection neither substitutes
server variables nor copies inherited servers into operations, and server
addresses are never sent to the dependency resolver. Swagger does not inherit
OpenAPI's `servers` field.
Server URL templates require balanced, non-nested braces and an exact variable
declaration for every placeholder. Admission substitutes declared defaults once
and checks URI-reference syntax without normalizing or returning the result.
An expanded HTTP or HTTPS address requires an authority with a nonempty host.
Default values are literal substitutions, not templates to expand recursively;
unused variable defaults need not form URLs. Repeated placeholders and encoded
braces remain distinct. The expanded value is limited to 32,768 characters,
inclusive; exceeding this implementation limit reports `Indeterminate`, not
`Invalid`, before allocating the expanded value beyond the limit.
Checks follow the same root, Path Item, operation and callback traversal as
server shape admission. Relative server addresses remain relative to their
containing document; selection neither materializes an absolute server URL nor
uses the server address as a dependency base. The selected Operation Object
retains its authored template and variables. Alternate variable assignments,
deployment reachability and complete URL/RFC qualification remain unverified.
OpenAPI 3.1 operation-ID selection also searches `webhooks`, including referenced
Path Items. Webhook names are exact strings, not slash-prefixed paths; an `x-`
name in this map is a webhook, not a Paths specification extension. Duplicate
IDs across paths and webhooks are ambiguous. A required unavailable webhook
reference prevents selection, even if a path operation matched first.
An inline webhook method can be selected with `/webhooks/{name}/{http-method}`;
JSON Pointers do not traverse Path Item or operation references. Results retain
the native operation JSON and the referenced source URI when applicable.
OpenAPI 3.1 documents can omit `paths` when they contain `components` or
`webhooks`. With no matching path or webhook operation, selection reports `NotFound`.
OpenAPI 3.0 and Swagger still require `paths` and do not select webhooks. Malformed `paths`
values fail in every supported version; malformed `webhooks` fail in 3.1.
For OpenAPI 3.0 and 3.1, operation-ID selection also searches callbacks attached
to reachable operations, including nested callbacks and callbacks on webhooks.
Callback, Path Item and operation references use the containing document's base
URI and the same caller-controlled acquisition policy. Callback expression keys
remain native strings; the resolver never evaluates an expression or invokes its
callback URL. Bare `$` expressions and expressions embedded in `{...}` are
checked against the OpenAPI runtime-expression forms. Header references require
an HTTP token; body fragments require JSON Pointer syntax with exact `~0`/`~1`
escapes. An empty body pointer and empty pointer tokens are valid; pointer text
is not percent-decoded or resolved against an HTTP payload. Malformed expressions
in a reachable callback prevent an earlier operation-ID match. Inline callback
pointers check each expression token, including reusable and nested definitions.
Literal callback text is preserved, not checked as a retrievable URL. Parameter
declarations, runtime values and the resulting callback URL are not evaluated.
An `x-` key within a Callback Object is an extension and is not
searched, whereas an `x-` name in the operation's `callbacks` map names a callback.
Unused callback definitions in `components` are not operation occurrences.
Their references, expression keys and immediate Path Item declarations are
checked without fetching targets or traversing unused operations.
Repeated use of a callback definition creates separate occurrences; duplicate
matching IDs are ambiguous.

Callback operation traversal and each reference chain permit at most 64 edges.
Before following a Callback reference, OpenAPI 3.1 checks that any `summary`
or `description` is a string. OpenAPI 3.0 ignores those reference siblings.
Cycles, excessive depth and exhausted cumulative work report `Indeterminate`
instead of returning an earlier partial match. Missing or policy-denied callback
dependencies prevent selection. Inline nested methods can be selected with
`/paths/{path}/{method}/callbacks/{name}/{expression}/{method}` and the analogous
webhook pointer; each further callback adds another four tokens. Percent-encode
URI-fragment data before use, including braces and `#`, and escape `/` and `~`
inside pointer tokens. Pointers never cross a Callback, Path Item or operation
reference. Reached Operation Objects accept only fields defined by the
selected format and lowercase `x-` extensions. Swagger does not interpret
callback-shaped extension data as OpenAPI operations.
Pointers can also select inline reusable definitions:
`/components/pathItems/{name}/{method}` in OpenAPI 3.1, and
`/components/callbacks/{name}/{expression}/{method}` in OpenAPI 3.0 and 3.1.
These methods can contain further inline callbacks. A pointer selects the
specified definition even if it is unused; operation-ID lookup still searches
only API occurrences reachable through paths, webhooks and callbacks. Reusable
definitions do not add candidates merely by existing in `components`.
Operation selection accepts YAML for the supported OpenAPI and Swagger profiles.
The YAML reader detects UTF-8, UTF-16, and UTF-32 from the byte-order mark
or the initial bytes and rejects malformed Unicode before parsing.
It does not establish full OpenAPI document validation or Schema Object dialect
compatibility.

OpenAPI component containers are checked before named or pointer selection.
A present `components` value must be an object; its standard collections must
be object maps with ASCII letter/digit/dot/hyphen/underscore names. The outer
object permits only collections defined by the selected version and `x-`
extensions. Entries must be objects, except that OpenAPI 3.1 `schemas` also
permits booleans. The 3.1
`pathItems` collection follows the same map/name rules. Malformed containers
cannot produce an earlier partial match or dispatch dependency retrieval.
This follows the Components Object declarations in
[OpenAPI 3.0.4](https://spec.openapis.org/oas/v3.0.4.html#components-object)
and [OpenAPI 3.1.1](https://spec.openapis.org/oas/v3.1.1.html#components-object).
Empty maps remain valid. Unused object contents and extension values remain
inactive, but consume the whole-Document byte/node budgets. This shape check
does not validate every reusable object or acquire unused references.
Swagger 2.0 applies the same object-map/entry-shape checks to root `definitions`,
`parameters`, `responses` and `securityDefinitions` before selection.
It does not inherit OpenAPI 3's component-name restriction or boolean schema
support. Empty maps remain valid, and unused declaration internals remain
inactive under the same parsing budgets. This follows the reusable declarations
in the [Swagger 2.0 specification](https://swagger.io/specification/v2/);
full Swagger document and schema validation remains unsupported.

For `OpenRPC/1.4`, the root `openrpc` value must be a semantic version with
major and minor components `1.4`. Valid prerelease and build identifiers are
accepted. The same version check applies to a reached document that declares
`openrpc` alongside `methods` or `components`. Unversioned fragments remain
eligible. The [OpenRPC 1.4.1 schema](https://raw.githubusercontent.com/open-rpc/spec/v1.4.1/spec/1.4/schema.json)
uses a pattern that admits patch numbers with leading zeroes and rejects those
identifiers. Selection follows the specification's
[semantic-version rule](https://spec.open-rpc.org/#versions), not that pattern.

Selection checks every resolved Method Object before returning a match. Each
method requires a `params` array, including notifications with no parameters.
An omitted `result` remains absent; the resolver does not invent a response
descriptor. `paramStructure`, when supplied, must be `by-name`, `by-position`
or `either`. Method and content-descriptor annotations have their declared
string or boolean types.

Method names must be nonempty and unique across the resolved `methods` array.
Name comparisons are case-sensitive. A duplicate requested name reports
`Ambiguous`; duplicates of other names report `Invalid`, even when the requested
method exists or is absent. Repeated references create separate method
occurrences, so retrieval caching does not waive uniqueness. Unused component
definitions do not create method occurrences.

The root `components` declaration must be an object. Its seven standard
collections must be object maps, with object entries except that `schemas`
also accepts booleans. Malformed declarations fail before Method-reference
acquisition. Empty collections are accepted. Reusable objects receive the same
structural checks as their method counterparts. Error-code uniqueness applies
within a method, not across the component map. Component and descriptor schemas
receive bounded Draft-07 structural checks. An unused link does not require
its target method to resolve. Example references in an unused pairing are
checked for URI and JSON Pointer syntax without resolving the target.
Extension values remain opaque. No unused component
activates a reference, but all their bytes and JSON values consume the
operation-wide budgets. This follows the
[OpenRPC Components declaration](https://spec.open-rpc.org/#components);
it does not establish complete component or JSON Schema validation.

Parameters require nonempty names, distinct under case-sensitive comparison,
and an object or boolean `schema`.
Required parameters must precede optional parameters; an omitted `required`
flag means optional. Results use the same content-descriptor shape. Errors
require an integer `code` and string `message`, with distinct codes within the
method. Integer comparison is exact: `1`, `1.0` and `1e0` are the same code.
Number spellings beyond the shared 256-character limit report `Indeterminate`.

Content Descriptor and Error references use the containing document's base URI
and the same bounded, caller-authorized retrieval as Method references. Missing,
denied or cyclic dependencies prevent selection, including in a later method.
The returned Method Object preserves its native references; resolution does not
inline them. Resolved descriptor schemas receive bounded Draft-07 structural
checks, including `$ref` syntax. Schema references are not followed, and
selection does not validate instances against schemas.
`SupportsApiDocumentValidation` remains false.

Supplied root metadata is checked before any Method dependency is acquired.
Root servers use the same checks as method servers. Root
`externalDocs` requires a URL string and an optional description string, and
`$schema`, when present, must be a string. None of these URLs triggers retrieval.
The required `info` must be an object with string `title` and `version` fields.
The document version is independent of the OpenRPC feature-set version and is
not parsed as SemVer. Info descriptions and terms-of-service values must be
strings. Supplied contact and license declarations must be objects with string
name/URL fields when present; contact email must also be a string.

Missing `info` fails even when `methods` is empty or contains an otherwise
selectable method. Terms-of-service, contact and license URLs, and documentation
URLs at the root, method or resolved tag, must be well-formed absolute URLs.
These checks follow the URL fields in the
[OpenRPC 1.4 specification](https://spec.open-rpc.org/#external-documentation-object).
Malformed URLs report `Invalid` with `document.url` at the authored field;
whitespace, control characters and malformed percent escapes are rejected
without normalizing the input. URL reachability and template evaluation
remain outside these checks. Root server defaults are not inserted into the
selected native Method Object.

Contact email uses the platform mailbox parser with additional checks for
trailing or repeated dots in unquoted local parts, domain labels and IP-address
literals.
Quoted local parts, comments and internationalized addresses can be retained.
An address string that these checks reject reports `Invalid` with
`document.email` at `$/info/contact/email`. The resolver does not contact the
mailbox. Complete email syntax validation and mailbox reachability remain open.
These checks do not establish full-document validity.

Supplied method servers require a URL string; optional names and descriptions
retain their string types. Server URLs without braces receive
URI-reference syntax checks, including IPv6 and IPvFuture authorities and
digit-only ports of any length. An explicit HTTP or HTTPS scheme requires an
authority with a nonempty host. Empty strings and relative references are
accepted. A rejected URL reports `Invalid` with `document.server_url` at the
URL field. The
[Server Object](https://spec.open-rpc.org/#server-object) permits relative URLs,
unlike the schema's `uri` format.
Strings containing template braces require balanced, nonempty `${...}`
substitutions. OpenAPI-style `{...}` placeholders are not OpenRPC runtime
expressions. Literal parts must use URI characters and complete percent
escapes and may contain at most one raw fragment delimiter (`#`).
Expressions use JSON Template Language names, dotted paths, and
decimal array indices.
Server-variable entries require string defaults and, when present, arrays of
string enum values.
Selection preserves template text without substituting variables, inserting a
default server or opening a connection. The publisher does not require distinct
enum values or state a default-membership rule here; selection does not add
either restriction.
Method tags can use caller-authorized references, with the same containing-source
base and failure behavior as descriptor references. Resolved tags require
nonempty name strings and valid description types. Method and tag `externalDocs`
values require objects with URL strings and optional descriptions; documentation
URLs are syntax-checked but not retrieved.
Malformed metadata in a later method prevents an earlier selection.

OpenRPC links are resolved as declarations, not executed. A supplied `method`
must name exactly one occurrence in the complete resolved `methods` array;
matching is case-sensitive and does not use a URL or operation selector.
Links can target later methods or form cycles without recursive invocation.
A missing or ambiguous linked method invalidates selection, even if a different
method matched the caller's selector. Link Object references use the containing
source's base URI and caller policy. A supplied Link `params` value must be an
object map. Returned methods retain their original link references, names
and parameter values; runtime expressions in link parameters remain data.

Link server overrides reuse the method-server checks. Link summary
and description values must be strings. A supplied string-valued link `name`
cannot be empty. The [OpenRPC 1.4.1 schema](https://raw.githubusercontent.com/open-rpc/spec/v1.4.1/spec/1.4/schema.json)
does not constrain that member's type. A link can omit `method`; selection
does not infer a target from its name, parameters or server. This does not
validate parameter expressions against the target schema or execute a linked
method.

OpenRPC example pairings require a nonempty name string and a `params` array.
Supplied parameter and result examples require nonempty name strings and
embedded `value` members. JSON null is a value, not an absent member. Pairing
descriptions and example summaries/descriptions retain their string types. An
omitted example result remains absent as a notification example. The
[OpenRPC 1.4.1 schema](https://raw.githubusercontent.com/open-rpc/spec/v1.4.1/spec/1.4/schema.json)
requires `value` and describes `value` and `externalValue` as mutually
exclusive, but does not define `externalValue` as a property or forbid
additional properties.
[Earlier OpenRPC text](https://github.com/open-rpc/spec/blob/v1.4.1/spec/1.3/spec.md#example-object)
describes `externalValue` as an alternative. The selector requires `value`,
rejects `externalValue` alongside it and never retrieves external examples.
The discrepancy remains unresolved.

Pairing and Example references use their actual containing document's base URI
and the shared caller-controlled retrieval budgets. Required reference failures
and malformed examples in later methods prevent selection. Literal values,
including objects with `$ref` members, are data rather than imports. The native
method retains its example references and values. These structural checks do
not validate example values against parameter/result schemas or execute requests.

For `AvroProtocol/1.12.0`, `#operations/GetUser` selects the exact `GetUser`
member of `messages`. An absent or empty `messages` object has no selectable
operations; an Avro data schema without a protocol declaration is rejected.
The returned object preserves the native request, response, declared errors and
one-way flag. Each declared error names an error type; inline error schemas
are not accepted in the `errors` array. A one-way message requires a null
response and no declared errors.
`AvroMessageNamespace` gives the message's enclosing namespace. An empty string
denotes Avro's null namespace. The value is null for other formats and failed
selections. A named schema can introduce a different namespace for its contents.
Protocol names follow Avro fullname syntax; a qualified
name supplies its own namespace. A `types` array contains named record, error,
enum or fixed declarations with unique effective fullnames. Qualified type names
likewise override a supplied namespace; unqualified names inherit it. Names that
differ only in case remain distinct.
Within each named type, aliases are compared after resolving relative spellings
against its effective namespace. `Old` and `example.Old` therefore collide on
`example.Current`; `old` and `other.Old` remain distinct. Alias text is retained,
including strings that are not valid names, as permitted by Avro 1.12.
Resolved aliases and canonical names cannot belong to different named types,
regardless of declaration order. These ownership checks cover all protocol
types and named schemas embedded in messages, including unselected messages;
conflicts report `avro.alias` at the conflicting declaration. Namespace and
case distinctions remain significant, and aliases still do not resolve authored
type references. Within each record or anonymous request, field names and
aliases likewise require unique ownership. Aliases are compared as authored
strings, without namespace expansion; unrelated records and requests can reuse
them. A field can retain its own name as an alias. Repeated aliases on one
field report `schema.duplicate`; conflicts between fields report `avro.alias`.
Alias-based protocol evolution remains outside this implementation.
Request parameters follow the anonymous-record field form: each is an object
with a valid, unique field name and a type schema value. Optional documentation
is a string, `order` is `ascending`, `descending` or `ignore`, and aliases are
an array of strings. Parameter defaults and native schema values are preserved,
not inferred or rewritten. Malformed declarations in another message prevent
selection even after an exact match.

The shared Avro parser binds all protocol named types and message schemas in
declaration order. Forward references fail; a record can refer to itself after
its name is declared. Request lists use anonymous-record field rules, and named
schemas declared within them remain visible to later declarations. Response and
error schemas use the same namespace rules. Declared errors must resolve to
distinct error definitions, not ordinary records or the implicit system-error
string branch. Unused malformed types and invalid later message schemas prevent
selection; an unknown message does not bypass schema checks.

Field defaults are checked against the bound schema, including nested records,
containers, enum symbols, byte/fixed values and numeric ranges. Avro 1.12 union
defaults use the first matching branch; the existing Avro 1.8.2 and 1.11.0 data
schema profiles retain their first-branch rule. Recursive default expansion and
schema work use finite shared budgets. Enum definition defaults must name a
declared symbol. Protocol selection reads logical-type schemas through their
underlying Avro wire types, as permitted by the
[Avro 1.12 logical-type rules](https://avro.apache.org/docs/1.12.0/specification/#logical-types).
Authored annotations remain unchanged, including unknown names and invalid
logical parameters; they cannot bypass underlying schema or default checks.
This does not convert values to UUIDs, dates or decimals or compare logical
types. The Avro 1.8.2/1.11.0 data-schema validation and compatibility profiles
now use underlying wire types for logical annotations, including
unknown names. Underlying default and directional compatibility checks still
apply. Valid decimal annotations on bytes/fixed declarations also retain
precision and scale for compatibility: both must match when both schemas are
valid decimals. Invalid annotations fall back to underlying types. Fixed
capacity uses exact, budgeted integer arithmetic; bytes precision does not
depend on the host decimal range. Exhausted reservations remain unchecked. Neither
profile supplies native logical values or rewrites authored annotations.
Named types remain in the caller's original protocol;
selection does not inline them or synthesize the implicit system-error branch.
Avro JSON metadata, including a member named `$ref`, never triggers dependency
acquisition. Complete logical-type support and full protocol qualification
remain open. `SupportsApiDocumentValidation` remains false.

For `AvroIDL/1.12.0`, `text/plain` protocol documents are parsed into a
protocol-shaped intermediate representation for the same schema and message
checks. Operation selection uses the exact protocol message name. `idl`,
`protocol` and `schema` imports are acquired only through the caller's
dependency resolver. Relative imports require an absolute document URI.
Relative imports resolve against the containing IDL document's directory
before the callback runs. An import that keeps its authority retains user
information and any IPv6 zone identifier in the resolver URI.
Imported schema graphs are checked in source declaration order, while the
intermediate protocol's `types` array contains named declarations. A shared
import contributes each declaration once.

IDL identifier parts use Unicode 15.0.0 `XID_Start` and `XID_Continue`,
including supplementary characters. A leading underscore remains accepted.
Backtick-escaped parts use the same rules. Custom annotation names preserve
authored code points without normalization. Avro schema, message and field
names still follow the ASCII Avro naming rules. Characters added after Unicode
15.0 are not recognized as identifier characters. Identifier scanning
consumes the shared work budget.

A protocol's imports belong inside its body. A schema-only import may start
with an optional namespace followed by an optional main schema, then its
imports and named schemas. Resolution happens during parsing, so a callback
can run before a later syntax error is reported. Fixed declarations and enum
defaults require semicolons. Record, error and protocol declarations, and
enums without a default, do not accept them. An unquoted `U+001A` ends the
file at a token boundary. Later source is ignored, but an unfinished
declaration is invalid.

Repeated annotations, annotations on structural members or union types,
conflicts with generated properties and enum symbol annotations return
`Unsupported`. A `logicalType`, `precision` or `scale` annotation matching
the generated value is accepted. A floating value such as `4.0` conflicts with
a generated integer precision or scale. This result identifies a representation
the parser does not support, not necessarily invalid IDL.

IDL literals accept decimal, octal and hexadecimal integers, finite decimal
and hexadecimal floating-point values, and string escapes for Unicode, octal
values, quotes, backslashes, `\n`, `\r`, `\b`, `\f` and `\t`. Integer
literals in custom annotations and finite floating-point defaults can exceed
the signed 64-bit range. The generated JSON retains their exact integer values.
Defaults for `int` and `long` must fit their declared ranges. A generated
number is limited to 1,024 characters, including its sign. The result is
`Indeterminate` when that limit or the available conversion work is exceeded.
Floating literals retain their floating JSON form, so `1.0` is not an integer
default. `NaN`, infinities and floating-point literal overflow return
`Unsupported` because protocol JSON cannot represent them as numeric values.

An IDL union-typed field or parameter default must match the first branch. The
`?` shorthand orders `null` according to the default. Imported Avro Protocol
and Schema JSON retain the Avro 1.12 first-matching-branch rule.

An imported message retains its defining protocol's namespace, even when that
namespace differs from the root protocol. Use `AvroMessageNamespace` to interpret
the selected message's unqualified type references. The selected JSON alone does
not carry that enclosing namespace. `DocumentPath` points into the intermediate
representation, not to a location in the IDL source. Direct IDL validation uses
the same checks. This supports IDL message selection and validation, but does not
establish complete grammar coverage, full API document validation or evolution
comparison.

For `Smithy/2.0` with `application/json`, `#operations/example%23Get` selects
the exact `example#Get` operation shape in a
[Smithy JSON AST](https://smithy.io/2.0/spec/json-ast.html) whose `smithy` value
is `"2"` or `"2.0"`. Shape IDs are case-sensitive; conflicting declarations
that differ only in case are rejected. A data, service or resource shape is
not an operation. The result owns the native operation JSON, retaining its
input, output, errors and trait values without inferring an endpoint or binding.

The caller supplies an already assembled AST. Selection checks the operation's
transitive data and custom-trait shape references, including recursive types,
with a 64-edge traversal depth limit and the shared parser/work budgets.
Within that closure, list/map cycles must pass through a structure or union,
and structures and unions must permit a finite value. Container-only cycles,
required structure cycles and unions with no terminating alternative report
`Invalid` with `document.recursion`. Optional structure members, empty containers
and terminating union alternatives allow recursion. These checks do not inspect
unreachable shape definitions for recursive validity.

Enum and intEnum members must target `smithy.api#Unit`. Enum values are unique
nonempty strings and default to the member name when `enumValue` is absent. An
explicit empty string is invalid; whitespace alone remains a nonempty value.
The `enumValue` trait is valid only on enum or intEnum members, not on their root
shapes, other members or operation input/output references. IntEnum
members require unique signed 32-bit integer values; two members assigned
numerically equal values such as `1` and `1.0` are rejected as aliases.
Enum member naming recommendations do not reject otherwise valid identifiers.
Selection preserves the operation JSON rather than inserting implicit enum
values into it. Map keys can target string shapes or enum specializations;
intEnum, aggregate and trait-definition shapes are not valid map key types.

Missing required shapes report `Indeterminate`, not a successful partial result.
Mixins and `apply` entries report `Unsupported`; this resolver does not merge
model files or parse IDL. Smithy shape IDs are not retrieval URLs and never
invoke the document dependency callback. Trait payloads remain node values;
a payload member named `target` or `$ref` is not an import.

Reached operation input, output and error references permit only `target`.
Aggregate member definitions permit `target` and optional `traits`; other
properties are rejected. Traits belong to the referenced shape or to an
aggregate member, not to an operation's reference object, even when the
authored trait map is empty. Error-reference diagnostics identify the array
occurrence. These property checks do not inspect unrelated references or
interpret literal trait payloads as shape references.

The implicit prelude support covers `Blob`, `Boolean`, `Document`, `String`,
`Byte`, `Short`, `Integer`, `Long`, `Float`, `Double`, `BigInteger`,
`BigDecimal`, `Timestamp`, `Unit`, `PrimitiveBoolean`, `PrimitiveByte`,
`PrimitiveShort`, `PrimitiveInteger`, `PrimitiveLong`, `PrimitiveFloat`,
`PrimitiveDouble`, and the traits
`error`, `documentation`, `required`, `clientOptional`, `addedDefault`, `sparse`,
`uniqueItems`, `private`, `length`, `range`, `pattern`, `input`, `output`, `readonly`, `idempotent`,
`default`, `enum`, `enumValue`, `deprecated`, `recommended`, `title`, `since`,
`tags`, `internal`, `sensitive`, `unitType`, `examples`, `retryable`,
`idempotencyToken`, `longPoll`, `jsonName`, `timestampFormat` and `trait`
in `smithy.api`. Other required definitions
must be supplied in the AST. These checks do not validate every Smithy shape
constraint, trait value or selector. Full Smithy validation and model assembly
remain unsupported.

Supplied definitions of these prelude data shapes must retain their predefined
kinds within the selected closure. `Unit` cannot acquire members; `unitType`
requires an object annotation on that exact shape, not on another structure
or a member. Global shape-ID checks also reject authored IDs that differ only
in case from a known prelude data-shape ID, even when that implicit definition
is absent from the AST. These checks do not reconcile every prelude trait schema.

Within the selected closure, `documentation` values must be strings and
`error` values must be exactly `client` or `server`. The recognized `required`,
`input`, `output` and `readonly` annotation traits require object values, as do
the structured `idempotent` and `trait` traits. These checks also apply to
reachable member declarations and custom-trait definitions. They do not check
every trait member or applied constraint. Recognized applicability checks
restrict `required` to structure members, `input`/`output`/`error` to structures,
and `readonly`/`idempotent` to operations. Trait definitions must be simple or
aggregate root shapes, not members. Selection rejects `readonly` with
`idempotent`, input/output combinations, input or output with error, and error
with a trait-definition marker. Custom applicability selectors remain unchecked.
Literal members inside trait payloads do not become dependency references.

The `clientOptional` annotation is restricted to structure members.
`addedDefault` requires a structure member with an explicit `default` trait,
including an explicit null override; property order does not affect that check.
`sparse` is restricted to list and map shapes, not their members. Each requires
an object value. These declarations remain in the supplied model without
dependency acquisition. Selection does not generate client types or serialize
instances; `clientOptional` does not suppress validation of an authored default,
and recognizing `sparse` does not validate collection instance values.

The `uniqueItems` annotation requires an object value on a list and conflicts
with `sparse` regardless of property order. Its transitive data-member closure
cannot contain float, double or document shapes, including the implicit
primitive floating types. The check follows structure/union members and nested
list/map members, terminates on repeated targets, and excludes applied trait
definitions and payloads from the data graph. Unmarked lists retain those value
kinds. This checks model eligibility, not equality or uniqueness of instances.
Unrelated lists outside the selected closure remain unchecked.

The `private` annotation requires an object value. Reached data references and
custom-trait applications cannot target a private shape in another namespace.
Namespace comparison is exact; a child namespace does not grant access.
Every reference is checked, including references to an already visited target.
A member's trait application uses its declaring shape's namespace, not the
namespace of the member's target. A private member does not make its target
private, and direct operation selection is not a model reference. Unrelated
references and literal trait values remain outside this check.

The `length` trait checks root and member applicability to string, blob, list
and map targets, including enum string specializations. Its object value must
declare at least one of `min` or `max`; each supplied bound must be an integral
signed-64-bit number, compared without floating-point rounding. Missing target
definitions still report unresolved dependencies. Non-null defaults must meet
their effective bounds: a member's `length` trait supersedes its target's trait,
including omitted bounds. Strings count Unicode scalar values, blobs count
decoded bytes, and the permitted empty list/map defaults have length zero.
Null member overrides are not measured. Instance lengths and unrelated
definitions remain unchecked.

The `range` trait requires a numeric root or member target and at least one
bound. Numeric bounds must fit the target's native range; integral targets,
including intEnum, reject fractional bounds. Comparisons use exact decimal
values, including the finite IEEE-754 limits, without first rounding bounds
to float or double. Numeric defaults must satisfy their effective inclusive
bounds. A member's range replaces its target's entire range; null member
overrides remain valid. Bounds may use JSON-number spellings encoded as strings;
other string spellings and range checks on special floating-point defaults
report `Unsupported`. Instance range validation remains
outside the selected-operation resolver.

The `pattern` trait requires a string value on a string or enum root, or on a
member targeting one. Declarations use the shared bounded ECMA-262 syntax
checker. Malformed supported syntax reports `Invalid`; constructs outside
that subset, including lookaround and back-references, report `Unsupported`.
Patterns are retained without adding anchors. Non-null defaults requiring
pattern matching also report `Unsupported`, even when the pattern appears
simple; the resolver does not substitute .NET regular-expression semantics.
Null member overrides need no matching.

The deprecated `enum` trait remains supported on string roots, not members or
enum shapes. Its nonempty definition array requires nonempty, exact-case unique
values. Names must be unique ASCII identifiers and either present on every
definition or absent from every definition. Documentation, tags and deprecation
fields retain their declared types; tags may be empty arrays but each tag must
be a nonempty string. Non-null authored defaults must match a declared value,
and applicable length checks still apply. Null member overrides remain valid.
The resolver retains the original trait representation without migrating it
to enum shapes or generating client behavior.

The `deprecated` trait accepts an object on roots and members, with optional
string `message` and `since` fields. The `since` text is not parsed as a date or
version. The `recommended` trait accepts an object only on structure members,
with an optional string `reason`, and conflicts with `required` regardless of
property order. These annotations do not change default validation or generate
client warnings. Reached uses of `box` report `Invalid` because Smithy 2.0
forbids that trait; unrelated definitions and literal metadata are not scanned.

The `title` and `since` traits require strings; `tags` requires an array of
strings and permits empty or repeated tag values. The `internal` annotation
requires an object on roots or members. The `sensitive` annotation requires an
object on a data root, not a service, operation, resource or member. These
checks retain authored metadata without filtering shapes, generating client
behavior or modifying default validation. Diagnostics do not include sensitive
default values.

Reachable trait definitions require a string `selector`, when supplied, and
restrict `structurallyExclusive` to `member` or `target`. After schema-closure
checks, custom applications evaluate type-token selectors and their supported
sequence/`:test`/`:not` compositions against the actual root or member shape.
Explicit `enum` and `intEnum` selectors match only their respective root kinds;
the existing `string` and `integer` selectors also match those specializations.
Enum members remain `member` shapes, not their container's type.
Exact trait-existence predicates such as `structure[trait|trait]` are also
supported. Unqualified names resolve only in `smithy.api`; fully qualified trait
IDs match exactly. Presence does not depend on the trait value's truthiness or
collection size. Predicates inspect the application shape's own traits, not its
container, target or literal payload. Trait lookups consume the shared work budget.
Trait predicates also support `?= true` and `?= false` for present and absent
traits, respectively. A present null, false or empty value still exists. These
checks use the selected shape's own traits and compose with the supported
Boolean functions. The operands may be unquoted or single/double-quoted
`true`/`false` values, including comma-separated alternatives. A comparison
matches any alternative, but every operand is parsed before the result is
accepted. Other supported text operands are valid nonmatches rather than
Boolean aliases. The per-comparison ASCII `i` modifier also applies to presence
operands, so `?= TRUE i` tests presence and `?= FALSE i` tests absence.
Presence never renders the left payload as text: nulls, numeric nodes and
non-ASCII strings still exist. Unsupported right-hand rendering or folding
remains explicit even after an earlier alternative matches.
Literal object properties can be selected with additional `|name` segments.
Trait names and property names may use single or double quotes; quoted names
cannot be empty or contain backslashes or control characters below U+0020.
Names match exactly without Unicode normalization or JSON Pointer decoding.
Missing properties and descent through scalars or arrays yield absence; a
property containing null still exists. Unquoted numeric path segments use their
exact authored spelling as object keys: `|1e2` selects `"1e2"`, not `"100"`,
and `|0` never indexes an array. This also applies to scoped context paths and
properties forwarded through projections. These segments follow
[`SelectorPathSegment`](https://smithy.io/2.0/spec/selectors.html#grammar-token-selectors-SelectorPathSegment);
they are property names, so the 256-character arithmetic comparison limit does
not apply. Scanning and object lookup still consume the shared work budget.
Function properties other than `(keys)`, `(values)`, projection `(first)` and
the `(length)` checks below remain unsupported. Property scans consume the
shared work budget.
Trait and nested-property predicates also support `>`, `>=`, `<` and `<=`.
Both sides must contain Smithy number spellings, either as numbers or strings;
other node kinds, missing properties and nonnumeric strings do not match.
Comparisons use exact decimal values and accept comma-separated alternatives.
Every operand is parsed, including alternatives after an earlier match.
The optional `i` token is accepted after numeric comparisons without changing
their arithmetic or converting nonnumeric text into a number.
Numeric spellings are limited to 256 characters, and parsing and comparison
consume the shared work budget. Existing document-ingestion limits still apply
to numeric JSON tokens.
String predicates support `=`, `!=`, `^=`, `$=` and `*=` with ordinal,
case-sensitive matching and comma-separated alternatives. Strings retain their
decoded text; Booleans compare as `true` or `false`. Present nulls and
aggregates compare as empty strings, but absent attributes never match any of
these operators, including `!=`. Quoted numeric text is compared literally.
For these five operators, canonical integer JSON values and unquoted operands
compare as exact decimal text, up to 256 source characters. Fractional and
exponent spellings, and negative zero, remain unsupported as numeric text.
Empty quoted operands remain unsupported. The `i` modifier enables
case-insensitive string comparison when every operand and the selected value
contain only ASCII characters. Non-ASCII case folding remains unsupported,
including an operand after an earlier match or on an absent attribute. Trait
and property names retain exact matching. Character checks and text comparisons
consume the shared work budget.
The `(length)` property counts array items and object entries, including null
values. Empty aggregates have a present length of zero. Numeric comparisons
and presence checks can use the result; further property access yields absence.
Object-entry counting consumes the shared work budget. Computed lengths and
trait counts use invariant decimal digits with the supported string comparators;
numeric operands for those comparators still require quotes. String length
counts decoded Unicode scalar values, including escaped controls and zero-length
strings, and consumes the shared work budget. A supplementary character counts
once; combining marks and zero-width joiners each count separately. Counting
does not normalize text or count grapheme clusters. This applies to node values,
projected object keys and scoped text values without enabling Unicode case
folding. A quoted `'(length)'`
is a literal object key, not a function property.
The trait attribute also supports `[trait|(length)]`, which counts every trait
applied directly to the selected shape, regardless of its payload value.
An omitted or empty traits object has a present count of zero. Container and
target traits are not inherited. Counting uses the same work budget as node
object lengths; malformed traits objects remain invalid, and unknown implicit
prelude trait sets remain unsupported.
The bare `[trait]` attribute exposes the trait collection itself. It is present
even when the shape omits its traits object. The collection compares as an
empty string with string comparators and has no numeric representation;
`[trait|name]` still tests an individual trait. Malformed traits objects remain
invalid, and unmaterialized implicit prelude shapes remain unsupported.
The `(keys)` and `(values)` properties create projections. Trait keys expose
absolute trait identities, including their namespace/name parts; object-node
keys expose literal text without interpreting punctuation. Values expose each
object entry or array item, including nulls. Further properties apply to every
projected value, and nested projections flatten their results. Missing paths
contribute no values. A projection exists only when it has a value; empty
projections never match string or numeric comparisons. Supported comparisons
match any projected value against any operand, so `!=` does not mean that every
value differs. Every value is checked before accepting a match; unsupported
numeric rendering or non-ASCII folding in a later value still reports
`Unsupported`. Expansion and comparison consume the shared work budget.
The projection `(first)` property extracts one value from the flattened results.
An empty projection yields absence; a singleton retains its node or identity
type. Projections are unordered, so selectors must not depend on which value is
returned when more than one exists. Use `(first)` when the projection is known
to contain a single value. Subsequent property access applies to the extracted
value, not the former projection. Expansion still consumes the shared work
budget before extraction. Projection set operators and named scoped
selectors remain unsupported.
The `id` attribute exposes the selected shape's absolute identity. Its
`namespace`, `name` and `member` properties return the corresponding text;
`member` is absent on a root shape. `(length)` counts the full identity or a
selected part, and further descent through text or a computed count yields
absence. String, numeric and presence comparisons use the same rules as other
supported attributes. Application selectors inspect the annotated root or
member; `idRef` selectors inspect the referenced identity, including known
implicit prelude shapes. Identity lookup neither traverses the referenced shape
nor acquires it as a document. Property scans and comparisons consume the shared
work budget.
The `service` attribute exists only on a selected service shape and compares as
that service's absolute identity. Its `id` property supports the identity
properties above; `version` exposes the authored string with the supported text,
numeric and length comparisons. Missing versions yield absence, while supplied
non-string versions are invalid when accessed. On other roots and on members,
the attribute and its properties are absent. These selector checks do not
validate the service model or its operation/resource closure.
A member is not matched as its target or container type. An omitted selector
permits every shape; each reached application is checked independently.
Type mismatches are invalid. Other selector expressions report `Unsupported`
at the application, while unapplied definitions retain declaration-only checks.
General selector evaluation remains open.
The `:in` function accepts exactly one supported same-shape selector. It yields
the current shape only when the argument yields that shape; nested type,
attribute and Boolean predicates use the selected root or member identity.
This does not implement model-wide membership. Arguments requiring variables,
`:root` or graph traversal report `Unsupported`, including inside an otherwise
matching branch. Nesting and repeated predicate evaluation consume the existing
depth and work budgets.
Unknown function names yield no shapes when their arguments use supported
selector syntax. Arguments are parsed but not evaluated, so trait lookups,
comparison values and service versions do not affect that result. Empty,
malformed or unsupported arguments still report `Unsupported`; parse-only
nesting and token scanning retain the shared limits. Recognized but
unimplemented functions such as `:root`, `:recursive` and `:topdown` remain
unsupported, and the optional deprecated `:each` alias is not implemented.
Shape-scoped assertions use `[@: @{path} comparator literal]`, with `&&`
joining comparisons against the same selected shape. Each path starts with
`id`, `trait` or `service` and supports the properties described above.
Literal alternatives, presence checks, numeric comparisons and per-assertion
ASCII `i` modifiers retain their ordinary attribute semantics. Every assertion
is parsed and checked, including after a false assertion; unknown functions
parse these assertions without evaluating them. Assertion scans and
comparisons consume the shared work budget.
The left operand can also be quoted text, an unquoted Boolean or a root shape
ID, for example `[@: '10' > 9 && true ?= true]`. These are present text values;
quoted numeric text uses the same exact numeric comparison and 256-character
limit as attribute values. Scoped numeric comparisons also accept unquoted
numeric left operands, including negative values, fractions and exponents;
`[@: 9007199254740993 > 9007199254740992]` compares exactly without binary
floating-point rounding. Named and projected scopes retain their context rules,
and every reached numeric left operand has the same 256-character source limit.
Literal text has no property path. Numeric-to-string rendering for unquoted
numbers and empty quoted text remain unsupported.
String and numeric comparisons also accept right-hand context paths, such as
`[@: @{id} = @{service|id}]`, mixed with literal alternatives. Both sides use
the same attribute properties, including `(keys)`, `(values)` and projection
`(first)`. A comparison matches any left value against any right value;
`!=` also uses this any-pair rule. An absent value or empty projection supplies
no pairs and does not match. Every right-hand value is checked, including
alternatives after a match and values compared against an absent left side.
Numeric JSON values remain unsupported in string comparisons; numeric
comparisons retain exact decimal values and numeric limits on both sides.
Unknown functions parse context paths without accessing their values.
Presence comparisons also accept right-hand context paths and literal Boolean
alternatives. Exact text `true` tests for presence, and `false` tests for absence;
other context text does not match. A missing right value or empty right
projection supplies no alternatives, so it cannot make an absence check match.
Every supplied context value is checked, even after a matching Boolean
alternative or when the left side is absent. Numeric JSON rendering remains
unsupported on the right, and ASCII folding checks every right-hand text value.
Unscoped `{<}` and `{<<}` forms accept literal alternatives but do not match:
their right-hand operands are not projections. They still check every supplied
value, including rendering and ASCII folding, rather than treating a literal as
a singleton projection. Context paths on the right require a scoped assertion.
Named scopes resolve an attribute once, then evaluate relative context paths
against that value; for example, `[@trait|example#Custom: @{min} < @{max}]`.
This also applies to the `id` and `service` attributes and trait-key identities.
For projected scopes, every flattened element is checked independently, and
one element must satisfy all `&&` assertions. Values from different elements
cannot satisfy separate assertions in the same scope. An absent scope or empty
projection never matches, even when its assertions contain only literals or
absence checks. Its assertion syntax is still parsed. Later elements remain
subject to unsupported-value checks and shared numeric/work limits after an
earlier element matches. Unknown functions parse named scopes without resolving
their values.
Scoped `{<}` and `{<<}` comparisons test projection subset and proper-subset
membership using the same string representations. Both operands must be
projections, including when either is empty or contains one value. A missing
attribute or a scalar passed to `(values)` is not an empty projection;
forwarding a missing property through an existing projection preserves its
projection type. `(first)` removes that type. Comparisons ignore order and
duplicate values. A proper subset must also omit at least one value found in
the right projection. Comma-separated alternatives and ASCII `i` retain their
ordinary matching rules, and every operand is checked before a result is
accepted. Membership comparisons consume the shared work budget.
`{=}` and `{!=}` remain unsupported: the publisher's `{=}` table describes
one-way containment while the surrounding text calls it equality.

After schema-closure checks, each custom trait application is checked against
its declared node types. Scalar checks cover Boolean/string values, base64
blobs and exact numeric type bounds, including supported string-encoded large
numbers and special floating-point values. String timestamps use the existing
UTC validator; leap seconds and nonzero sub-millisecond fractions remain
unsupported. Numeric timestamps share the default validator's exact epoch-second
range for years 0001 through 9999 and millisecond resolution. These checks also
apply to nested implicit `Timestamp` targets; equivalent numeric spellings retain
their authored representation. Document values remain arbitrary JSON, including null.
Lists and maps recursively check their values, with null entries permitted by
`sparse` or document targets. Structures reject undeclared members and require
all required members; unions require exactly one declared member. Optional
omissions remain omitted. Validation checks every reached application,
including members, without interpreting payload strings as shape references.
Effective `length` and `range` constraints are checked on custom application
values, including nested members and decoded map keys. A member constraint
replaces the corresponding target constraint rather than intersecting with it;
omitted bounds do not inherit target bounds. Length counts Unicode scalar values
for strings, decoded bytes for blobs and entries for collections. Range checks
use exact inclusive numeric comparisons, including string-encoded large numbers.
Pattern matching and range checks on special floating-point strings report
`Unsupported`; optional members that are absent need no value evaluation.
Lists marked `uniqueItems` reject equal custom trait values using the declared
member type. Numbers compare by exact mathematical value, blobs by decoded bytes
and timestamps by instant, including numeric/string equivalents. Nested lists
retain order; maps ignore entry order. Structures compare the same supplied
members, and unions compare the selected member and its value. Omitted defaults
remain omitted, so they do not equal an explicitly supplied member. Sparse nulls
in nested collections compare as nulls. Comparisons consume the shared work and
depth budgets; exhaustion reports `Indeterminate`, without returning an operation.
Ordinary lists and arbitrary document values are not uniqueness-checked.
The deprecated string `enum` constraint checks exact, case-sensitive membership
on custom values, including nested values and decoded map keys before sparse
null values are skipped. It shares the default-value membership check and does
not insert omitted members. These are legacy fixed-set constraint checks;
native `enum`/`intEnum` membership remains unvalidated.

The `conflicts` property must be an array of absolute root trait IDs. A custom
trait cannot coexist on the same shape with any trait named in that array,
regardless of property order or whether the other trait declares a reciprocal
conflict. This also applies to members and reachable trait definitions.
Matching is case-sensitive. An unknown conflict ID does not require a definition
unless that trait is actually applied; conflict declarations are not imports.
When supplied, `breakingChanges` must be a nonempty array of rule objects.
Each rule requires an exact `change` value: `add`, `remove`, `update`, `any`
or `presence`. Optional `severity` values are `ERROR`, `DANGER`, `WARNING`
or `NOTE`; optional messages must be strings. Optional paths must use RFC 6901
JSON Pointer syntax, including valid tilde escapes. Omissions remain authored
omissions; selection does not insert severity or path defaults. These checks do
not resolve paths against trait schemas or compare model versions. Complete
trait-member validation and semantic diff processing remain open.

Structural exclusivity is checked separately for each reachable structure and
trait ID. With `member`, at most one member can directly carry that trait.
With `target`, at most one member can target a shape carrying that trait;
two members targeting the same marked shape still violate the rule. Different
traits can select different members, and the same trait can select one member
in each of several structures. Direct member markings and target markings are
not interchangeable. These checks include reachable structure-valued trait
definitions, but do not constrain union alternatives or inspect unrelated
structures outside the selected closure.

For each input/output-marked structure reached by the selected operation, the
resolver checks references across all recognized JSON AST shape kinds. Only
the matching input or output slot of one operation can reference that structure.
A second operation, another slot, an ordinary data member or a service/resource
reference invalidates selection. This includes references from otherwise
unvisited shapes; declarations are not ignored merely because they occur after
the selected operation. Applied trait IDs are references, but literal trait
values, model metadata and service rename entries do not add reference edges.
Unmarked structures can be shared. These usage checks do not validate unrelated
shape constraints or specialize structures outside the selected closure.

For the structured `idempotent` trait, `exists` and `notFound` cannot both be
present. Each supplied property must be an array of absolute root shape IDs,
and each ID must exactly match an entry in that operation's own `errors` list.
A common service error alone does not satisfy this rule. The normal dependency
checks still require each declared error to resolve to an error-marked structure.
Empty hint arrays are valid without an `errors` list and retain their native
meaning; the resolver neither inserts error declarations nor executes retries.

The `retryable` trait requires an object value on an error-marked structure.
Its optional `throttling` property must be Boolean. Both client and server
errors can carry that annotation. The `idempotencyToken` annotation requires
an object value on a structure member targeting a string, including an enum
string specialization. A structure can mark at most one member as a token;
separate nested structures retain their own limit. An unmarked member sharing
the same string target does not inherit the annotation. Missing target
definitions still report unresolved dependencies. These checks do not generate
tokens, discard replayed requests or implement client retry policy. A token
on a nested structure remains valid model metadata, but does not become a
top-level operation token.

The `longPoll` trait requires an object value on an operation and a numeric
`timeoutMillis` between 1 and 2,147,483,647 inclusive. The timeout must be
mathematically integral; decimal and exponent spellings are compared exactly
without rounding. The required-member rule follows the publisher's trait table
and prelude, rather than its parameterless example. Missing, null and
string-encoded timeouts are invalid. Selection preserves the declaration
without setting client timeouts, waiting for responses or overriding user
request configuration.

The `streaming` annotation requires an object value on a blob or union.
Streaming union alternatives must target structures, including error structures.
A streaming target can occur only in a top-level operation input or output
structure, with at most one streaming member per structure. A member targeting
a streaming blob must explicitly carry `required` or `default`; a root blob
default alone does not satisfy this rule. Structures containing streaming
members cannot themselves be targeted by aggregate members. For reached
streaming shapes, these placement checks also inspect otherwise unvisited data
references in recognized AST member positions. Literal trait values are not
references, and unrelated streaming definitions are not validated.

The object-valued `requiresLength` annotation applies only to streaming blobs.
Those blobs can occur only in operation inputs; a structure reused as an output
is therefore invalid. The operation-only `requestCompression` trait requires
an object with a nonempty `encodings` array. Every entry must be a
case-insensitive `gzip` string; authored casing, order and repeated entries
are preserved. Compression cannot be declared when an input member targets
a streaming blob marked `requiresLength`. Selection does not compress requests
or calculate lengths. Service/protocol-specific HTTP payload bindings and
stream execution remain outside these checks.

The `eventPayload` and `eventHeader` annotations require object values on
structure members. A payload member must target a blob, string, structure or
union. A header member must target a Boolean, byte, short, integer, long,
blob, string or timestamp. String and integer eligibility includes their enum
specializations. Unresolved target definitions remain unresolved dependencies.
The two annotations conflict on the same member, regardless of property order.
A structure can mark at most one explicit payload member; every other member
must then carry `eventHeader`. Separate event structures have independent
limits. Without an explicit payload annotation, multiple headers and unmarked
payload members remain valid. Checks apply to reached structure declarations,
including structures outside an event stream, without serializing events or
choosing a framing protocol. Literal example content and unrelated event
definitions remain outside the selected closure.

The `auth` trait requires an ordered array of unique absolute scheme IDs on
operations. Empty arrays remain valid, and selection preserves authored order.
The four implicit HTTP schemes (`httpBasicAuth`, `httpDigestAuth`,
`httpBearerAuth` and `httpApiKeyAuth`) are recognized without supplied
definitions. Explicit scheme definitions must carry both `trait` and
`authDefinition`; the latter requires a root trait definition and an object
annotation. The scheme's own value schema need not be a structure.
Its optional `traits` array identifies required trait definitions. Those
definitions and their schema dependencies are traversed with the existing
private-access checks. Repeated entries in this dependency array are not
prohibited.

Missing scheme or required-trait definitions remain unresolved without network
acquisition. This includes implicit required traits not yet represented by the
resolver's prelude registry. Selection does not establish that schemes are
applied to every enclosing service, compute inherited authentication priorities
or validate complete custom trait application schemas.

Reached `protocolDefinition` declarations likewise accept any root trait
definition and require object annotations. Their optional `traits` array
identifies required trait definitions, with the same dependency traversal and no
uniqueness restriction.
The optional `noInlineDocumentSupport` property requires a Boolean value.
Operation selection does not infer a service's protocol from these declarations
or enforce that protocol's service-wide prohibition on document shapes. Those
checks require the enclosing service closure and remain unvalidated.

Reached `suppress` annotations require arrays of nonempty event ID strings.
Empty arrays, duplicate IDs and authored ordering are preserved; event IDs do
not become shape dependencies. These declaration checks do not suppress
structural errors or unresolved dependencies. Execution of configurable
validators, hierarchical warning suppression and metadata severity overrides
remain unvalidated.

Reached `idRef` declarations require string shapes or members targeting strings,
including enum specializations. Values must be objects; optional `selector` and
`errorMessage` fields must be strings, and `failWhenMissing` must be Boolean.
Missing schema target definitions remain unresolved. Custom trait values now
check absolute root/member ID syntax and exact-case presence in the assembled
model. `failWhenMissing: true` rejects absent targets; omitted or false permits
absence. Member `idRef` declarations replace the whole target declaration.
Checks include nested values and decoded map keys before sparse null values are
skipped. A reference does not add the identified shape to the schema traversal
or trigger acquisition. When a required target is missing or a found target
fails its supported selector, the diagnostic detail uses the effective
`errorMessage` verbatim, including an explicitly empty string, as defined by the
[Smithy idRef trait](https://smithy.io/2.0/spec/constraint-traits.html#idref-trait).
Codes and paths remain stable. Member overrides do not inherit an omitted
target-level message. Invalid ID syntax and unsupported assembly or selector
evaluation retain their own diagnostics. These are caller-supplied diagnostic
strings, not templates or instructions; consumers must treat them as untrusted
text when displaying or logging them.

An omitted selector or `*` matches every found target. Single type tokens from
the publisher's selector table also match declared types, including `number`,
`simpleType`, `aggregateType`, `dataType`, `serviceType` and the `collection`/`set`
aliases for lists. `string` includes enum specializations and `integer` includes
intEnum specializations. A member ID matches `member`, not the member's target
type. Surrounding ASCII whitespace is ignored; names remain case-sensitive.
A type mismatch is invalid; an optional absent target does not require evaluation.
Type-token sequences intersect their predicates. Type-only `:test` predicates
match when any argument matches, and `:not` requires exactly one argument and
negates its result. These functions can nest and compose with type tokens.
The `:in` function also accepts a single supported same-shape predicate, with
the same boundaries described for application selectors above.
The `:is` function unions results from supported same-shape predicates, including
trait-existence checks, and can compose with sequences or negation. Graph-yielding
branches remain unsupported; they are not treated as Boolean tests on the
starting shape. The deprecated optional `:each` alias is not implemented.
The evaluator checks the entire supported expression before returning a result;
unsupported attribute operations, graph traversal or functions do
not become matches through a true branch or a negated false branch. Empty arguments and partially
parsed expressions report `Unsupported`. Nesting and token scanning consume the
shared depth and work budgets.
Exact `[trait|name]` predicates use the referenced root or member's own trait
object, with the same namespace and presence rules as application selectors.
Trait predicates on unmaterialized implicit prelude targets report `Unsupported`;
the supported type table does not establish their complete trait sets.
Well-formed relative IDs report `Unsupported` because this selector does not
perform IDL assembly. Required references to implicit
prelude shapes outside the supported prelude table also report `Unsupported`,
rather than claiming those shapes are absent. General selector syntax and
evaluation remain unvalidated.

Reached `traitValidators` declarations require trait-definition targets and
objects keyed by nonempty event IDs. Each rule requires a string `selector`;
optional `message` values must be strings and explicit `severity` values must
be `ERROR`, `DANGER`, `WARNING` or `NOTE`. Non-structure trait definitions are
eligible. Selection preserves declarations without executing selectors or
emitting configured validation events. Selector syntax and execution remain
unvalidated; event IDs, selectors and messages do not create dependencies.

The operation-only `optionalAuth` annotation requires an object value.
Selection preserves that declaration without copying enclosing-service schemes,
inferring an empty `auth` list or changing authentication behavior. Supporting
both authenticated and unauthenticated invocation is distinct from disabling
authentication. Effective service authentication and runtime enforcement remain
outside this selector.

The `unstable` trait requires an object on reached shapes and members.
Its optional `featureId` must be a string of at most 100 Unicode scalar values;
supplementary characters count once and combining characters are not normalized.
An omitted feature ID remains valid. Feature IDs are metadata, not shape
references, and do not trigger acquisition.

These are local declaration checks. Selection does not establish that each
feature ID appears in every enclosing service's `unstableFeatures` map,
generate preview warnings or relax model-diff rules. Full preview-feature
validation remains pending.

The operation-only `endpoint` trait requires an object with a string
`hostPrefix`. Prefix literals follow the RFC 3986 registered-name grammar,
without schemes, user information or ports. Labels must have distinct valid
member names and cannot be adjacent. Each label requires an exact-name
top-level input member marked with both `required` and the object-valued
`hostLabel` annotation, targeting a string or enum specialization. The
recommendation that a labeled prefix end in a period is not enforced as a
mandatory rule.

Host labels do not conflict with HTTP message bindings; one member can supply
both a host label and an HTTP header. Extra host-label annotations and
annotations on nested or output members do not become template dependencies.
Selection preserves the authored prefix without expanding it, resolving hosts
or changing protocol serialization. Runtime empty/null label values and the
validity of the final combined endpoint host remain client responsibilities.

The operation-only `httpChecksumRequired` annotation requires an object value,
with or without an accompanying `http` trait. Selection preserves the
declaration without calculating a checksum or inserting a `Content-MD5` header.
Literal example data and annotations on unrelated operations remain outside
the selected closure; the annotation cannot supply missing shape definitions.

The operation-only `http` trait requires an object with string `method` and
`uri` values. Methods remain literal, without an allowlist or inferred safety
traits. An explicit success `code` must be an exact integer from 100 to 999;
the recommended 200-299 range is not mandatory. Selection does not insert the
default code.

URI patterns must use origin-form syntax, without empty path segments,
dot segments, fragments or a trailing `?`. Query literals remain authored,
including percent-encoded characters, but cannot contain labels. Labels must
occupy whole path segments and have distinct names. Each label requires an
exact-name, required top-level input member marked with the object-valued
`httpLabel` annotation; every such input member must also appear in the pattern.
Ordinary labels accept string, numeric, boolean and timestamp targets,
including enum specializations. A pattern can contain at most one greedy
label, which must target a string; selection does not enforce the recommendation
that it be the last label.

The `httpQuery` and `httpHeader` traits require structure members targeting a
string, number, boolean or timestamp, or a list of these types. Query names
must be nonempty and case-sensitively unique within the structure. Header names
must satisfy the HTTP field-name token grammar and be case-insensitively unique.
Discouraged header names such as `Authorization` are not prohibited.

The object-valued `httpQueryParams` annotation requires a map of strings or
lists of strings. The string-valued `httpPrefixHeaders` trait requires a
non-sparse map of strings. Enum specializations retain their string meaning.
Each annotation can appear on only one member per structure. A nonempty header
prefix cannot overlap an explicit header name, compared without regard to case;
an empty prefix is permitted.

The object-valued `httpPayload` annotation accepts any data target and can
appear on only one member per structure. A top-level input payload requires
every sibling member to use a header, header-prefix, query, query-map or label
binding. For top-level outputs and declared errors, sibling bindings are limited
to headers and header prefixes. These sibling rules do not apply to nested
structures. An operation with an `http` trait must bind streaming input and
output members to `httpPayload`; non-HTTP streams do not acquire that requirement.

All seven HTTP message-binding traits conflict pairwise on a single member.
Nested, output and error members do not participate in operation URI matching,
although their annotations must still satisfy declaration rules.
These checks do not compare routes across a service, resolve endpoints,
normalize URI patterns or serialize HTTP messages.

The `httpError` trait requires a numeric signed-32-bit integer on an
error-marked structure. Decimal and exponent spellings are checked exactly,
without rounding. The recommended 400-499 client and 500-599 server ranges
are not mandatory declaration limits; selection does not reject another
integer solely because it falls outside those recommendations.

The object-valued `httpResponseCode` annotation requires a structure member
targeting an integer, including an intEnum specialization. Its containing
structure cannot carry `input`. Unmarked, output and error structures retain
their declared meaning; acceptance does not turn a nested or input-slot member
into an effective response binding. A structure can mark at most one response
code member. The annotation conflicts with `httpLabel`, `httpQuery`,
`httpHeader`, `httpPrefixHeaders`, `httpPayload` and `httpQueryParams` in either
property order. Missing targets still report unresolved dependencies.
These checks do not assign default status codes, emit HTTP responses or
qualify a complete HTTP protocol binding.

The `jsonName` trait requires a string value on a structure or union member.
Explicit names cannot repeat within that structure or union; comparison is
case-sensitive and does not normalize Unicode. Empty strings remain valid
string values. Separate containers can reuse a name. The selector preserves
authored names without renaming model members or generating serialized objects.
These checks do not qualify a protocol's complete property-name mapping.

The `mediaType` trait requires a string on a blob or string root, including
an enum string specialization. Members cannot carry this root-only annotation.
The value must parse as a media type with valid parameter assignments.
Type and subtype names follow RFC 6838's restricted-name grammar and each
contain between 1 and 127 ASCII characters. Wildcards are not media type names;
unregistered names remain permitted without an IANA lookup. Casing and
parameters remain authored metadata. Selection neither validates default
content against the media type nor converts bytes or assigns HTTP headers.

The `xmlName` trait requires a string on a structure or union root, or on a
data member. Its value must follow the publisher's ASCII grammar: each
identifier starts with a letter or underscore and continues with letters,
digits, hyphens or underscores; one optional colon separates a prefix from a
local identifier. Empty names, dots, whitespace and non-ASCII letters are
invalid even when a general XML name parser would accept them.

The object-valued `xmlAttribute` annotation applies only to structure members
targeting Boolean, numeric, string or timestamp shapes, including enum
specializations. It conflicts with `xmlNamespace` on the same member in either
property order. The object-valued `xmlFlattened` annotation applies to structure
or union members targeting lists or maps. Multiple attributes or flattened
members are permitted; these checks do not impose XML-name uniqueness.
Unresolved targets remain unresolved dependencies. Names and annotations stay
in the native model; the resolver does not emit XML or bind namespace prefixes.

The `xmlNamespace` annotation requires an object on data roots or members.
Its required `uri` must be a nonempty, well-formed URI reference. Absolute URIs
and relative references are accepted without retrieval, base resolution or
normalization; XML Namespaces deprecates relative references but does not forbid
them. Explicit HTTP and HTTPS namespace URIs require an authority with a
nonempty host. Raw whitespace and control characters are rejected before URI
parsing; percent-encoded values remain unchanged. Authority checks accept IPv6 and
IPvFuture literals, empty ports and ports containing only ASCII digits of any
length. They reject zone identifiers and other port text. Relative fragments
follow the RFC 3986 fragment grammar rather than `System.Uri`'s narrower
relative-reference handling.
An optional `prefix` must be a nonempty Smithy XML identifier, without a colon.
An operation cannot carry this annotation. Service annotations remain outside
the selected data closure.
These declaration checks do not bind prefixes to `xmlName` values, enforce XML
namespace scopes or retrieve schemas. A namespace URI cannot supply a missing
member target definition.

The `timestampFormat` trait applies to a timestamp root or a member targeting
a timestamp, including list, map-value and union members. Its exact string
value must be `date-time`, `http-date` or `epoch-seconds`. Missing target
definitions still report unresolved dependencies. The annotation controls
protocol serialization; it does not change the default trait's node
representation, so numeric and supported RFC 3339 defaults retain their
existing checks regardless of the authored serialization format. No timestamp
conversion or protocol-default format inference occurs during selection.

The `examples` trait applies only to operations and requires an array of
objects. Each example requires a string `title`; `documentation`, when present,
must also be a string. Empty titles and repeated titles are permitted. An
example cannot define both `output` and `error`, including an explicit null
output. `allowConstraintErrors` requires a Boolean value and an error example,
even when its value is false. An error example must be an object; its optional
`shapeId` must name an error in that operation's own `errors` list. A service
error alone does not establish that binding. Declared errors still undergo
the normal dependency, structure-kind and error-marker checks. The prelude
does not mark `shapeId` as required, so an empty error object remains permitted.
Input, output and error content remain literal document values, including null;
they are neither dependency references nor validated instance examples.

The `externalDocumentation` trait requires a nonempty map on reached roots or
members. Every key must be a nonempty name and every value a nonempty,
well-formed absolute URL. Names are case-sensitive; whitespace-only names are
not trimmed or rejected by an invented naming rule. No HTTP-only scheme
restriction is imposed. URL values reject raw whitespace and control characters
instead of accepting parser-trimmed text; percent escapes remain authored text.
Links retain their authored spelling without retrieval, normalization or generated
documentation. Literal example links and unrelated
declarations remain outside the selected closure, and documentation URLs cannot
supply missing shape definitions.

Defaults are checked on reachable simple, list and map shapes and on structure
members that target those kinds. A default cannot annotate an operation,
structure, union, list/map member or operation reference. Root defaults cannot
be null; an explicit null on an eligible structure member means no default.
When a structure member targets a shape with a root default, the member must
repeat that value or explicitly override it with null. Numeric comparison is
exact, so `1`, `1.0` and `1e0` match. List and map members do not inherit this
repetition requirement.

The implicit primitive prelude types carry the publisher's root defaults:
`PrimitiveBoolean` uses false; `PrimitiveByte`, `PrimitiveShort`,
`PrimitiveInteger`, `PrimitiveLong`, `PrimitiveFloat` and `PrimitiveDouble`
use zero. A structure member targeting one of these types must repeat its
default or explicitly override it with null, whether the AST omits the prelude
shape or supplies it without an explicit default. An authored primitive default
must retain false or zero; its omission does not remove that value. Effective
root defaults must also satisfy authored root constraints, even when a member
overrides the default with null. Exact numeric zero representations compare
equally. List, map and union members do not inherit this repetition requirement.
The resolver does not insert defaults into the selected operation.

Non-null defaults must have the target's value type. Signed integer defaults
must be integral and fit byte, short, integer or long ranges; big integers use
the shared bounded exact-number parser. Numeric float and double defaults must
fit the target's finite range; the exact strings `NaN`, `Infinity` and `-Infinity`
represent the publisher's special floating values. Other string spellings,
including numeric strings, are invalid for float/double targets.
Blob defaults require base64 strings; enum defaults must
name declared values, including implicit string member-name values. List/map
defaults must be empty containers. Document defaults permit scalar values or
empty containers, not nested content. These checks do not apply defaults to
the returned operation or treat literal values as imports.

Numeric timestamp defaults use Unix epoch seconds at millisecond resolution,
with exact inclusive bounds of `-62135596800` and `253402300799.999` for years
0001 through 9999. Decimal and exponent spellings with the same mathematical
value compare equally; sub-millisecond values and values outside those bounds
report `Invalid`. Null member overrides remain valid.
String timestamp defaults accept RFC 3339 Gregorian dates with a UTC `Z`
designator, including lowercase `t`/`z`, and millisecond-aligned fractions.
Additional trailing fractional zeros are permitted without rounding. Numeric
UTC offsets and invalid dates report `Invalid`; leap seconds and nonzero
sub-millisecond fractions report `Unsupported`.
String-encoded bigInteger/bigDecimal defaults support JSON-number spellings
through the same exact decimal parser as numeric nodes. BigInteger values must
be integral after exponent normalization; range comparisons accept numeric or
string-encoded bounds without rounding. Numeric source text remains bounded
to 256 characters. Other string spellings, including leading plus signs or
leading zeros, report `Unsupported` rather than receiving guessed semantics.
Complete timestamp handling and applied pattern constraints remain
open; these checks do not establish full Smithy validity.

SemVer-profile WoT minimum-version floors exclude build metadata and fit the
128-character Core id limit. Generated `0.0.0-N` floors are forbidden, with
positive `N` as defined by the draft's assignment rule; `0.0.0-0` is an
authored prerelease and remains a valid floor. A type link uses the greater
of its explicit floor and the TD's model version. Several type links require
every explicit floor only when that model version is present. The selection
helper receives those parsed values; it does not extract links from JSON-LD.

`WotRegistryResolver.ResolveAsync` reads Resource Meta and default-Version metadata to match
`wotid`; a native document view does not put Version attributes on the Resource
itself. It requires complete lookup and Version collections, keeps every read in
the selected source context, and shares one finite `FederationReadBudget`.
Unpinned and Version-pinned requests acquire document bytes only for the selected
Version. A digest pin hashes candidate bytes and selects the highest matching
Version, ignoring advisory digest fields. The resolver checks the remaining
object budget before each Document read and charges hash work for all
candidates it reads. The result byte limit applies to the selected Document,
not to other candidates inspected for digest matching. If the Version collection or the
default-Version identity lookup declares a `thingmodelurl` or
`thingdescriptionurl`, the resolver rejects local bytes for that Version and
does not follow the URL. Denied, unavailable or inconsistent
reads fail without trying another Version or source.
Alias resolution rechecks the alias and target Meta before reading the
Document. For a mutable source, it rechecks both again before returning the
bytes. A change or disappearance reports `InconsistentSnapshot`; the rechecks
do not establish an atomic snapshot.
For unpinned CloudEvents reads on a mutable source, the resolver also
rechecks the selected Core default before returning the Document. If the
default changed, the read reports `InconsistentSnapshot` instead of retrying.
An explicit `wotversion` does not use this default check.

`ResolveCapturedReferenceAsync` resolves external document URIs through an
explicit `WotCapturedUriIdentityIndex` of caller-authorized Registry views.
Each association distinguishes a Resource from an exact Version; an exact-Version
URI does not require the Resource's default. Index construction captures each
source's context, model and resolution owner, and checks them again after
enumeration. Lookup rejects later changes before acquiring a target.
The resolver checks the captured source again after acquisition.

Associations to the same identity do not compete. Decoded XID paths compare
ordinally, and Version IDs remain case-sensitive. Distinct source objects can
represent the same captured identity only when their immutable contexts,
original and effective models, and resolution owners agree. Matching locators
with different revisions, root hashes or storage roots remain distinct views.
Mutable source objects remain distinct even when their locators agree, since
neither a locator nor a root hash establishes snapshot isolation.

Index construction and lookup accept an operation budget and cancellation
token. Enumeration and lookup consume cumulative work; capture bounds the
number of source contexts, and a successful external lookup charges one selected
source context. The index does not retain the construction token for later
operations. Local references bypass the external index and retain the containing
revision.

`WotCapturedUriIdentityIndex.CaptureAsync` takes captured URI associations with
their declared Resource or exact-Version XID scope. It derives the Resource
kind from the source's compiled model and reads the applicable Version metadata
for `wotid`; callers do not supply those values. Resource associations read
captured Meta and default-Version metadata. Exact-Version associations require
neither a Resource default nor document-byte acquisition. A `wotid` association
must identify the applicable WoT Resource rather than a particular Version.
Schema associations retain their model-defined kind without borrowing a
Version's incidental `wotid` field.

The builder follows one same-typed, same-source Resource alias while retaining
the alias Resource identity. It rejects a second alias hop, changed source
evidence or conflicting mutable metadata. Repeated associations reuse retained
metadata within the operation; mutable views are rechecked before returning the
index, without retrying against a newer default. Requests, metadata bytes,
objects, source contexts and traversal work share the caller's finite budget.
These observations do not make a mutable source an immutable snapshot.

The caller still supplies the URI associations recorded by the captured view
and document descriptors. The builder does not infer a document URI from a
source locator, follow external descriptors or consult closure bindings.
Automatic extraction of every document-view association and complete
required-extension validation remain unfinished.

`WotJsonLdBaseResolver.DiscoverOrdinaryReferencesAsync` discovers ordinary
`tm:ref` and `td:ref` members from captured JSON-LD bytes. It interprets member
names through the captured effective contexts rather than recognizing a literal
prefix. Each result retains the authored object pointer, property name and exact
href, together with the resolved URI and document-local classification.
Property- and type-scoped contexts, context resets and non-propagating contexts
apply during expansion. JSON literals do not become reference occurrences.

The resolver reads remote contexts only from the supplied captured set and
rejects duplicate JSON names, unavailable contexts, invalid expansion or an
exhausted operation budget. Relative imports use the context document's declared
base when present. URI resolution also applies a reference member's own
property-scoped base, including an empty href's inherited fragment. Internal
expansion markers are checked against the authored and expanded data; an
authored alias cannot supply a synthetic result. Neither source nor context
bytes are changed.

This discovery method returns ordinary references before target-kind
classification. It retains local references and multiple members at one object
so the caller can apply Schema exclusions and reject competing in-scope
occurrences after matching captured identities. It does not discover literal
link relations or projection source entries, select target Versions, validate
closure bindings or establish domain-complete closure.

`DiscoverLinkReferencesAsync` interprets link collections, relation members and
href members through the captured contexts, but compares relation values as
literal, case-sensitive strings. It recognizes the extension and submodel or
subthing relations and accepts `type` only when the captured source kind is a
Thing Description. Results retain link-object pointers and authored hrefs.
Repeated targets remain separate occurrences. Missing, malformed or competing
reference-link members reject the operation rather than selecting one alias.
`describedby` candidates are returned for subsequent Schema classification;
their presence does not authorize a closure binding. Combined target
classification remains unfinished. An empty href can identify an external
document when its captured effective base differs from the containing document
URI; discovery retains the empty string.

`WotCapturedUriIdentityIndex.ClassifyOrdinaryReference` classifies discovered
ordinary references before binding lookup. A local reference returns no external
target and does not consult the index. An external `tm:ref` must identify one
captured Thing Model or Schema Resource; a Schema result remains outside WoT
closure and does not cause Schema document acquisition. An external `td:ref`
must identify a Thing Description. The method matches the URI before checking
kind, so an operator cannot choose between competing captured identities.
Duplicate records for the same identity remain one match, but Resource scope
and exact-Version scope remain distinct even when that Version is the default.

Classification retains the captured target and its recorded scope without
selecting a Version or reading another source. Missing and ambiguous matches
remain errors. Source drift, cancellation and the cumulative lookup budget apply.
Projection selectors must first be associated with their manifest entries,
rather than classified as ordinary `tm:ref` dependencies. Combined occurrence
admission and required-extension support remain unfinished.

`ClassifyDependencyLink` applies the target-kind rules for literal `tm:extends`,
`tm:submodel`, `td:extends`, `td:subthing` and TD `type` relations. It receives
the source kind established by the captured model; a Thing Model's `type` link
is not accepted as a dependency. The method matches external URIs before
checking target kind and preserves the captured Resource or exact-Version scope.
Local links bypass identity lookup. Schema targets are invalid for these
operators; `describedby` candidates require separate classification and cannot
be passed as dependency links. As with ordinary classification, this operation
does not select Versions, apply floors, acquire bytes or verify closure bindings.

`DiscoverProjectionSourceReferencesAsync` recognizes the selected experiment's
lowercase expanded `projection` type on the authored root. A nested node's
marker and the former placeholder namespace do not mark the envelope. A marked
root must declare exactly its captured TD or TM kind. Source entries retain
authored order, entry pointers and unchanged hrefs; their names and resolved,
fragment-free URIs must be unique. Expected kind comes from the declared media
type, not a filename. Source and context bytes remain unchanged. This method
does not perform complete projection admission, verify captured target kinds,
check source requirements or digest pins, associate selectors with entries,
compose affordances or validate closure bindings.
The captured inventory applies one result byte limit across ordinary and
link references, projection sources and selector target pointers. Source
field meanings, version-floor and compatibility-line metadata, optional
member locations, nested requirements and selection rules count toward
that limit. A selector reuses its ordinary reference without counting it twice.
Projection selection counts retained selector annotations and decoded
selection rules against the combined inventory limit before acquiring source
Documents.

`ClassifyProjectionSource` checks a discovered source entry against the captured
URI index before bytes are acquired. Its declared TD/TM media kind must agree
with the unique captured Resource kind; the declaration cannot resolve URI
ambiguity or turn a Schema Resource into a projection source. Classification
preserves Resource or exact-Version scope without selecting a Version. It
requires the canonical projection operator and a fragment-free reference.
A local source returns no external target and still requires cycle validation.
Source requirements, digest pins and complete projection admission remain
separate work.

`DiscoverProjectionSelectorReferencesAsync` associates authored `tm:ref`
selections in root affordance maps with source entries by resolved document
URI. Map and reference aliases use their captured meanings. URI-fragment
JSON Pointers are decoded once; authored pointers and hrefs remain unchanged.
A recognized selector must target the same affordance category and a declared
source. Competing selectors at one affordance reject the operation. Each result
identifies its existing source entry rather than adding a dependency occurrence.
`td:ref`, nested references and non-affordance fragments remain ordinary.
Source version floors, compatibility lines and digests belong on manifest
entries; the selector check also rejects them under JSON-LD `@nest` wrappers.
Discovery alone does not verify captured target kinds or affordance existence.
Annotation admission, source requirements, digest pins and closure integration
remain unverified.
Document-local associations remain candidates for subsequent cycle validation,
not accepted cyclic plans.

`SelectProjectionAffordanceAsync` checks an already acquired source against the
manifest's expected TD or TM kind, using the kind established by the captured
model. It accepts a decoded selector pointer to one root `properties`, `actions`
or `events` member and requires both the map and its selected value to be objects.
Names remain case-sensitive, and percent sequences in the decoded pointer remain
literal object-name text. A missing map or member reports `not-found`; an invalid
map, value or document rejects the selection without acquiring another Version.
For a source Document from an opened Publication, selection checks its retained
access before reading and before returning the affordance.
The result retains the selected revision, exact bytes and full-document digest,
even when the source has since become unavailable. Pointer input and retained
document parsing share finite limits and cancellation.

The caller still establishes the source association and checks Version
requirements, source digest pins and nested-plan resolution. This selection
method does not establish those conditions or compose the affordance into a view.

`CapturedRegistryReadSource` reads complete Core document-view Registry JSON
without importing it into a mutable engine. Supply the captured compiled model,
an authorized immutable snapshot context and exact-Version document associations.
The source owns the Registry bytes and association map; it retains each
`FederationDocument`'s immutable bytes, original base and origin. A supplied root
digest must match the captured bytes. Source locators and provenance are not
retrieval instructions.

Entity and collection reads rebase only Core navigation into their response.
Optional collection counts and URLs can be absent, while included maps must be
complete. Supplied counts must equal the captured membership as exact unsigned
integers. Every captured Group, Resource and Meta must include its ID. Each
Version must include its Resource ID and `versionid`. IDs must match their
containing collection keys exactly, including case. The Registry must include
`registryid`, and model material and pointers must agree with containment.
Registry, Group, non-alias Meta and Version attributes are checked against the
captured model, including nested and conditional values. Required and
Group-defaulted values must already be present when their containing object
exists, except where document view permits omission. Values of type `any`
remain opaque, and `target` checks do not resolve dangling XIDs. Registry,
Group, non-alias Meta and Version entities require an unsigned `epoch` and valid
`createdat` and `modifiedat` timestamps. A Resource cannot include
default-Version attributes. The reader currently rejects Version validation
statuses and their reasons. Core explicitly removes the statuses, but whether it
also removes the reasons remains unclear. The retained bytes are not changed.

For document-bearing Versions, an inline `<RESOURCE>` value cannot coexist
with a non-null `<RESOURCE>base64` or `<RESOURCE>url`. Captured Versions must
use Base64 for an empty Document or one whose JSON value is `null`.
Base64 must decode and match the exact bytes of any associated Document. An empty Base64
string represents empty bytes. Inline JSON is compared by value: object member
order and numeric spelling can differ, but array order cannot. Inline text uses
the declared charset, or UTF-8 when none is declared. An unsupported or
ambiguous charset reports an unsupported operation when text interpretation is
needed. JSON comparison accepts UTF-8 bytes. Neither inline values nor URLs
replace missing Document associations, and the original bytes are retained.

The `available` capability must include `capabilities`, `entities` and `model`.
Every available entry must declare `mutable: false`. Core capability value
shapes are checked without rewriting extension data. Each compatibility key
must match an enabled format. The only wildcard is `*`, and matching is
case-insensitive.

Every captured Version must have a Boolean `isdefault` that agrees with its
Resource Meta's `defaultversionid`. A root's `ancestorid` identifies itself.
Other ancestry links must resolve within the Resource and cannot form a cycle.
The Version set must also satisfy the model's retention and single-root
limits. `createdat`, `modifiedat` and `semver` ancestry must form a single chain
ordered by the selected mode. When `defaultversionsticky` is present and false,
the default must identify the newest leaf by `createdat`, with case-insensitive
Version ID as the tie-breaker. The reader does not infer an omitted sticky
value. When present it must be Boolean, and a Resource with `maxversions` set
to one cannot be sticky. An alias Meta contains its source identity and `xref`,
not attributes from its target. Resource document reads use the recorded
default, including one same-type alias; exact-Version reads never substitute
another Version. Missing associated bytes report `not-found`. API views and
alias-Version document views are unsupported. The retained graph supports
captured WoT identity construction and pinned document acquisition without
live reads.

For an already verified `PublicationOpenedSnapshot`, use
`CapturedRegistryReadSource.FromPublicationAsync`. It checks the graph and
reserves the cumulative declared document sizes before acquiring any associated
document. Acquisition uses the snapshot's exact Version descriptors, not its
channel, and propagates missing-byte, digest and cancellation errors. The
returned source retains every acquired document and performs no later binding
reads. Its immutable revision is the manifest digest; its source identity is
the declared publication scope, not a document-retrieval endpoint.

Publication manifest document associations reject Version IDs that differ only
by case, including alternate percent encodings. Exact-Version lookup remains
case-sensitive; a wrong-case Version request does not acquire document bytes.

The factory takes content type from captured Version metadata and the original
base from the manifest association. `originRegistry` and `originVersion` remain
provenance in the supplied snapshot; neither becomes an inferred document
location. The direct constructor leaves descriptor verification to the caller.

The factory compiles the retained `modelsource` when its model argument is
omitted or the manifest is `offline-complete`. Local includes and
`ximportresources` are interpreted without an external resolver. For an
offline-complete snapshot, a supplied model must match the reconstructed source
and effective model. The reconstruction supplies Resource type identity.
Missing source, external model-document includes, cycles and model disagreement
reject before document reads on these paths. The factory cannot yet resolve
external includes from immutable checked references. A linked snapshot can use a
caller-supplied compiled model, and the caller retains its external-include
provenance. Source directives remain available even when the effective model
expands them. A cross-Group alias must target the same compiled Resource type.
Structurally similar independent types do not become interchangeable.

Use `WotCapturedUriIdentityIndex.CaptureRegistryAsync` to build URI associations
from this retained source. Applicable `wotid` values identify Resources;
retained document bases do not identify targets. Supply explicit
`DocumentView` associations for original Resource and exact Version URLs.
Publication graph inputs
selected by exact Version XID can still use both Documents and retain their
shared base for relative resolution. Missing
bases remain absent, and storage locators, document origins and Publication
provenance do not become URI identities. Additional document-view associations
must come from separately captured URI metadata, not closure binding targets.
An association declared as a Document base must match the base retained on
its exact Version in an owned captured Registry.
Publication closure validation rejects a graph if replaying it with the
manifest's Document base changes whether an authored reference is local.
Cancellation stops publication validation from waiting for a host graph or
input callback. A result returned after cancellation cannot admit the closure.
The inventory and URI parsing share finite budgets and cancellation, and later
resolution uses retained metadata and bytes without opening a binding.
URI lookups inspect only the associations that match the normalized document
URI. They still reject ambiguous targets and check the matching sources.
If previously read metadata disappears or becomes unavailable during a
mutable capture's final check, capture reports `InconsistentSnapshot`.
Policy denial keeps its original meaning.
`FindResourcesByWotId` returns every match across the Groups captured from
one authorized source. It compares the authored identifier literally, not
as a Core filter or normalized URI. It does not choose a Resource or Version.
Containment does not replace a missing ID attribute. Invalid or missing IDs
reject the capture before associated Documents are acquired.

The captured Registry constructor and Publication factory do not verify immutable
external model-include provenance or every Core metadata constraint. Complete
domain closure validation and offline WoT composition remain unfinished.

`WotJsonLdBaseResolver.DiscoverCapturedReferenceInventoryAsync` combines ordinary
references, dependency links and projection sources against one captured URI
index and context set. Local references and ordinary Schema targets are excluded
before checking for competing dependency members at the same authored object
pointer. Distinct pointers remain distinct occurrences even when targets agree.
Projection selectors retain their source-entry association rather than creating
another dependency; ordinary `td:ref` members remain separate dependencies.
`describedby` links use captured URI identities to establish Schema kind and
are returned in `SchemaDescriptions`, outside the dependency list. Local links
do not consult the index; missing, ambiguous or non-Schema external targets
reject the inventory. This inventory does not select exact Versions, validate
projection requirements or establish reachability, syntactic-subtree coverage
or closure completeness. It does not acquire target documents.

`ReadSemVerReferenceRequirementsAsync` derives ordinary-reference and
dependency-link requirements from retained document bytes and captured contexts,
including expanded floor-member aliases. A TD type link carries its authored
`version.model` and the complete type-link floor inventory; missing floors across
several type links produce `ambiguous-floor` before individual floor validation.
Ordinary TD-to-TD references do not inherit either TD version field.
`ResolveCapturedSemVerDependencyAsync` combines these requirements with captured
URI classification and Version selection. A recorded exact-Version URI
association bypasses floor derivation; a sticky default below an applicable
floor reports `unsatisfied` without selecting newer bytes. Source and target
documents remain unchanged. Shared work limits and cancellation apply.
Projection requirements and incremental compatibility lines are not accepted by
this SemVer path. It does not establish transitive closure or offline composition.

`ReadReferenceRequirementsAsync` and `ResolveCapturedDependencyAsync` also
support the selected incremental-profile design. Captured target models
establish each dependency's profile; mixed TD type links apply implicit-floor
and ambiguity rules only to SemVer targets. The deployed `uav:minVersion` term
normalizes to the target-kind floor, while competing deployed and legacy floor
members report `invalid-floor`. Unpinned incremental targets require an explicit
`uav:compatibilityLine` and accept an optional numeric floor. Neither the root
line nor TD version fields supply a dependency requirement. Unknown profiles
abort selection. Exact-Version URI associations bypass these selectors, but
still select only retained bytes. Projection-source requirements use the
separate reader below. Unsupported requirement locations outside projection
selectors and full closure acceptance remain unfinished.

`ReadProjectionSourceRequirementsAsync` reads requirements from the selected
manifest entry, using its declared and captured TD/TM kind rather than the
affordance selector's `tm:ref` spelling. `ResolveCapturedProjectionSourceAsync`
selects retained raw source bytes and checks the entry's optional
`sha-256:<64 lowercase hexadecimal digits>` digest after Version selection.
It does not look for other Versions with matching bytes. An exact-Version URI
does not waive the floor, TD major cap, Incremental line or prerelease policy.
A digest mismatch reports `pin-mismatch` at the source entry.
The digest covers original bytes, including whitespace, rather than a
canonicalized or resolved document. Shared limits and cancellation cover
requirement extraction and selection. These methods do not validate the full
projection envelope, resolve nested plans, detect graph cycles or compose a view.

Projection selector discovery rejects floor, compatibility-line and source-digest
members on explicit affordance selectors. Those requirements belong on the
manifest source entry. The check uses captured expanded member meanings,
including aliases, so a rebound literal prefix does not create a requirement.
Both standalone selector discovery and the combined inventory apply the same
check before returning selectors. This does not yet validate the complete
annotation or routing grammar.

`ReadProjectionSelectionRulesAsync` reads routing, bulk name prefixes,
`selectAll` and closed selection filters from the manifest. Routing defaults to
`source`. Each filter combines its category and expanded type requirements;
filters on one source are alternatives. Type matching requires every listed
expanded IRI, uses exact case-sensitive membership and performs no subclass
inference. Malformed rules, competing aliases and unknown filter operators
reject before acquisition.

`SelectCapturedProjectionAffordancesAsync` acquires every constrained source
and returns the winning definitions with their retained owner and original
pointer. It rechecks Publication access for the plan and the acquired sources
before returning. Manifest position takes priority over explicit-versus-bulk selection;
within one source, explicit selections precede bulk imports. Bulk name prefixes
uppercase the first Unicode code point, and ordering uses code points rather
than UTF-16 code units. Each source's generated names must fit the byte limit
before collisions are resolved. Local definitions replace imports. Even displaced
selectors must identify existing affordances. Vendor annotations retain their
plan-context prefix namespace. For a winning explicit selection, a different
binding of that prefix in the selected source's effective context rejects the
selection; an absent or matching source binding is allowed. Displaced selectors
are admitted and target-checked but do not participate in this conflict check.
Only winning definitions count toward the aggregate retained result size.
If those definitions exhaust the byte limit, selection stops without acquiring
later sources. Captured plan and source bytes remain unchanged.

This is a selection inventory, not a resolved TD/TM. For a captured graph,
`SelectGraphProjectionAffordancesAsync` can bulk-select from a nested plan
using `selectAll` or a class filter, with an optional name prefix. Filters
use the original definition's context, not the importing plan's context.
Selection requires the same captured JSON-LD context URIs, bytes and
document bases used to establish the graph.
Each winner retains its original Version and pointer. An explicit selector
addresses the nested plan's resulting name, not the original name in its
source. For an ordinary source, the addressed member must still denote the
matching WoT affordance map in that source's context. `AnnotationLayers`
retains each selector's unapplied annotations
and authoring context in source-to-importer order. Class filters include
additional `@type` IRIs expanded in the selector's original context alongside
the definition's existing classes. An annotation cannot add an ordinary WoT
affordance class that contradicts the selected map. A vendor prefix can be shared by layers
only when its namespace agrees with the definition and earlier layers.
Nested selection without a captured graph
remains unsupported. Annotation merging,
dependency relocation, context and security preservation, and final ordinary
validation remain unfinished.
`ReadProjectionProvenanceAsync` preserves an existing `resolvedFrom` reference
against its original source URI or derives provenance from the imported
definition's exact pointer. It does not open that reference or add a
synthetic link to a local definition.
`RoutingOrigin` identifies which captured Version owns the forms and security,
even when a nested plan owns routing and a different Version owns the data
definition. A null authored pointer means the projection host still needs to
supply forms and security; selection does not generate them.
`ResolveProjectionFormTargetAsync` resolves an authored form's plain URI
reference against that owner's WoT `base`, or its captured document URI if
the base is absent. It does not fetch the target, expand URI templates, or
validate executable forms and their security dependencies.
`ResolveProjectionFormTargetTemplateAsync` resolves the fixed part of a
template against the same captured base and returns the template text without
expanding its expressions. It supports a fixed authority and path prefix,
such as `../devices/{id}/status{?limit}`. Literal segments after an
expression are preserved, but dot segments in the templated path are not
supported. A single `{/variable}` expression can follow a fixed authority
and supplies its own path separator. For query-only and fragment-only
templates, it resolves the fixed path before appending the expression. A
query expression can be followed by a fragment expression. The helper
rejects optional query or fragment expressions when omitting them could
change the path or lose an inherited query. It does not copy variable
declarations or install templates itself.
`ReadProjectionFormUriVariablesAsync` reads the data variables used by an
authored form in first-use order. It prefers declarations on the routing
owner's affordance over that owner's Thing-level declarations. It returns
each declaration with its captured pointer and rejects missing variables
without consulting another owner. It also rejects object and array
DataSchemas, including types expressed through JSON-LD aliases or nested
`oneOf` alternatives. If a DataSchema declares `type`, it must name one
of the scalar WoT types as a string. The declaration reader does not follow schema
references. Routed preparation checks the resulting `type`, inherited
JSON-LD type aliases, and surviving `oneOf` alternatives along a captured
URI variable's ordinary `tm:ref` chain. It follows captured `tm:ref`
references inside alternatives and rejects cycles or multiple surviving
members that denote `oneOf`. Replacing a member with the same JSON name
still works. References remain in the output rather than being replaced
with overlays.
`ReadProjectionFormSecurityAsync` looks up directly referenced schemes in the
same routing owner's definitions. The form declaration takes precedence over
the projection selector or source root. It rejects missing security without
creating an anonymous scheme. `ReadProjectionFormSecurityClosureAsync` also
traverses WoT combo dependencies, rejecting missing schemes, cycles, and
contradictory combinations. `QualifyProjectionFormSecurityAsync` prepares
qualified direct references and copied scheme definitions, rewriting combo
references with the same names. Standard security endpoint URI terms are
resolved against the captured owner's base without retrieval. The caller
supplies the source alias in the output scope, or null for plan-owned security.
`ResolveProjectionFormRoutingAsync` prepares routes in request order and
shares repeated definitions across forms. It rejects a scope that names
different captured routing owners. Each route also carries a copied form with
its absolute target and qualified security array. If the form inherited
security, the copy adds the expanded security term explicitly. These copies
still require context relocation before assembly into a final TD/TM.
`PrepareProjectionAffordanceRoutingAsync` installs all authored forms in
document order when they share the affordance's captured owner and context.
It returns the copied affordance and the qualified security definitions
that must accompany it. Forms owned by a different document still require
separate context relocation.
`RelocateProjectionSecurityDefinitionsAsync` prepares those qualified schemes
for an output security map. Supply a provisional map with the original
definitions under their qualified names. The helper verifies each scheme's
original JSON-LD meaning at that location before applying its prepared
reference and endpoint changes.
`PrepareRoutedProjectionEnvelopeAsync` includes those forms and qualified
security definitions in the prepared envelope. It also resolves forms on the
plan root against the plan's base and qualifies their effective security.
It retains supported templates when their variable declarations survive in
the same owner scope. For a source-owned form, it can copy a required
Thing-level declaration into the affordance's variable map and verify its
JSON-LD meaning there. It also copies variables from a separately owned form.
If the output lacks a variable map term, the helper adds a local term only
when it preserves the affordance's existing expanded meaning. The term
retains a provable custom map index, including the TD 1.1 `name` alias
for `td:name`. If an unrelated member uses the source map's alias, or
binding that alias would change the meaning of an existing member, the
helper tries the standard `uriVariables` spelling. It rejects a
collision with an existing affordance declaration rather than replacing it. Captured
local references in copied declarations are rebound to their output
definitions. Ordinary external references use the absolute URI and fragment
resolved during capture. The helper does not fetch those targets again.
For prepared routes, `TargetReference` carries the URI or template text;
`Target` is null for an unexpanded template.
For routed forms, a security scheme with `in: "uri"` supplies its named
template variable without a DataSchema declaration. The helper rejects
forms that omit the required variable or declare it for both data and
security. The check includes data declarations inherited from the output
plan and declarations copied into the output affordance.
One imported plan can carry forms from multiple routing owners. Their
qualified security names must not identify different captured definitions.
When a selector owns the forms,
the helper replaces the source definition's forms, resolves targets and security
from the captured routing owner, and checks that the output preserves the forms'
JSON-LD meaning before rewriting targets and security names. It retains authored
plan security definitions and rejects a name collision. It rejects output
contexts that suppress or change a form's absolute target or qualified
security names. It also checks that relocated security endpoints retain
their absolute URI meaning and security combinations retain their
qualified dependencies. It verifies IRI-valued `q:` names without applying
a document base; this check does not change the output context. References in
replaced source forms do not contribute support definitions, even when another
affordance references the definition whose forms were replaced.
Captured local references in selector-owned forms use support definitions from
the routing owner, not the affordance's definition owner. Local references
in plan-root forms use the plan's output definitions. An ordinary external
reference to a captured definition already carried in the output points to
that definition's output location. Other external references use the absolute
URI and fragment resolved at capture. References in replaced forms are not carried.
Named additional response schemas resolve against the routing owner's schema
map. The helper copies imported definitions and rewrites references to their
output names when they collide with existing definitions. Named and ordinary
local references to a schema already authored in the plan share that entry.
Ordinary references within a reused schema are rebound in place, so its
dependencies still point to the prepared output.
The helper rejects an output context that changes the expanded meaning of a
qualified response schema reference.
An imported, source-routed TD affordance must have non-empty source forms.
An imported TM affordance can omit forms.
For bulk or predicate selections that require host forms, use
`PrepareRoutedProjectionEnvelopeWithHostFormsAsync`. The callback selects
an object by JSON Pointer within the captured routing plan. It cannot
supply new form bytes or refer to another document. An empty pointer
selects the plan root; other objects must declare their own security.
For nested route objects, the helper checks that forms and their copied
URI-variable declarations retain their expanded meaning at the output
location, including inherited local and property-scoped contexts.
Preparation rechecks retained Publication access for reachable plan
dependencies around each host forms callback and before returning the view.
Built-in final TD/TM validation is not provided. Use
`ValidateRoutedProjectionEnvelopeAsync` with an ordinary WoT
validator to return the view only after validation succeeds. The validator
receives the prepared envelope, the captured plan kind and URI, and the
shared read budget. A rejection propagates without returning an envelope.
The helper rechecks retained Publication access for the plan and its
reachable dependencies before calling the validator and before returning.
Pass `selectHostForms` when validation needs host-selected captured forms.
To require this check when opening a Publication snapshot,
register the `ProfileValidators` returned by
`WotPublicationGraphValidator.ForBoundSourcesWithProjectionValidation`.
It verifies the closure before preparing and validating the captured plans.
Use `ForBoundSources` for closure checks on snapshots without projection plans.
Producers can apply the same check before receiving an offline candidate:
use `PrepareValidatedWotClosureOfflineAsync` or
`PrepareValidatedComposedWotClosureOfflineAsync`. The check does not store
objects or advance a channel. The consumer factory and both producer
methods accept the same optional `selectHostForms` callback.
`AllocateProjectionSupportName` keeps an unoccupied name or derives the
draft's `q:d:` name from the exact source alias and JSON Pointer. When that
name is occupied too, it returns the first free positive suffix.
`PlanProjectionSupportNames` reserves already selected names before allocation
and maps repeated references to the same captured node and pointer to one
name in the output map. `ReadProjectionLocalDependenciesAsync` finds the
ordinary local references authored within one captured definition. It returns
exact targets in code-point order for object members and authored array order
without expanding those targets or following external references.
`ReadProjectionLocalDependencyClosureAsync` also follows ordinary edges
within the same Version, in depth-first order. It retains cycle edges but
reuses targets instead of expanding them repeatedly.
`RewriteProjectionLocalReferencesAsync` copies one captured definition and
rewrites those authored local reference occurrences using an exact output
pointer map for the owner. If a local target has no mapping, it rejects the
copy. It leaves external references and unrelated string values unchanged.
`PrepareProjectionSupportMapAsync` combines local closure, name planning, and
rewriting for one captured definition. The result contains its selected copy
and support copies with references targeting the supplied output map. It
does not overwrite occupied names or assemble the surrounding TD/TM.
`PrepareProjectionEnvelopeAsync` installs caller-prepared affordance maps and
removes the projection marker and source manifest. It retains the authored
identity, scenario, and envelope context; it rejects removal that changes
the remaining expanded envelope. A bulk-only plan can add a previously absent
map if its name denotes that affordance category in the prepared context.
The supplied definitions still require
context relocation and ordinary TD/TM validation.
`RelocateProjectionDefinitionContextAsync` checks an unchanged copy at its
intended output location. If that location changes its JSON-LD meaning, the
helper tries isolating the source document and affordance-map contexts, using
only captured context documents and their original bases. It checks the
expansion again, allowing a generated `@index` or a single generated string
under the same custom index predicate to follow the renamed key. An authored
`@index` stays unchanged. It returns the copy
only when its expanded meaning agrees with the
original; it does not perform ordinary TD/TM validation.
`ApplyProjectionTypeAnnotationsAsync` can also add the selector classes as
expanded IRIs. It preserves source classes and rejects additions that would
change any other expanded facts. `ApplyProjectionVendorAnnotationsAsync`
copies nonconflicting vendor values and their prefix bindings, then verifies
that their expanded meaning and the source's existing facts are unchanged.
`ApplyProjectionPresentationAnnotationsAsync` applies `title`, `description`,
and their language maps. Outer selector layers take precedence for a scalar
or the same language tag, without removing translations in other languages.
It rejects changes to the annotation's expanded meaning.
`ApplyProjectionDefinitionAnnotationsAsync` applies the class, vendor, and
presentation annotations together in one relocated copy. Routing remains
separate.
`PrepareAnnotatedProjectionEnvelopeAsync` combines captured selection,
context relocation, annotations, and provenance into a marker-free envelope.
It preserves existing provenance or derives it from the original imported
definition, never from an intermediate plan. A local definition without
authored provenance stays unmarked. Local references to captured root
affordances point to their new locations in the plan's document. When an
affordance was not selected, the helper copies it under a collision-free
support name and follows its local dependencies. It can also copy referenced
entries into the plan's `schemaDefinitions` map without replacing an authored
schema. Other kinds of support definitions, form relocation, and final
ordinary TD/TM validation are not included.

`WotPublicationClosure.Parse` reads the selected closed representation without
registering the WoT extension as supported. Entries and binding endpoints must
be exact Version XIDs. Entry identities are unique, and binding keys combine
Core source identity with a case-sensitive authored JSON Pointer. The parser
rejects unknown fields, malformed pointers, duplicate keys and noncanonical
operators. It preserves entry/binding order and exact href strings, including
empty strings, without URI interpretation. The returned collections cannot be
modified. Shared work, document-size and pointer-depth limits apply.

Parsing does not verify captured Registry membership, target kind, source
occurrences, reachability or dependency completeness. An empty binding list can
therefore parse without establishing a complete publication. Required WoT
extension acceptance still needs independent semantic validation and pinned
offline reconstruction.

`CaptureDependencyGraphAsync` starts from independently selected retained entry
documents and traverses their external occurrences without consulting a closure
binding list. Each occurrence selects its target from captured Registry sources.
An ordinary dependency URI that names an exact Version still checks that
Version's authored floor, compatibility line and prerelease policy before
traversing the fragment. Use raw exact replay to retrieve a Version without
those composition checks.
Repeated targets and ordinary cycles share one exact node, but retain separate
edges and requirement checks. Projection selectors reuse their manifest source
edge. Local references and ordinary Schema targets do not create edges. Empty
or repeated entries, contradictory revision evidence, unavailable targets and
live target providers reject the operation without returning a partial graph.
Matching revision metadata alone does not permit node reuse: separately
acquired Documents for that Version must have identical bytes.
`SelectGraphReferenceAsync` selects the target of an ordinary `tm:ref`,
`td:ref`, or captured WoT dependency link by its authored object pointer
and member name. It uses a retained local value for ordinary references
or the graph's exact target edge for external dependencies. It does not
consult a live source, select another Version, or merge the target value.
It rechecks retained Publication access for both the referring and target
Documents before returning the selected value.
`ReadCapturedSubmodelsAsync` keeps each `tm:submodel` occurrence and its
optional `instanceName` with the exact whole child Thing Model. Separate
links can select the same retained model. The helper does not flatten
affordances or generate Thing Descriptions.
Submodel and extension-chain reads recheck retained Publication access for
the exact linked Models without reopening a binding.
`PrepareCapturedPartialThingDescriptionTreeAsync` derives a separate partial
description for each captured `tm:submodel` occurrence, including repeated
instances of the same Version and nested children. Inherited occurrences are
visited in base-to-derived order. Each keeps its exact declaring Version and
its pointer in that Version's document. The caller supplies placeholder
values and can omit optional affordances independently by occurrence path.
Before returning the tree, the helper rechecks Publication access for the
Models it used, including imported definitions and children prepared before
later callbacks.
The result retains each authored link as occurrence evidence and removes the
consumed link from its description. It rejects cycles, including cycles
reached through inherited links, and does not flatten affordances.
To generate reciprocal `item` and `collection` links, supply a distinct
absolute deployment URI without a fragment or user information for every
occurrence. Otherwise leave all URIs unset. The helper does not fetch or
assign addresses. It preserves an existing link with the same literal
relation and target rather than adding a duplicate.
`ReadCapturedThingModelAncestors` walks a single captured `tm:extends` parent
at each step, returns the exact ancestors nearest first, and rejects cycles,
multiple parents, or links to fragments. It does not merge definitions.
`ReadCapturedThingModelAffordanceLayersAsync` lists affordance definitions in
base-to-derived order. Definitions with the same name are returned separately,
with their exact declaring model and authored pointer, so a caller can check
an override without losing source context.
`ReadCapturedAffordanceRequirementsAsync` identifies optional and mandatory
affordances for an eventual instance. Each `tm:optional` pointer must name
a whole affordance. An explicit `tm:ref` re-import can make a previously
optional affordance mandatory.
Both helpers recheck retained Publication access for the Models in the
extension chain before returning definitions or requirements.
`ValidateCapturedThingDescriptionAffordancesAsync` checks an authored TD
against the mandatory affordance names and categories of each exact captured
`type` target without reading live documents. Before accepting the description,
it rechecks retained Publication access for the description and all Models
used by the check, including inherited definitions. It checks supported property
types, numeric and string length constraints, and scalar `enum` and `const` as declared in the
TD. Missing instance constraints are not filled from the TM. It does not
check other DataSchema constraints or forms.
`WotThingModelTemplate.SubstitutePlaceholders` replaces placeholders in
already selected template JSON. A whole-value placeholder keeps the supplied
JSON type; a placeholder inside a string accepts string, numeric, or Boolean
values. It never substitutes member names, fetches URLs, or expands replacement
text recursively. It does not generate a complete Thing Description.
`PrepareCapturedPartialThingDescriptionAsync` applies those values to a
captured Thing Model, removes the model type and optional markers,
and retains other types and affordances. Model type values are identified
under the captured context, including aliased type values. An overload
accepts exact authored `tm:optional` pointers to omit before evaluating
placeholders in those affordances. It recognizes aliases from the captured
context and removes the authored optionality member from the result.
For a supported `tm:extends` chain, it uses the exact captured parent
Versions, retains the selected model's identity, and removes its extension
link. Every layer must use the same ordered context entries and type terms.
Supported entries are absolute context references and inline mappings of
simple term names. A definition can be an absolute IRI string or an object
with an absolute `@id`, a supported `@type`, and a single or compound
`@container`. The order of keywords in a compound container does not
affect matching. A term with an absolute HTTP(S) `@id` can also carry a matching
inline `@context` object under the same rules, unless it defines the Thing
Model type marker. Derivation rejects a scope attached to a Thing Model
marker it removes, including scopes defined in captured remote contexts.
Matching `@language` and `@direction` defaults are supported in inline
contexts and on literal terms. Language tags compare without case; explicit
null resets must match. Inline contexts can specify JSON-LD `@version` 1.1,
an absolute HTTP(S) `@vocab` or its null reset, and `@protected`. Terms can
also specify `@prefix` and `@protected`. Other directives are not supported. Member order
within those objects does not matter; context entry order does. An
ancestor, imported model, or selected model can use a relative context
reference if it resolves against its captured HTTP(S) document base to the
same absolute context URI used by the other layers. In the derived result,
relative references in the selected context become absolute so deployment
does not retarget them. Different context URIs can also match when both are
captured with the same explicit document base and exact bytes, and those
bytes define an object context without imports or nested scopes. A string
and a one-element array with the same term
match. Different spellings of the Thing Model marker match when the captured
context identifies both as `tm:ThingModel`. Other type terms must still match
in order. The derived result does not merge or reorder the selected context
or non-model type terms. It inherits the nearest declared WoT `support`
contact unless the selected model declares its own. Inherited relative
contact URIs resolve against the declaring model's Thing-level base or
captured document base; absolute contacts keep their spelling. A differently
defined `support` term is not treated as a WoT contact.
It also inherits root titles and descriptions,
Properties with plain DataSchemas, and Actions and Events with their plain
payload schemas and Action flags. Inherited definitions cannot carry scoped
contexts. An inherited optional affordance can be omitted before
placeholder substitution. An ancestor can declare `tm:optional` under `@nest`
when the wrapper contains no other declarations. If the wrapper also carries
other members, preparation reports the composition as unsupported. A plain scalar
Property inherits constraints it does not redeclare and may narrow its
numeric type, bounds, `multipleOf`, string lengths, or `enum` and `const`
value set. The resolver checks each layer against its effective parent using
exact numbers. A derived array Property can narrow `minItems` and
`maxItems` or add `items` when the parent has none. It cannot replace an
inherited `items` schema. A derived object Property may add named property
schemas but cannot replace or remove inherited definitions. If it declares
`required`, the list must retain every inherited required name. A Property
may add a missing `oneOf`, even without an explicit schema type, but cannot
replace or remove inherited alternatives. A derived structured Property can
narrow `enum` and add a missing non-null `const`. It must preserve existing
constants and keep the effective constant in the effective enumeration.
Object member order does not affect equality, array order does, and numbers
are compared exactly. A derived model may override the `title` and
`description` of other inherited affordances, or merge their `titles` and
`descriptions` language maps, but cannot change their
payload schemas or flags. Supported same-document imports and imports from
compatible standalone captured models resolve in their declaring layer before
inheritance. A resolved definition must still satisfy inherited constraints.
Plain Thing-level and affordance forms can be inherited. Relative `href`
values resolve against the exact declaring Version's captured base and
context; absolute `href` values are preserved. These forms may carry
operation, media and subprotocol hints, OAuth2 `scopes`, and standard
response declarations. Form scopes retain their authored string or array
representation.
Completion checks that additional responses name a declared schema.
An explicit form security selection keeps its scheme names if they resolve
in the declaring layer. The result retains supported named definitions
without permitting later layers to replace them. An inherited form without
an explicit selection keeps its declaring layer's effective Thing-level
security. Inherited combo schemes can use `oneOf` or `allOf` over distinct
names visible in their declaring layer. Cycles and references to names added
only by descendants are rejected. The nearest authored default also applies
to the derived Thing
if it declares none of its own. Relative OAuth2, bearer and proxy endpoints
in inherited definitions resolve against their declaring model's base.
Absolute endpoints keep their authored spelling. No endpoint is contacted
and references with user information are rejected. Binding-specific fields
and scoped response contexts are not inherited. Inherited forms are
not replaced. URI templates with a fixed route are rebased using the
declaring Version's captured document base without expanding variables.
An ancestor's absolute Thing-level `base` takes precedence for its inherited
forms and ordinary Web Links. It does not replace the selected model's `base`
or retarget captured dependencies. Templates that can change the fixed URI
structure and other context-dependent definitions still need separate
composition. Root and affordance language
maps retain unmentioned translations.
A derived translation replaces the matching BCP 47 tag regardless of case;
each authored map must use distinct tags.
Inherited Web Links with standard link fields are copied in base-to-derived
order. Absolute `href` and `anchor` values keep their authored spelling.
Relative ones become absolute in the derived description, using their
declaring Version's captured base and context. The selected model's own
ordinary links and the retained source documents are unchanged.
Root `schemaDefinitions` and `uriVariables` retain inherited names and accept
new ones without replacing existing definitions. Inherited URI variables use
scalar DataSchemas. Host-supplied forms can reference these inherited schemas
and variables during completion.
Affordance-local `uriVariables` stay local when inherited. A later model can
add names to that scope but cannot replace an inherited variable schema.
Same-document imports between scalar properties in one authored
map are applied before substitution. The helper does not materialize imports
in an omitted affordance unless a retained affordance depends on them.
Same-map imports can also copy plain object, array, and type-optional
DataSchemas. These imports
may change titles and descriptions, narrow a top-level array's item
bounds, or add property schemas and `required` names to a top-level object.
They cannot replace or remove existing property schemas. They retain the
copied schema's `oneOf` alternatives, numeric constraints, and
unsigned 32-bit item and string length bounds.
An object need not declare `properties`, and an array need not declare
`items`. The import does not synthesize either member. A patch can supply
missing `items` as a schema or tuple, but cannot replace or remove inherited
`items`.
A patch can add a missing top-level `oneOf` without declaring a `type`.
It cannot replace or remove inherited alternatives. A scalar with added or
inherited alternatives can still narrow its other constraints.
They also retain scalar value constraints and defaults, string patterns and
content annotations, and access flags without interpreting them.
Structured `enum`, `const`, and `default` values are copied as data, not
interpreted as schema patches or checked against the schema.
An `enum` override may add a new enumeration or keep a subset of an
inherited one. Value comparison is exact: object order is ignored, array
order is preserved, and numbers are compared without rounding.
A patch can add a missing non-null `const`, but cannot replace or remove
an inherited constant. A changed enumeration or constant must leave the
effective `const` in the effective `enum` when both are present.
They do not support nested imports, scoped contexts, or forms.
A same-category action or event import copies plain authored data schemas
and action flags, including empty schemas and schemas without an explicit
`type`. Its overrides are limited to titles and descriptions.
A `tm:ref` chain can also copy a plain affordance across standalone
captured Thing Models when all use the same ordered type terms and absolute
context references, and the same authored affordance-map name. A Thing Model
type term can be a captured alias. Additional type terms must be absolute
IRI spellings or compact IRIs and are retained in the output.
Scalar overrides must satisfy the same constraint checks as local imports.
Structured imports permit presentation overrides and the narrowing
described above.
The helper uses the selected captured Versions without making requests or
merging contexts.
It checks scalar types,
including the explicit `null` type, numeric bounds, unsigned 32-bit string
length bounds,
and whether scalar `enum` and `const` overrides widen the allowed set.
An import can add a `pattern` or `format`, but cannot remove or change
one it inherits. The helper does not compare the meanings of patterns
or formats.
Scalar defaults and string content annotations are carried through the
same merge. The helper does not decode content or validate default values
against the resulting schema.
Localized `titles` and `descriptions` merge by authored key before
placeholder substitution. An explicit `null` in an import patch removes
the corresponding translation or map.
An explicit null in a local import patch removes the numeric member before
the helper checks whether the effective constraint has widened.
Imports with scoped contexts, forms, or structured schemas, and unresolved
extension or submodel composition, are not supported by this helper.
`WotThingDescriptionCompletion.Complete` fills missing forms and security
metadata from explicit host configuration without overwriting authored
declarations. The merged output must fit the result byte limit before the
helper validates its completed security references and affordances. Nested
DataSchemas reject inverted item and length bounds and
contradictory inclusive or exclusive numeric bounds using exact comparisons.
The host can add named security definitions alongside existing
ones or supply a missing absolute `base` or `version.instance`. If `version`
is present, `instance` must be a string; the authored `version.model` stays
unchanged. The supplied base applies to all
relative TD references, whose authored spelling is preserved. The helper
checks the required title, any supplied absolute identity, form target
syntax, and security name references
without making requests, including nested `combo` schemes. Form operations
must match their owner; Thing-level forms require an explicit operation.
An authored `contentType` must be a concrete media type with no duplicate
parameters. Content coding and subprotocol names are retained as supplied.
Primary form responses require a media type. Additional responses can
reference a declared schema by name. The host can add named
`schemaDefinitions` for its responses without replacing authored names.
The helper does not interpret
protocol-specific response codes or validate payloads against that schema.
The host can add missing `uriVariables` entries at Thing or affordance
level without replacing existing entries in the same map.
Declared variables and their `oneOf` alternatives cannot use object
or array types. Each form template variable must be declared at Thing or
affordance level, or named by an effective URI security scheme, but not
both. Completion preserves the template without expanding it.
OAuth 2.0 security definitions require a flow. The `code` flow requires
`authorization` and `token`; the `client` flow requires `token` and omits
`authorization`. Completion checks endpoint references without resolving
or contacting them. It checks that form and OAuth 2.0 `scopes` are strings
or arrays of strings and preserves their authored form. It does not check
scope membership or acquire tokens.
Completion also checks credential locations for `basic`, `digest`,
`apikey`, and `bearer`. Among those schemes, only `apikey` supports `uri`
placement. Digest `qop`, when present, must be `auth` or `auth-int`.
Credential `name`, bearer `alg` and `format`, and pre-shared key `identity`
must be strings when present. Bearer `authorization` must be a URI or IRI
reference. Completion neither restricts algorithm names nor contacts the
authorization endpoint.
Security definitions also validate `proxy` references and localized
descriptions, including on vendor-defined schemes. Completion does not
contact the proxy.
Completion checks authored `created` and `modified` timestamps against
RFC 3339 and checks `support` and `profile` reference syntax. It preserves
those declarations without resolving their references or checking profile
conformance.
Semantic `@type` annotations on the Thing, its affordances, DataSchemas,
and security definitions must be strings or arrays of strings. Completion
preserves the terms without expanding them or fetching their contexts.
For an authored root `@context`, completion checks context references and
the syntax of inline `@language`, `@base`, `@direction`, `@version`,
`@import`, `@propagate`, and `@protected`. It does not require a TD context
marker on partial input, apply the inline base, load imports, or validate
context mappings.
Completion checks that Property `observable` and Action `safe`,
`idempotent`, and `synchronous` are Boolean when present. It checks the
object shape and declared types of Property, Action, Event, URI variable,
and named DataSchemas, including nested `properties`, `items`, and
`oneOf`. It checks the value types of standard constraint members, such as
`required` and numeric bounds. Item counts and string lengths must fit the
WoT TD 1.1 `unsignedInt` range (0 to 4,294,967,295), and `multipleOf` must
be positive. It does not insert defaults, compare constraints for
consistency, or validate payloads.
Completion checks authored Web Link objects, including the reference syntax
of `href` and `anchor`, concrete media types in `type`, and the value shape
of `hreflang`. A link with `sizes` must have the `icon` relation and list
positive dimensions as `heightxwidth`. Completion preserves link order and
references without resolving them or applying relation-specific cardinality
rules. It checks BCP 47 syntax in `hreflang` and in `titles`
and `descriptions` maps without checking registration or changing tag case.
Thing IDs, form targets, and OAuth 2.0 endpoint references may contain
internationalized characters. Completion preserves their spelling and
still requires Thing IDs to be absolute.
Full TD and protocol validation remain separate.
`ValidateCapturedNumericPropertyOverridesAsync` checks authored numeric
`type`, inclusive or exclusive bounds, and `multipleOf` overrides in those layers without
rounding decimal values. It interprets bound aliases under each declaring
model's captured context, recognizes expanded DataSchema types, and rejects
duplicate bounds or competing types. For integer properties it compares the
actual allowed integers, including any `multipleOf` constraint, rather than
the fractional boundaries. It rechecks Publication access for the Models
used before reporting success. It does not expand
imports or validate an entire Thing Model.
`DeriveCapturedThingModelLineageAsync` lists the distinct WoT identities of
direct Thing Model targets selected by captured authored references. It checks
each selected document's authored `id` against its retained `wotid` when
present, and rechecks retained Publication access for the source and targets.
It does not use the producer's `derivedfrom` index or include local
references, transitive dependencies, or projection sources.
Before publishing an authored Version, call `PrepareCapturedWotIdentityAsync`
with the graph and its source node. It returns `wotid` and, when direct
model targets exist, `derivedfrom` in first-occurrence order. Supply existing
Version metadata to reject a missing or changed identity and an inconsistent
index before writing. It checks TD 1.1 context and TM declaration markers
without rewriting the Document. Ordinary storage does not run this optional
check or claim full W3C validation.
`OverlayGraphThingModelReferenceAsync` applies the Thing Model's RFC 7396
merge rule along a captured ordinary `tm:ref` chain. Every link in the chain
must carry an explicit JSON Pointer fragment. Version floors affect selection
but are not copied into the imported definition. Other sibling values replace or
merge into the target definition, and null removes a member. A chain that
returns to the same captured object is rejected, as is an object with more
than one ordinary reference. `Target` retains the exact
immediate target. `Definitions` lists the exact authored definitions in
reference order, including each document URI, Version, pointer, and reference
member name. The depth limit applies to merged and copied containers, including
arrays. Before returning, the overlay rechecks Publication access for
the exact definitions used. It does not expand references in nested members,
relocate bases, or produce a resolved Thing Model.
Shared work, source-context, hop, input and aggregate graph-size limits apply.
When an external edge would exceed the hop or traversal-depth limit, traversal
stops before acquiring its target, even when that target is already in the graph.
The graph rejects projection-source cycles, including document-local sources
and aliases of the containing Version. Ordinary reference edges do not create
projection-source cycles. This check does not compose nested plans.

`WotPublicationClosure.ValidateAgainstGraph` compares entries and bindings with
that independent graph. It requires the exact authored pointer, canonical
operator, original href and selected Version identity for every edge. Missing,
extra, local or unreachable bindings and indistinguishable Version XIDs from
different captured Registries reject.
When a graph Document came from an opened Publication, capture and comparison
recheck that Publication's retained context and exact Version access.
It also rejects captured Thing Model extension chains with a cycle,
multiple parents, or a target that is only a fragment.

`ValidateCapturedBindingsAsync` rediscovers occurrences from the caller's entry
documents and classifies their URI identities before consulting the bindings.
For each occurrence, the binding identifies an exact Version of the classified
Resource. When the target is an alias, the binding names the Resource that owns
the target Document, not an alias-Version path. Once an association is captured,
the method does not select a default or substitute a different Version. It
checks applicable authored floors and compatibility lines before traversing
the bound fragment. Incremental targets require an authored compatibility
line even when their URI identifies the exact Version. The method also
checks projection digest pins against that Version. Traversal and comparison
use one operation budget. Exact-Version URI associations must agree with
the binding. Bound SemVer prereleases require an effective prerelease floor
or `allowPrerelease: true`. The opt-in does not waive the floor or cause
Version reselection. Raw exact replay does not apply those checks.

These graph checks do not establish complete syntactic-subtree discovery or
general pinned offline composition. To admit a required WoT closure extension,
create `WotPublicationGraphValidator.ForBoundSources` with retained inputs.
For projection plans, use `ForBoundSourcesWithProjectionValidation` with
an ordinary TD/TM validator. Pass `validator.ProfileValidators` as
`extensionValidators` and both `WotPublicationClosure.ExtensionUri` and
`WotPublicationClosure.DocumentIdentitiesUri` as `requiredProfileExtensions`.
Neither mode is enabled by default.

`ResolveCapturedLocalReferenceAsync` revalidates an ordinary authored reference,
derives its floor and compatibility line under captured contexts, and applies
them only to the retained containing revision. SemVer floors use the document's
authored model or instance version; TD floors also enforce the major cap.
Incremental references require their own explicit line and compare the optional
numeric floor with the containing Registry revision. Neither root lines nor TD
version fields supply an incremental dependency requirement. The method makes
no source request and never selects a different Version. Missing fragment
targets and unsatisfied or malformed requirements report an error.
Captured graph traversal applies this check to local ordinary references while
excluding projection selectors, which retain their separate source semantics.
Local references still do not create closure bindings.
During capture and projection selection, the resolver reuses member meanings
already expanded from the same retained document and captured contexts. New
probes, lookups, and output construction still share the operation's limits.

`AcquireCloudEventSubjectAsync` takes a parsed CloudEvents WoT source query, a
subject pointer and one authorized Thing Description Resource collection.
Complete Version metadata establishes each Resource's `wotid`, so an explicit
`wotversion` does not depend on an available default. Without that parameter,
selection uses the captured Core default even when a higher SemVer exists or
the default is a prerelease. Missing Resources, exact Versions or defaults
report `not-found`; competing Resources and incomplete collections fail before
document acquisition. Additional query parameters remain uninterpreted. The
selected Version's Document must be the published resolved TD view required by
the CloudEvents WoT profile. The method applies the subject pointer only to
those bytes; it does not compose authored sources or follow live dependencies.
Source acquisition and pointer selection use the captured model, authorization
owner and one finite read budget.

`ResolveLocalAsync` retains the containing revision even after its source is
disposed. For a Document from an opened Publication, it rechecks retained
access before reading and before returning the revision. For SemVer, it
checks the stored document's identity, parses exact bytes with
duplicate-name rejection, and reads `version.model` for a TM floor or
`version.instance` for a TD floor. Caller-supplied revision claims cannot replace
those fields. A failed floor does not reopen the source to select a different
Version. Parsing consumes cumulative work but does not recharge input bytes,
objects or requests already consumed by acquisition. Object, JSON-depth, work
and output limits remain finite; cancellation propagates.

`SelectFragmentAsync` accepts a leading `#`, with `#` alone selecting the root.
It decodes percent-encoded UTF-8 once before decoding JSON Pointer tokens.
Object names are case-sensitive; array indices use canonical nonnegative decimal
syntax. Explicit JSON null is a successful selection; a missing target fails
without selecting another Version. Malformed fragments, duplicate JSON names
and document-identity mismatches fail before a value is returned. The input
fragment consumes bytes and an object from the shared budget; the retained
document is parsed again with cumulative work and depth limits but is not
recharged as acquired input. Fragment lookup also charges work for the object
members and array positions traversed. The output limit applies to the selected value's
encoded JSON bytes. Fragment selection does not change the full-document digest
or require a live source. For Documents from an opened Publication, selection
rechecks retained access before reading and before returning the value.

The URI-reference overloads establish locality before selecting a Registry
Version. Their JSON-LD overloads use the captured source bytes and explicit
captured contexts; they do not fetch contexts from a live endpoint.
For ordinary `tm:ref` and `td:ref` occurrences, compare the fragment-free
resolved URI with the selected source base, not a retrieval alias. A TD's
embedded `base` takes precedence over the Version association. A TM uses
the association. A reference to a different URI needs its own binding
even when that binding ultimately identifies the same captured Version.
`ResolveAsync` rejects local requests; `ResolveLocalAsync` rejects Registry
pins. Acquisition stays within caller-authorized sources, and external document
descriptors are not dereferenced. These URI-reference overloads do not admit
Publication extensions or compose a resolved view. SemVer acquisition, local
resolution and fragment cases passed managed execution on both frameworks and
native execution in the complete Federation suite on .NET 10/Windows x64 at
`6d143c4`. Other native cells remain unqualified; the package-consumer fixture
does not yet exercise these methods.
See [native evidence](native-aot.md#current-evidence-and-uncovered-cells).

`WotIncrementalVersionAllocator.Assign` calculates the proposed D3 allocation
from a supplied watermark. A canonical authored positive integer must exceed
that watermark; absent or noncanonical authored values generate its successor.
The helper uses arbitrary-precision arithmetic within Core's 128-character id
limit and rejects sequence exhaustion, invalid captured counters and supplied
ids that disagree with the assignment. It never reconstructs deleted history
from retained Versions. A publication owner must commit the returned watermark
atomically with the bytes, fixed metadata and Core state, retaining the counter
after Resource deletion. This pure function does not perform that transaction.
Existing built-in WoT models retain SemVer. Assignment cases passed managed
execution on both frameworks and native execution in the complete Models suite
on .NET 10/Windows x64 at `af72b7f`.

Use `WotRegistryProfiles.Compile(WotVersionProfile.Incremental)` to provision
an incremental endpoint explicitly. Its read-only `wotversionprofile` marker
fixes the profile; Resources use manual Version ids and multiple roots without
a Resource-wide compatibility claim. New revisions require complete TM or TD
bytes. The engine stores its allocation watermark in the same generation-checked
batch as Documents, fixed metadata, model state and outbox records. Deleting a
Version, Resource or Group retains the watermark, including across file-store
restarts. An exact explicit replay does not advance it; changed bytes or a changed
line fail. Concurrent publications cannot commit the same allocation, and a
known-not-committed conflict can be retried against the new state. Missing,
malformed or inconsistent retained allocation history fails instead of restarting
the sequence.

`RegistryResult.WotRevisions` returns the exact Version XID and `sha256:`
digest for each incremental TM or TD Document published or replayed by the
operation. The digest covers the stored bytes, including whitespace. A
nested write returns receipts in ordinal XID order. They are provisional
until the operation commits. Metadata-only changes and reads return none.
For a single Document write that returns the published bytes, the HTTP
adapter sends `xRegistry-versionid` and the corresponding SHA-256
`Content-Digest` in HTTP structured field syntax. A metadata response does
not carry a digest for a different representation.

An incremental revision's `compatibilityline`, including absence, is fixed at
creation. Authorized metadata can supply an absolute URI; a document declaration
using the expanded `http://opcfoundation.org/UA/WoT-Binding/compatibilityLine`
IRI must agree exactly. The publisher recognizes the TD 1.1 context, inline
prefixes, explicit `@id` aliases and `@vocab` for root selectors. A later
prefix binding does not change an earlier alias. The server does not retrieve
remote contexts or imports. An unresolved context prevents using a compact
binding declaration until a context reset. Supply expanded IRIs or reviewed
metadata when the document needs other context processing.
A lineless revision can be stored and read directly,
but cannot satisfy automatic line selection; its publication diagnostic is
available through `RegistryResult.Notices`. A successful Document publication or
exact replay without a line returns `wot-line-ineligible` against the assigned
Version path, with the message "This revision is not eligible for automatic
compatibility-line selection." Nested publications report each affected Version
once. Reads, metadata-only changes, deletion and SemVer publication do not emit
this notice.

Notices are operation advisories, not stored Registry metadata or new wire
fields. `PrepareResponseAsync` receives proposed notices before persistence
publication; a host must not report them as committed until `ExecuteAsync`
returns successfully. The HTTP adapter writes structured Warning events under
`XRegistry.AspNetCore`, event `RegistryOperationNotice`, after that return.
These events carry `Code`, `RegistryPath` and `Message`; HTTP status, headers
and Document bytes retain their existing representation. Applications calling
the engine directly consume the immutable notices from the returned result.

The full managed gate passed 10,666 cases and 283 tooling tests for this
publication slice at `7e84cad`. Complete Server and Storage.File suites also
passed native execution on .NET 10/Windows x64 at `f97af1b`, including all 28
incremental publication cases and all three file-backed deletion/restart cases.
Other native cells and complete incremental-profile qualification remain open.

For incremental selection, set the captured `WotVersionResource.Profile` to
`Incremental` and supply each candidate's authorized `CompatibilityLine`. An
unpinned request requires its own `CompatibilityLine`; no root line or authored
TD model version is inherited. An optional `MinimumVersion` uses canonical
positive integer syntax within Core's 128-character id limit. Selection uses
the highest numeric revision in that exact line, unless a sticky Core default
must be checked instead. A conflicting sticky default fails without falling
forward. Incremental TDs have no SemVer major cap or prerelease filter.
When acquiring bytes through `WotRegistryResolver`, configure the
[Incremental claim policy](wot-versioning.md#incremental-claim-admission).
An asserted line in Registry metadata alone no longer authorizes selection.

`WotVersionResource.DefaultVersionSticky` is nullable: `null` means that the
captured Meta omitted the value. Unpinned SemVer and incremental selection
report `unavailable` after validating the applicable floor and line rather than
assuming the default is non-sticky. `WotRegistryResolver.ResolveAsync` reports
`FederationErrorCode.Unavailable` with diagnostic `defaultversionsticky` and
does not acquire a Document. Explicit Version and digest pins, captured
exact-Version URIs and CloudEvents Core-default selection do not depend on the
sticky flag. This behavior does not decide whether producers may omit the field.
The Core document-view representation remains under discussion in W31.

Version-id pins override line/floor selection; digest pins compute actual byte
digests and choose the highest numeric matching revision, regardless of line.
Neither falls back to unpinned selection. The result retains the effective line
and profile with the revision, full-byte digest and origin. Equal numbers from
different origins are different revision identities. `ResolveLocalAsync` uses
that retained number and line, ignores forged containing-revision inputs, and
never substitutes another Version or reads the source again. URI/base/JSON-LD
processing is still caller-owned; the new tests use parsed references and
trusted provider metadata rather than claiming complete reference processing.
The full managed gate for this selection/acquisition slice passed 10,748 cases
and 283 tooling tests. At `c196737`, complete Models and Federation suites
passed 985 and 636 native cases on .NET 10/Windows x64, including all 31
incremental selector cases and all 10 incremental provider cases. Both ran
without IL diagnostics or JIT compilation and rejected their managed controls.
This does not qualify the other native cells or complete URI/context processing.

Live HTTP workflow tests now publish TM and TD revisions through
`XRegistryHttpClient` and `MapXRegistry`, then acquire them through
`HttpFederationReadSource` and `WotRegistryResolver`. They cover exact line
selection, sticky failures, raw pins, numeric digest ties, exact replay and
local resolution after source shutdown. Rejected byte, line and revision-id
changes return Core problem codes with their required arguments and do not
consume the next allocation. Document-view navigation to uninlined entities
remains opaque URL data; it is not followed or mistaken for a missing pointer.
These workflows use parsed reference requests.
At `306e6cd`, the complete HTTP suite also passed 421 native cases on
.NET 10/Windows x64, including all 28 incremental workflow cases, with zero IL
diagnostics or JIT compilation and a rejected managed control.

Six additional TM/TD workflows use `LocalRegistryPersistence` over
`LocalFileStore` through three separately opened and closed HTTP hosts and
adapters. An authored revision above the 64-bit range establishes the allocation
watermark. Preserving its history, deleting its Resource or deleting its Group
does not reset that watermark: publication after each reopen assigns the next
number. A retained Version pin still returns the original bytes; a deleted pin
fails without fallback. The complete managed gate passed 10,832 cases plus 283
tooling tests, including all 34 incremental HTTP workflow cases per framework.
At `449d229`, the complete HTTP suite passed 427 native cases on
.NET 10/Windows x64, including those 34 cases, with zero IL diagnostics or JIT
compilation and a rejected managed control. Orderly close/reopen does not
establish crash or power-loss durability, complete JSON-LD processing or
qualification of the other native cells.

## Choose the real seam

The supplied consumer uses an application-owned transactional record store:

```text
application record store
    -> ApplicationRegistryPersistence : IRegistryPersistence
    -> RegistryEngine + explicit IRegistryAuthorizationPolicy
    -> real Kestrel + MapXRegistry
    -> public XRegistryHttpClient
```

The adapter owns concurrency and durability and treats engine records as opaque.
It must preserve model envelopes, event/outbox state, correlation reservations,
and Documents.

```csharp
public interface IRegistryPersistence
{
    bool IsReadOnly { get; }
    ValueTask<IRegistrySnapshot> ReadSnapshotAsync(
        CancellationToken cancellationToken = default);
    ValueTask<IRegistryCommit> PrepareAsync(
        long expectedGeneration,
        IReadOnlyList<RegistryMutation> mutations,
        CancellationToken cancellationToken = default);
}
```

Point reads must not copy the entire Registry. Open Document streams outlive
snapshot disposal. `RegistryMutation` distinguishes preserving, replacing and
removing a Document. Input streams remain caller-owned and are consumed during
preparation. A candidate publishes all records or none, rechecks the expected
generation, and does not report cancellation as rollback after publication.
Unknown commit outcomes are not retry opportunities.

```csharp
var engine = new RegistryEngine(
    new RegistryEngineOptions
    {
        RegistryId = "application-registry",
        PublicRoot = configuredPublicRoot,
        Model = RegistryModel.Compile(modelSource),
        AllowAnonymousReads = false
    },
    applicationPersistence,
    applicationAuthorization);

// Authentication middleware must populate a trusted HttpContext.User first.
app.MapXRegistry(engine, new RegistryHttpOptions
{
    MountPath = "/registry",
    AuthenticationChallenge = "Bearer"
});
```

`PublicRoot` is trusted advertised metadata, never inferred from request Host.
The engine does not dispose application persistence, policy services, or caller
Document streams. Results own metadata and Document bytes independently.

An existing authoritative endpoint whose operation/lifecycle semantics cannot
store the local engine's opaque state is not made pluggable by implementing
`IRegistryEngine`. It needs an application-specific HTTP adapter/forwarding
layer, or a read-source adapter for read-only acquisition. This integration
work is tracked in the [roadmap](roadmap.md#integration-work).

## Executable package consumer

`eng\test-embedding-packages.ps1` copies `tests\PackageSmoke\Embedding*` into
isolated consumers that reference the thirteen generic runtime NuGets:
Core, Client, Server, AspNetCore, Models, Validation, Storage.File, Federation,
Publication, Publication.Server, and the File/Git/OCI bindings. The OPC UA
package is excluded from this NativeAOT consumer gate pending binding-specific
AOT qualification; its behavior is tested through `XRegistry.OpcUa.Tests`. The
consumers have no source ProjectReferences, TUnit, or OPC UA dependency. The
gate also rejects Newtonsoft.Json and dotNetRDF in the restored dependency
graph or in assembly-reference evidence. These libraries are used only by the
Federation regression tests for the retired JSON-LD processor.
Retained assets use short, hash-derived paths; the inventory records the
original NuGet package, asset path, and content hash.

The application persistence is process-local copy-on-write storage bounded to
256 records/1 MiB, 64 KiB per Document, and 64 KiB per metadata value. It is not
crash durability or multi-process coordination. The HTTP fixture uses literal
loopback, generated bearer credentials, ASP.NET authentication, and an explicit
Core policy; identity headers are not trusted.

The 27 named cases cross public package seams and cover:

- authentication/authorization, exact HTTP dispatch, model-aware metadata,
  caller-owned streams, atomic publication, cancellation and lease lifetimes;
- real SQLite initialization/reopen and Document preservation;
- authorized File reads and File-backed OCI layout selection;
- verified SHA-256 Git pack/tree/blob reads with no Git executable;
- exhaustive 99/98-object OCI closures and external descriptors;
- live HTTP federation, escaped identities, and pre-dispatch malformed-ID
  rejection;
- Publication manifest integrity and retained channel replay;
- actual runtime module inventory: native SQLite is allowed; a native Git
  backend is not; and
- ordinary and feature-masked managed JIT negative controls.

`EmbeddingFixtureInputs.json` pins independent mapping, OCI, Git, and license
inputs by length and SHA-256. Expected OCI object counts and Document bytes are
not obtained from the package producer. The live federation fixture uses the
actual bound loopback Registry root and retains wire XIDs while comparing
decoded ordinal identities.

## Run the development package gate

```powershell
python -m unittest discover -s tests\Tooling -p "test_embedding*.py" -v
pwsh -NoProfile -File eng\test-embedding-packages.ps1 -RuntimeIdentifier win-x64
```

The default executes net8.0 and net10.0. `-Framework` narrows a diagnostic run.
The script accepts Windows/Linux x64/ARM64 but rejects a RID that does not match
the actual host/process architecture.

`-WorkRoot <absolute-existing-directory>` selects the filesystem for SQLite
stores and controlled native File/OCI copies. The driver creates and removes
only a unique child; caller sentinels, siblings, and the supplied root remain
owned by the caller. Without `-WorkRoot`, the same policy uses the run's
artifact directory. Selecting a path does not bypass the File store's NTFS/ext4
policy.

`-ArtifactsRoot <absolute-existing-directory>` places the unique evidence run,
fresh feed, build outputs and run-owned caches below that directory instead of
`artifacts\embedding`. The gate preserves the supplied parent. This also keeps
temporary storage on a caller-selected volume without reusing another run's
feed or cache.

`-DependencyFeed <absolute-existing-directory>` restores third-party
dependencies from a trusted local NuGet feed when NuGet.org is unavailable.
Both builds still restore into fresh caches, and the consumer still obtains
all `XRegistry*` packages from the newly built feed.

Each run:

1. Fingerprints selected package source/configuration and probe inputs, then
   packs all thirteen packages into a fresh local feed with isolated outputs.
2. Rejects source changes during packing, resolves literal package versions,
   and restricts `XRegistry*` to the fresh feed using package-source mapping.
3. Performs normal lockfile-free NuGet restore into an isolated cache and
   publishes each consumer, requiring ILC execution and zero `warning IL...`.
4. Matches restored runtime assemblies to nupkg entries and executes all 29
   behavioral cases, including publishing and reopening a WoT view and
   resolving a CloudEvent subject against its retained Version.
5. Runs ordinary and feature-masked managed controls; each must exit before
   side effects with a positive JIT compilation count.

The native guard independently checks both dynamic-code flags and
`JitInfo.GetCompiledMethodCount()`. Evidence includes package/source/fixture
hashes, inspected assets, module observations, generated consumer inputs,
native and managed binary hashes, publish logs, requests, and reports. Only
explicitly owned caches and work children are removed.

## Current evidence and limits

All eight generic package-consumer cells in
[native run `41044488180`](https://github.com/marcschier/xregistry-dotnet/actions/runs/41044488180)
passed at source commit `c7ff0146084dd85272e13073a00f5706a276139f`:
.NET 8/.NET 10 on Windows/Linux x64 and ARM64. Each cell executed all 27
native cases and both managed negative controls. The run retains source,
package, binary and execution evidence in its `native-all-packages-*`
artifacts. This is development qualification of the consumer fixture, not
full native test-suite coverage or release qualification.

The refreshed artifacts were also checked against their source commit and
actual executable hashes. Each cell retains its own raw source inventory;
Git's declared text line-ending rules account for platform-specific checkout
bytes without changing those inventory hashes.

The development runs at `D:\temp\97aa2a5176f5` (net8.0/win-x64) and
`D:\temp\cac5584c2f5c` (net10.0/win-x64) each passed all 27 native cases,
with zero JIT compilations and no IL warnings. Ordinary and feature-masked
managed controls produced the expected JIT-rejection results. The net8.0 run
records source SHA-256
`624cfa48c114fba88cb745b5b3c36550c9902441479ca4009693e129832e94ba`;
each run retains its own source and package hashes. These are development
receipts, not release qualification. The OPC UA package is excluded and has
no NativeAOT qualification.

The .NET 8 Federation and Publication packages use framework-provided
System.Text.Json. Their previous unnecessary dependency on the 10.x package
made the ASP.NET Core 8 JSON-option initializer emit IL2026/IL3050 during native
compilation. Removing those dependencies resolves the package-consumer warning
gate without suppressing warnings or altering the HTTP host. A test host or
application that independently selects packaged System.Text.Json 10.x still
requires separate qualification.

This evidence does not establish power-loss durability, arbitrary authoritative
dispatch, immutable live HTTP federation, complete protocol conformance, or
production TLS/authentication. The OPC UA
binding has live-server coverage for its tested Session, operation, event
Subscription, and two-server external-target paths, but has no NativeAOT
qualification. Core API views and NodeSet projection remain unimplemented;
endpoint-security policy must be selected by the host. Proprietary extension
adapters remain application-owned. Outstanding qualification is in the
[roadmap](roadmap.md); predecessor feeds and infrastructure-blocked attempts are
in the [changelog](changelog.md#package-consumer-checkpoints).
