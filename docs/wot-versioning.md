# WoT versioned references

`XRegistry.Wot` resolves Thing Model (TM) and Thing Description (TD) references over caller-supplied Resource snapshots. It returns the exact `(wotid, versionid, contentdigest, origin)` selection without acquiring documents, rewriting their bytes, or depending on registry storage. The caller supplies one Resource per `wotid` in its chosen registry and Group scope and remains responsible for authorization, document acquisition and digest verification.

The implementation follows the [WoT Registry Service 1.0-rc4 draft, sections 1.3 and 5.4](https://github.com/xregistry/spec/pull/571). The [resolution evidence](../tests/XRegistry.Core.Tests/Wot/Resolution/README.md) separates the current shared collection from the implementation-owned regression corpus. Source identities and file hashes are recorded in its manifest; neither the examples nor the informative design notes replace the specification's requirements.

## Import legacy Resources without changing pins

This procedure applies to operator-owned data, not to earlier library
releases. Keep the legacy collection separate. Before cutover, inventory
every Resource, Version, `ancestorid`, default and exact path. Capture the
authored bytes, content type and publisher identity for each Version.

1. Check each Thing Model against all earlier revisions. Copy compatible
   roots into one SemVer lineage, oldest first. Give incompatible major
   versions distinct Resource IDs and distinct major-version `wotid` values.
   If that would require editing an authored `id`, stop and obtain a distinct
   publication from the publisher. Do not rewrite the captured document.
2. POST the original bytes to each new Resource with explicit `wotid`.
   Do not reuse manual Thing Description Version IDs. Use `version.instance`
   when supplied and the generated ID otherwise. Record each old exact path
   and the returned Version path in a durable migration manifest.
3. Reopen the destination. Compare every exact Version byte for byte,
   verify the ancestor chains and read back each default. Do not enable
   `singleversionroot` on an unresolved multi-root Resource or advertise
   it as conforming. For a fresh single-root collection, verify these
   conditions before making the collection available to callers.

The manifest records a correspondence, not a redirect. It does not
guarantee availability of the old paths. `LegacyRootsMigrateByCopyWithExactPinsAndIndependentDefaults`
exercises this procedure with compatible roots, a separate major version
and both authored and generated Thing Description Version IDs.

## Normalize a reference

`WotReferenceParser.Parse` accepts one compact JSON link or definition-reference object. It recognizes `tm:extends`, `tm:submodel`, `type`, `td:extends`, `td:subthing`, `tm:ref` and `td:ref`. TM floors use `tm:minVersion`; TD-to-TD floors use `td:minVersion`. The [OPC UA WoT Binding draft](https://github.com/OPCF-Members/OPC10100-WoT/pull/56) also permits `uav:minVersion` as a target-kind-neutral alternative. This parser supports that compact term under SemVer, not arbitrary JSON-LD aliases or context expansion.

```csharp
using System.Text.Json;
using XRegistry.Wot;

using var source = JsonDocument.Parse("""
    {
      "td:ref": "https://example.org/things/lamp-definitions#/properties/status",
      "td:minVersion": "1.2.0"
    }
    """);
var request = WotReferenceParser.Parse(source.RootElement);
```

The floor is a sibling of `td:ref` or `tm:ref`, or a member of the link containing `rel` and `href`. A relative URI requires an absolute document base. The parser removes the fragment from definition-reference lookup targets; the caller retains the original reference and applies its fragment after version selection. It does not expand JSON-LD contexts, walk a document, or implement composition operators.

When a definition reference resolves to the same document as the supplied base URI, excluding the fragment, the parser sets `IsDocumentLocal`. Supply the containing document's base even for absolute references so the parser can distinguish local references from external lookup. Direct callers can set the same property on a normalized request.

The captured graph checks a TD's `type` link count before matching targets.
It uses the TD's embedded `base` when present, otherwise the document
association base. A malformed embedded base cannot select a fallback.
Document URI matching retains host case, explicit ports and percent escapes.
A missing JSON Pointer target in a selected revision reports
`invalid-fragment`, not a request to try another revision. A `tm:ref`
import needs an explicit fragment, including `#` for the root.

For Incremental closure bindings, `tm:extends`, `tm:submodel`, `tm:ref`,
`td:extends`, `td:subthing` and `td:ref` each need their own compatibility
line. The numeric floor is optional. Check the bound revision against both
requirements before traversing any fragment, even when the captured URI
already names an exact Version. A valid floor does not turn a fragment into
a whole-model inheritance target.

Parsing validates the authored floor's syntax and target kind. A malformed floor produces `invalid-version`; a wrong-kind term or coexistence of `uav:minVersion` with either legacy term produces `invalid-floor`. Any `uav:compatibilityLine` on this SemVer reference interface produces `invalid-line`, including an explicit null value. A decimal revision string does not select the Incremental profile.

The Federation requirement readers check selector placement throughout
the referring document under its captured JSON-LD contexts. A floor at
the root or a selector on an unrelated sibling fails even when selecting
a different reference. Schema `const`, `default`, `examples` and `enum`
values are data, not reference occurrences.

The parser's authored-reference checks are distinct from raw exact replay. Callers constructing normalized `WotReferenceRequest` values directly can supply `FloorTerm`; omitting it means the normalized floor belongs to the indicated reference kind. `Resolve` honors a raw exact pin before deriving floors, including TD type-link floors. Retrieving pinned bytes does not validate the authored references in those bytes.

## Select a Version

`WotVersionResolver.Resolve` accepts snapshots, a normalized request and the registry origin. Optional arguments supply document-version context, one digest or Version-id pin, and prerelease opt-in. The existing positional constructors and resolution signature remain unchanged.

A document-local `tm:ref` or `td:ref` requires `WotDocumentVersionContext.ContainingVersion`: the exact revision being processed, its digest, and its authored `ModelVersion` or `InstanceVersion`. The resolver returns that revision without enumerating Resource snapshots, consulting defaults, filtering prereleases, or selecting another stored Version. With a floor, it compares the containing revision's authored model version for `tm:ref`, or instance version for `td:ref`; the TD major cap still applies. A missing authored version produces `unsatisfied`, and an invalid one produces `invalid-version`. Without a floor, no authored version is required. Local requests reject pins and non-definition operators as invalid API arguments.

```csharp
var localRequest = new WotReferenceRequest("td-ref", "urn:example:pump", "1.2.0")
{
    IsDocumentLocal = true
};
var context = new WotDocumentVersionContext(null, [])
{
    ContainingVersion = new("1.2.0", "authored", digest, InstanceVersion: "1.2.0")
};
var selection = WotVersionResolver.Resolve([], localRequest, origin, context);
```

External selection follows this order:

1. Find the Resource by its exact `wotid`.
2. Honor a caller pin. A digest pin chooses the highest SemVer among matching bytes; a Version-id pin chooses that exact Version. Pins bypass floor derivation, TD major caps, prerelease filtering and sticky defaults.
3. Derive the floor. For TD-to-TD references, only the explicit floor applies. Neither the referencing TD's `version.instance` nor its `version.model` supplies an implicit floor.
4. Honor a sticky default as-is. An unavailable default fails as `not-found`; a default outside the required range fails as `unsatisfied` without substitution.
5. Otherwise select the highest eligible Version. Prereleases, including generated ids, require a prerelease floor or caller opt-in.

A TD floor `X.Y.Z` admits Versions at or above the floor whose major is X. It excludes the next major's prereleases even with prerelease opt-in. For major zero, a floor of `0.8.0` admits `0.9.4` but not `1.0.0`. Without a floor, a TD reference can select the highest eligible release across majors. TM floors remain uncapped.

A TD may have at most one `type` link to a TM. For SemVer, the effective
floor is the greater of the link floor and the TD's `version.model`.
During validation and composition, more than one `type` link produces
`invalid-type-link` before individual floors are evaluated, even when
every link has an explicit floor. Raw exact replay does not validate the
referring TD's links.

A floor must be SemVer without build metadata and must not have the reserved `0.0.0-N` generated form. Both explicit floors and a TD's `version.model` used as an implicit type-link floor are dependency requirements, not Core Version identifiers; neither has a 128-character limit. Actual stored and assigned Version identifiers retain Core's limit, as do the authored TM `version.model` and TD `version.instance` values that determine those identifiers. The public `WotSemanticVersion.Parse` and `TryParse` methods validate Version identifiers. Syntax violations produce `invalid-version`. A valid floor beyond all available Versions produces `unsatisfied`, regardless of its length. A `td:minVersion` on a TM reference or `tm:minVersion` on a TD-to-TD reference produces `invalid-floor`. No selection follows a deprecated Resource's successor automatically.

## Assign publication identity

`AssignPublishedVersion` uses `version.model` for `targetKind: "tm"` (the default) and `instanceVersion` for `targetKind: "td"`. The latter argument carries the authored TD `version.instance`; its `modelVersion` argument does not determine TD identity.

A valid SemVer becomes the authored `versionid` verbatim. An absent or non-SemVer value receives the lowest free `0.0.0-N` id and `versionorigin: generated`. Build metadata and overlong SemVer identifiers fail as `invalid-version`. A supplied id must satisfy Core's grammar and match the assignment, or fail as `invalid-version` or `version-mismatch`, respectively. The helper computes the post-publication default without changing a sticky default or mutating the snapshots.

`WotRegistryProfiles.Compile(WotVersionProfile.SemVer)` supplies the packaged
model with `versionmode: semver` and `singleversionroot: true` for TD and TM
Resources. The Incremental preset uses manual versioning with multiple roots.
The publisher supplies `wotid` even when the Document has an `id`. The server
checks that the two match exactly. The helper computes an assignment; it does
not reserve an ID or perform a write.

### Incremental claim admission

After a successful publication, `RegistryResult.WotCompatibilityClaims`
binds each asserted line to the Incremental profile, Registry root, exact
Version XID, `wotid` and SHA-256 digest of the committed bytes. A lineless
revision has a receipt but no line claim. These are host results, not new
wire attributes. Authenticate the claim and its issuer independently.

For automatic Incremental selection, set `FederationReadBudget.AcceptWotClaim`
to check the selected provider's authority for that sequence and compare
the complete assertion with trusted evidence. For retained sources you
can configure the policy on the capture budget. A policy on the current
read takes precedence. Without one, line selection fails as `unsatisfied`.
`HasWotClaim` can exclude Versions missing from an independent inventory
before numeric ranking. It does not replace verification of the selected
bytes. A rejected claim never triggers a second document request.

Raw Version and digest pins still retrieve an unclaimed revision directly.
Using it in a line-constrained reference requires an accepted claim, including
for a fixed snapshot binding. When a Publication retains original provenance,
verify that authority and original Version path, not the storage URL.

For `PublishResolvedWotDescriptionAsync`, include `wotid` in the Version
metadata. `PublishResolvedWotDescriptionIfChangedAsync` acts as the producer:
it reads the resolved TD's `id` and supplies the decoded string as `wotid`
without rewriting the document. Use a separate Resource for resolved views.
Supply a fresh `version.instance` in the completed TD whenever the view or
closure changes, even if no other TD member changes. It must be a SemVer
identifier or a canonical positive integer above the Incremental watermark,
as appropriate. The Registry does not invent a missing instance for a
resolved view. Identical inputs to conditional publication reuse the previous
Version. Publish a new Descriptor Version pointing at the exact returned
Version URL, not the Resource default.

`PublishResolvedWotDescriptorAsync` on a protected Descriptor Registry
checks read access to the exact retained view and creates a Descriptor
Version with that link. Supply the Descriptor writer and the view reader
separately. Use the returned `self` for `describedby`. The two publications
are separate commits; a rejected Descriptor does not retract the view.

`AssignPublishedVersion` does not allocate Incremental revisions, persist
counters or manage publication channels and snapshots. The host invokes
the resolver explicitly.

## Group lookup

Publish each `wotid` only once per Group. The Registry permits duplicates,
including copies in different Groups. A filtered collection can therefore
contain several matches. Check every page before selecting a Resource.
Ordinary scoped resolution reports ambiguity instead of choosing the first
match. Use `ResolveTrustedAsync` when the source includes multiple writers;
authorize both the alias and its target independently of document metadata.

For external `ResolveReferenceAsync` calls, supply the independently
established `TargetWotId` and authorized Group collection. The resolved URI
without its fragment must equal that ID exactly. A document URL alone cannot
start a live search. Use `ResolveCapturedReferenceAsync` with a captured
Resource or exact Version mapping for other URLs.

## Thing Description discovery

`RegistryEngineOptions.ObserveWotDescription` lets a trusted host match
the exact incoming TD bytes to a known observation. Return `null` without
such evidence. Supply the final HTTP(S) URL, observation time and, if known,
an observer ID and a stable source key. Exclude credentials, including
signed URLs. The Registry rejects user information and recognized credential
query names, but the host must identify deployment-specific credentials.
The Registry never fetches the URL or accepts discovery fields
from a client. Replacing the bytes drops the old observation.

`WotDiscoveryAccess` defaults to `None`. `Observation` permits URL and
time together; `Observer` adds the observer ID; `Source` also allows its
key. Ordinary read permissions still apply. Filters see only the permitted
fields, and a change in disclosure level prevents cursor replay. Compare
keys only within one deployment and observer, never as Thing identifiers.
`WotDiscoveryObservation.HasSameSource` compares the observer and key exactly
using the deployment identifiers you supply independently of the observations.

## Verify

```powershell
python tests\Conformance\Successors\pr571-351e3fb1\workingdrafts\models\wot\tests\resolution\check_vectors.py
python tests\XRegistry.Core.Tests\Wot\Resolution\regressions\check_vectors.py
eng\test.ps1 -Project tests\XRegistry.Core.Tests\XRegistry.Core.Tests.csproj -Configuration Release
```

`SharedResolutionVectorMatchesLiteralExpectation` runs the selected draft
vectors without changing their expected outcomes. The two historical file
sets retain independent manifest checks. For the earlier multi-link
regressions, `ImplementationRegressionMatchesLiteralExpectation` applies
the current cardinality rule. Local-reference tests exercise containing
revisions absent from the snapshot, authored-version errors and next-major
prereleases. Additional parser tests distinguish authoring rejection from
raw replay.
