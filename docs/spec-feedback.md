# Specification corrections and verification

## Current composition

The implementation targets [upstream `04cfc2b2`](https://github.com/xregistry/spec/commit/04cfc2b222d22809ccbf24a4c15c661c460a47fb)
and the 19 open proposals captured on December 30, 2026, including the draft
corrections in [xregistry/spec#723](https://github.com/xregistry/spec/pull/723).
The [successor manifest](../eng/specification/successors.json) identifies
each input and the exact clause replacements. Earlier findings below describe
their original snapshots, not the current selection.

Two proposals specify different ways to select the same response.
[xregistry/spec#873](https://github.com/xregistry/spec/pull/873) takes
precedence over [xregistry/spec#827](https://github.com/xregistry/spec/pull/827):
use `/$doc` or `/$bare`, not `?doc` or `?bare`. For OpenUSD,
[xregistry/spec#571](https://github.com/xregistry/spec/pull/571) defines the
normalized Group-relative identifiers and imports the `usdassets` Resource
type into Schema Plugin Groups. [xregistry/spec#796](https://github.com/xregistry/spec/pull/796)
supplies the Descriptor model. W85 and W86 in
[xregistry/spec#721](https://github.com/xregistry/spec/issues/721) track the
conflicting Resource type declarations and export links in the drafts. W87
tracks the missing `changed` member in the event payload outline: the
Resource update rule and JSON Schema still refer to it. W88 tracks the
conflicting `shortself` rules. Document View omits the field even when the
capability is enabled. W89 covers creation responses: the HTTP headers use
the retrievable URL with the requested view suffix, not a response-local
JSON Pointer or a field removed from Bare View.
W90 asks whether the top-level `mutable` array has any meaning independent
of `available`. The HTTP example lists `model` in that array while declaring
`available.model.mutable: false`. The server uses the nested Boolean for
editability and keeps the effective Model read-only.

## Historical baseline

The original specification baseline remains byte-identical under
`tests/Conformance/Sources`. Reviewed successor artifacts are stored separately
under `tests/Conformance/Corrections`; the ordered manifest
`eng/specification/corrections.json` records each canonical source path,
original hash, predecessor hash/case, successor hash and size, reason, and
regression test IDs.

The active corrected corpus is a verified overlay. It never rewrites the
original baseline or an earlier correction. The historical SPEC-001 through
SPEC-020 before/after ledger is in the
[changelog](changelog.md#specification-correction-ledger).

## Verify the corpus

Run from the repository root:

```powershell
python eng\specification\manage.py verify
python eng\specification\manage.py check
python eng\sync_models.py --check
pwsh -NoProfile -File eng\test-specification.ps1
```

`verify` checks every original and corrected file's path, byte length, SHA-256,
manifest chain, and retained license. It rejects missing, unlisted, linked,
aliased, colliding, reordered, or changed evidence. `check` additionally rejects
stale generated requirements and `docs/conformance.md`.

Install the independent Python oracle dependencies from
`eng/requirements-oracles.lock` with `--require-hashes` first.
`eng\test-specification.ps1` runs the original, corrected and working-draft
corpora separately. The historical runs use `-k "not opcua"`; the selected
draft modules run in full on Windows. Other hosts exclude only the
[inapplicable Publication filesystem cases](../eng/specification/README.md).
The runner disables ambient plugins
and options, requires nonempty case identities, and reconciles collection
and XML accounting. These counts do not establish .NET conformance.

## Correction capture

Capture an approved correction with:

```powershell
python eng\specification\capture_corrections.py `
  --source <approved-spec-checkout> `
  --case SPEC-NNN `
  --reason <explanation> `
  --test <regression-test> `
  <explicit-paths...>
```

Capture validates the complete proposed history before writing. New evidence
files are created exclusively, and the manifest is atomically replaced only
after all paths, hashes, predecessor links, reasons, and test IDs validate.
Recapturing identical bytes for the active case is a no-op; different bytes
require a later SPEC case. Verification rejects interrupted unlisted artifacts
instead of adopting or deleting them.

The correction workflow does not import a moving upstream checkout, fetch
network content, alter protected evidence, or change requirement qualification.
See [the specification tooling guide](../eng/specification/README.md) for the
manifest schema, overlay limits, requirement-review workflow, and native receipt
contract.

## Packaged model provenance

`python eng\sync_models.py --check` verifies that
`src/XRegistry.Models/Resources` matches the pinned active corpus and included
source license. Those packaged resources are generated evidence and must not be
edited directly. Model loading and compilation behavior is documented in
[built-in model sources](models.md).

The current correction set covers source/model/example/tooling defects through
SPEC-020. A corrected source or passing independent oracle is evidence about
that corpus only; it does not qualify package behavior, native platforms,
interoperability, or release status. Current extracted requirement counts and
qualification status are in [conformance evidence](conformance.md).

## Open proposals and corrections

The drafts in [xregistry/spec#571](https://github.com/xregistry/spec/pull/571),
[xregistry/spec#715](https://github.com/xregistry/spec/pull/715) and
[xregistry/spec#716](https://github.com/xregistry/spec/pull/716) were open on
November 8, 2026. The following related pull requests authored by `marcschier`
were also open. This inventory records their subjects, not their adoption or
implementation status.

| Area | Open pull requests |
| --- | --- |
| Core and events | [Defaults, identity and document representations (xregistry/spec#677)](https://github.com/xregistry/spec/pull/677), [cross-reference creation events (xregistry/spec#686)](https://github.com/xregistry/spec/pull/686), [exact `matchversions` comparison (xregistry/spec#794)](https://github.com/xregistry/spec/pull/794) |
| Models and schema generation | [Core metadata and generated API schemas (xregistry/spec#574)](https://github.com/xregistry/spec/pull/574), [schema projection and selectors (xregistry/spec#656)](https://github.com/xregistry/spec/pull/656), [examples and models (xregistry/spec#723)](https://github.com/xregistry/spec/pull/723), [schema generation and OpenAPI (xregistry/spec#724)](https://github.com/xregistry/spec/pull/724) |
| Message and HTTP | [Message envelopes and Endpoint profiles (xregistry/spec#685)](https://github.com/xregistry/spec/pull/685), [HTTP metadata and pagination (xregistry/spec#689)](https://github.com/xregistry/spec/pull/689), [Message declaration types (xregistry/spec#772)](https://github.com/xregistry/spec/pull/772), [HTTP query parameter arrays (xregistry/spec#774)](https://github.com/xregistry/spec/pull/774) |
| OpenAPI | [Single-Version Resource schemas (xregistry/spec#783)](https://github.com/xregistry/spec/pull/783), [metadata-only Resource bodies (xregistry/spec#784)](https://github.com/xregistry/spec/pull/784), [document metadata headers (xregistry/spec#788)](https://github.com/xregistry/spec/pull/788) |
| JSON Structure | [Resource attributes (xregistry/spec#785)](https://github.com/xregistry/spec/pull/785), [Resource Meta (xregistry/spec#786)](https://github.com/xregistry/spec/pull/786) |
| Avro | [Resource and Version construction (xregistry/spec#789)](https://github.com/xregistry/spec/pull/789) |

### Changes after the approved pins

The November 28, 2026 check found upstream `main` and seven of the nine
approved PR heads unchanged. The other heads and the additional non-draft
proposal below are not part of this implementation baseline.

| Upstream proposal | Observed change |
| --- | --- |
| [xregistry/spec#571](https://github.com/xregistry/spec/compare/a20aed1520279903058200fc21e970ce98fc1398...3cf6cd204a0ac8c03ea6138fe35730b8398ca6f3) | Twelve commits after the pin, including action-based MQTT and empty requests, Federation collision and binding clarifications, Descriptor-linked Version retention, and WoT schema capture and discovery metadata. |
| [xregistry/spec#796](https://github.com/xregistry/spec/compare/2791038cc20d3e652492576c99a0f46718868086...90fb7d5ea2cb7a887a95076d5cb4ca4ef874dd2f) | Two commits after the pin clarify `entityid` and lookup by entity and representation. Only the Descriptor specification text changed; the generated artifacts did not. |
| [xregistry/spec#724](https://github.com/xregistry/spec/pull/724) | Open and non-draft at `4a4eba23`; model include precedence, schema validation and generation, and OpenAPI contracts. Related findings remain tracked, but this head is not one of the nine approved pins. |

## Generated Version navigation

The [Registry document schema](https://github.com/xregistry/spec/blob/3133f1dc7103820d237d0fe153ce7124a8365435/workingdrafts/models/registry/schemas/document-schema.json#L199-L203)
in [xregistry/spec#571](https://github.com/xregistry/spec/pull/571) gives
`versionsurl` the JSON Schema `uri` format. The OpenUSD and WoT document
schemas and the corresponding OpenAPI documents use the same format.
[Core](https://github.com/xregistry/spec/blob/3133f1dc7103820d237d0fe153ce7124a8365435/core/spec.md#L1575-L1583)
permits `versionsurl` to be omitted from a document view. When the property and
its Versions collection are both present,
[Core](https://github.com/xregistry/spec/blob/3133f1dc7103820d237d0fe153ce7124a8365435/core/spec.md#L3914-L3922)
requires the URL to be a `#` JSON Pointer. A validator that asserts the `uri`
format rejects that relative reference.

This defect is already recorded in
[xregistry/spec#573](https://github.com/xregistry/spec/issues/573). The open
generator fix in [xregistry/spec#574](https://github.com/xregistry/spec/pull/574)
emits `uri-reference` and tests an inlined Versions collection with format
checking. The draft artifacts were regenerated with the unfixed generator.
The introduction to [xregistry/spec#721](https://github.com/xregistry/spec/issues/721)
proposes regenerating the #571 draft artifacts after #574 merges. This finding
comes from reading the source artifacts. The regression has not been run
against the current worktree.

## Frozen merged-source reconciliation

The previously reviewed merged-source snapshot is
`801aaf218a3d954c87f5014eb00c37aff93c001b`. The exact files and license are
retained under `tests/Conformance/Successors/upstream-801aaf21`; the successor
manifest pins their hashes and composition roles. Its nine normative documents
match the selected `upstream-d290b1ec` bytes, so existing clause reviews stay
attached to their original source rather than becoming duplicate obligations.
The acquisition tool rejects normative drift before changing the composition.
Later upstream commits require a separate intake.

The fifteen commits from `d290b1ec` through that snapshot change thirteen
files: generated domain schemas, their generator and tests, and the OpenAPI
template. The following corrections are merged and included in the frozen
snapshot:

| Correction | Merged proposal |
| --- | --- |
| Emit Group collection routes and collection POST operations in OpenAPI | [xregistry/spec#778](https://github.com/xregistry/spec/pull/778) |
| Materialize Avro object-valued array/map items | [xregistry/spec#779](https://github.com/xregistry/spec/pull/779) |
| Retain Avro named definitions for structured wildcard values | [xregistry/spec#780](https://github.com/xregistry/spec/pull/780) |
| Admit relative references in generated URI fields | [xregistry/spec#781](https://github.com/xregistry/spec/pull/781) |
| Permit a document carrier to be absent in a generated Version schema | [xregistry/spec#787](https://github.com/xregistry/spec/pull/787) |
| Project strict array-item enums, retaining advisory item behavior | [xregistry/spec#790](https://github.com/xregistry/spec/pull/790) |

`test_frozen_merged_generator_reproduces_every_selected_domain_schema`
regenerates all sixteen Endpoint, Message, Schema and CloudEvents outputs and
compares parsed schema contents with the retained artifacts. The frozen
upstream generator tests also run independently. These checks cover source
artifacts; they do not supply .NET implementation or native qualification.
The original corpus and local correction history remain unchanged.

## Selected compatibility-admission proposal

The implementation selects the W27 compatibility-admission correction from
[xregistry/spec#677](https://github.com/xregistry/spec/pull/677) at
`b0d2d81777dace4361227a9c37ddf5cd6629a563`. The exact Core source and license
are retained under `tests/Conformance/Successors/pr677-b0d2d817`.
This is proposed behavior, not a merged Core requirement.

The selection covers the `compatibilities` capability's configuration-error
scope and the Meta `compatibility` admission/change rules. It does not select
the other changes in that PR or replace the active merged Core source.
The source file remains review-only in the extraction inventory so unrelated
or older clauses cannot supersede merged requirements through this selection.

A stored compatibility declaration must satisfy the Resource model, including
its enum restrictions. Checker capabilities describe validation support rather
than storage admission. When compatibility checking is disabled, an unavailable
checker does not reject a permitted declaration and validation flags remain
absent. When enabled checking is unsupported, non-strict validation records
`compatibilityvalidated=false` with a reason; strict validation rejects the
operation. An actual compatibility violation rejects the entire operation in
either mode, without changing stored metadata, Versions or events. Changing
the declaration evaluates all applicable Versions, not only new Versions.

`DisabledCompatibilityAdmitsModelModesWithoutAnEnabledChecker`,
`UnsupportedCompatibilityModeIsUnknownRatherThanAnEstablishedViolation` and
`CompatibilityViolationRollsBackEveryVersionRegardlessOfStrictValidation`
exercise these outcomes through the public engine API. This proposal selection
does not convert the conflicting merged admission clause into implemented
standard conformance or supply native qualification.

## Selected cross-reference creation-event proposal

The implementation selects the narrow creation-event exception in
[xregistry/spec#686](https://github.com/xregistry/spec/pull/686) at
`9e103e2be4de6a7d90630bd2b346e4d08c029cf1`. Its exact Events source and license
are retained under `tests/Conformance/Successors/pr686-9e103e2b` as review-only
inputs. Only the Resource-created Version-pairing exception is selected, not
the whole older Events source or the PR's withdrawn proposals.

Creating an xref Resource generates Resource-created without synthesizing
Version-created events for its target's existing Versions. Versions actually
created elsewhere in the same interaction retain their own events.
`CrossReferenceResourceEventsUseTheFinalVisibleEpochs` checks the complete
event-type set for direct and second-hop references.
`CrossReferenceAndLocalResourceCreationOnlyReportsTheNewLocalVersion` checks
that a sibling local Resource's Version-created event remains present in the
same interaction. Ordinary Resource creation retains its required pairing.
Deleting an xref Resource emits Version-deleted events for the Versions
previously visible through that source, without deleting the target or
emitting deletion events at the target. A second hop exposes no Versions.

This selection changes neither the existing event-data epoch requirements nor
the unresolved policy for monitoring target changes or obtaining data from an
unavailable target. It is an open proposal, not merged Events conformance.

## Selected OPC UA alias document-view correction

The selected OPC UA binding at `pr571-f69085fb` says that a document view
exposes an accessible alias target's attributes. That conflicts with Core and
the common mapping, which keep Resource and Meta aliases unexpanded. The W28
correction in [xregistry/spec#571](https://github.com/xregistry/spec/pull/571)
at `2c460f9a747607830811be43dcb6fa247af62ea7` removes that conflict and
retains `cannot_doc_xref` for alias Version and Versions-collection document
views.

The corrected file and license are retained under
`tests/Conformance/Successors/pr571-2c460f9a` as review-only inputs. Only the
corrected section 8.2 alias clause is selected. The active OPC UA source
remains `pr571-f69085fb`. The provenance test compares the complete files and
requires the correction to change exactly that clause.

The OPC UA read source preserves the source identity and `meta.xref` without
copying target attributes. Its tests cover accessible and dangling targets,
metadata-only aliases and the Version document-view error. These tests do
not establish production server export or complete native alias behavior.

## OPC UA native-document update identity

The [OPC UA draft at `b6a3e152`](https://github.com/xregistry/spec/blob/b6a3e1522e4cfbbb2fe6d01723a2b0c9cc025133/workingdrafts/bindings/opcua.md#L682-L706)
says native-document updates use the same epoch rules as compatibility
writes, but also requires a no-op native update to preserve raw bytes and
epochs. [Core](https://github.com/xregistry/spec/blob/d290b1ec38d9e5436decb5ba0854f2321401a118/core/spec.md#L1216-L1224)
requires every update operation, including an empty patch, to advance `epoch`
and update [`modifiedat`](https://github.com/xregistry/spec/blob/d290b1ec38d9e5436decb5ba0854f2321401a118/core/spec.md#L1365-L1378).
Whether an unchanged `WriteDocument` or `ApplyChanges` call is an update
under Core remains unclear. The draft also [prohibits an event for a no-op
update](https://github.com/xregistry/spec/blob/b6a3e1522e4cfbbb2fe6d01723a2b0c9cc025133/workingdrafts/bindings/opcua.md#L2061-L2063).
A clean FileTransfer `Close` commits no bytes and needs separate treatment.

Proposed correction: define which native calls are Core updates and reconcile
their epoch, timestamp and event rules with the retained-byte requirement.
W55 in [xregistry/spec#721](https://github.com/xregistry/spec/issues/721)
records this proposal.

## Selected deprecation-event precedence correction

Core selects at most one lifecycle event for a subject in an interaction, with
`deleted` taking precedence over `created` and `updated`. Its Group and Resource
deprecation clauses also unconditionally require an `updated` event. Creating an
entity with deprecation set therefore makes those requirements conflict.

W29 in [xregistry/spec#721](https://github.com/xregistry/spec/issues/721)
proposes retaining the separate `deprecated` event and emitting `updated` only
when it wins lifecycle precedence. The OPC UA draft correction at
`da752b200afeb6ec9ea6bbf51bcca9ba4b8117ea` is retained under
`tests/Conformance/Successors/pr571-da752b20` as a review-only supplement. Only
its section 9.1 event-precedence clause is selected. Core still needs a
corresponding correction.

`DeprecationAtCreationAndLaterChangeCaptureTheirTransitions` checks Group and
Resource creation and subsequent deprecation changes. The native sink rejects
conflicting lifecycle events but does not establish that a server generated the
complete event set or exposes a production notifier topology.

## Selected Publication reference comparison correction

Core requires case-sensitive Group, Resource and Version ID lookup while
requiring sibling IDs to be unique without regard to case. The Publication
draft at `pr571-d757328e` conflates those rules. W30 in
[xregistry/spec#721](https://github.com/xregistry/spec/issues/721) records the
conflict, and the correction in
[xregistry/spec#571](https://github.com/xregistry/spec/pull/571) at
`b9fcc0091c300c139f9d8f2112d63ff95505378e` distinguishes lookup from uniqueness.

The corrected file and license are retained under
`tests/Conformance/Successors/pr571-b9fcc009` as review-only inputs. Only the
reference comparison correction is selected. The active Publication source
remains `pr571-d757328e`. A provenance test compares the complete files and
requires the correction to change only that clause. This selection does not
qualify the complete Publication implementation.

## Directory mapping version-error conflict

The selected directory mapping in
[xregistry/spec#571](https://github.com/xregistry/spec/pull/571) requires
`unsupported_version` for an unknown record or index version, including an
inline target. It also requires `invalid_package` when an inline target's
`formatversion` differs from its containing object. An inline target at
version `2` inside a version `1` file meets both conditions.

The reader currently reports `invalid_package` for that inline mismatch and
`unsupported_version` for an unknown version in a separate file. The draft
needs to choose an error precedence before this behavior can be attributed to
both clauses. W53 in [xregistry/spec#721](https://github.com/xregistry/spec/issues/721)
proposes defining which error applies when both conditions hold. Until the
draft makes that choice, the reader's inline mismatch error is an
implementation choice rather than a selected requirement.

## Partial WoT closure contract intake

The WoT closure contract correction on
[xregistry/spec#571](https://github.com/xregistry/spec/pull/571) at
`ab91328d0b210d054ed4278120fa949d13415ab2` defines occurrence identity,
canonical operator strings and the experimental projection-source mapping.
Its exact WoT source, closure schema, shape tests, informative design and
license are retained under `tests/Conformance/Successors/pr571-ab91328d`.
All remain review-only inputs; this intake does not replace the active WoT
source or establish runtime closure support.

An occurrence uses the exact source Version and an authored JSON Pointer.
Bindings preserve each occurrence separately, reject duplicate keys and use
the specified operator strings rather than arbitrary prefix spellings.
JSON-LD source members are interpreted using captured contexts; link relation
names remain distinct. Projection source entries supply the bindings for
their selectors, using the repository-controlled experimental vocabulary at
`marcschier/wot-thing-description` commit
`79ddf72d70eff97d9541afc83e20631cc3ba3567`. This is not a W3C or OPC
Foundation vocabulary assignment. The proposal is tracked in
[w3c/wot-thing-description#2243](https://github.com/w3c/wot-thing-description/pull/2243);
its contribution-readiness requirements remain separate from runtime support.

The selected source leaves Schema classification and document-URL identity
mapping unresolved. The [current WoT closure draft](https://github.com/xregistry/spec/blob/2d072a03bc8647f1d07efddede571076e8cf6553/workingdrafts/models/wot/spec.md#L1397-L1425)
classifies ordinary `tm:ref` references using captured Resource kinds and
defines scoped URI matching. The retained operator-schema checks establish
representation constraints, not source-derived discovery, binding validation
or offline reconstruction. Those runtime and semantic-vector obligations remain
pending.

## WoT closure target selection and compatibility

The [WoT closure draft](https://github.com/xregistry/spec/blob/2d072a03bc8647f1d07efddede571076e8cf6553/workingdrafts/models/wot/spec.md#L1316-L1323)
prohibits a consumer from selecting a default Version, but its
[target mapping](https://github.com/xregistry/spec/blob/2d072a03bc8647f1d07efddede571076e8cf6553/workingdrafts/models/wot/spec.md#L1408-L1417)
requires the Section 5.4.2 resolver for Resource-level `wotid` references and
captured selection state for Resource-level URI identities. That resolver can
[select a sticky default](https://github.com/xregistry/spec/blob/2d072a03bc8647f1d07efddede571076e8cf6553/workingdrafts/models/wot/spec.md#L1249-L1256).
The interaction remains unclear when the applicable selection is the default.
Proposed: state whether replay compares the binding with the captured selection
or checks only the bound Version, without substituting another Version.

The [Publication draft](https://github.com/xregistry/spec/blob/2d072a03bc8647f1d07efddede571076e8cf6553/workingdrafts/publication/spec.md#L954-L963)
requires separate compatibility checks for the fixed target, while
[raw WoT pin selection](https://github.com/xregistry/spec/blob/2d072a03bc8647f1d07efddede571076e8cf6553/workingdrafts/models/wot/spec.md#L1243-L1248)
bypasses floor derivation. Proposed: define how a closure consumer checks
authored floors, compatibility selectors and caller acceptance against the
bound Version without changing raw pinned retrieval.

The [later #571 draft](https://github.com/xregistry/spec/blob/3cf6cd204a0ac8c03ea6138fe35730b8398ca6f3/workingdrafts/models/wot/spec.md#L1586-L1593)
addresses both proposals. Snapshot composition checks the exact bound Version
against the authored requirements without reselecting it. Raw exact replay
does not apply those requirements. The approved pins remain unchanged.

## Captured document-view URI identities

The [WoT closure draft](https://github.com/xregistry/spec/blob/2d072a03bc8647f1d07efddede571076e8cf6553/workingdrafts/models/wot/spec.md#L1397-L1417)
requires captured document-view URI identities to distinguish Resource and
exact-Version scope, independently of the closure bindings.
[Publication document associations](https://github.com/xregistry/spec/blob/2d072a03bc8647f1d07efddede571076e8cf6553/workingdrafts/publication/spec.md#L459-L473)
record one original document `base`, and the
[manifest schema](https://github.com/xregistry/spec/blob/2d072a03bc8647f1d07efddede571076e8cf6553/workingdrafts/publication/schemas/publication.json#L78-L90)
does not permit additional association fields. That base can differ from a
Resource-level document-view URI. Core also converts included `self` values
to [response-local JSON Pointers](https://github.com/xregistry/spec/blob/d290b1ec38d9e5436decb5ba0854f2321401a118/core/spec.md#L3911-L3923).
Publication permits extensions, but the draft does not identify a portable,
integrity-bound carrier for every scoped URI association. Proposed: define
where those identities and scopes are captured and integrity-bound, without
inferring them from retrieval locations or provenance. This remains open as
W56 in [xregistry/spec#721](https://github.com/xregistry/spec/issues/721).

## Empty WoT closure references

The closure schema correction in
[xregistry/spec#571](https://github.com/xregistry/spec/pull/571) at
`aafe5b18af8c5e50520d4d2b171b21ad22fb409f` removes only the `href` string's
minimum length. An empty authored URI-reference can identify an external
document through its captured effective base, so rejecting that string prevents
a closure from retaining the exact occurrence. The member remains required
and string-typed; the other representation constraints are unchanged.

The corrected schema, regression source and license are retained under
`tests/Conformance/Successors/pr571-aafe5b18` as a narrow artifact supplement.
The schema also contains the eight canonical operator values already approved
in the selected WoT source, unlike the older `d757328e` artifact's unrestricted
operator string. Historical schema bytes and the normative WoT selection at
`890b4a62` are unchanged.

`EmptyLinkHrefCanIdentifyAnExternalDocumentThroughItsCapturedEffectiveBase`
demonstrates the external target and exact empty href through the public
resolver. The upstream `test_closure_shape_preserves_empty_external_reference_href`
accepts its closure representation; the adjacent string-type and required-member
tests retain the rejection boundaries.
`test_corrected_closure_schema_only_removes_the_empty_href_restriction`
compares the corrected artifact with its retained canonical-operator predecessor.
This removes a schema inconsistency, not the remaining runtime binding,
transitive-capture or offline-composition work.

## API draft format equality

[xregistry/spec#571](https://github.com/xregistry/spec/pull/571) requires
case-insensitive API Group and Version format comparison independently of Core
`equals` and `matchversions`. Its model at `b6a3e152` removes the Group
`equals` constraint and leaves `format.matchversions` absent. The unchanged
model in [xregistry/spec#715](https://github.com/xregistry/spec/pull/715)
at `e86c3b4c` still sets both constraints. Core's `equals` text requires the same value but
does not explicitly specify string case. [xregistry/spec#794](https://github.com/xregistry/spec/pull/794)
proposes exact string comparison only for `matchversions`. This implementation
uses exact string comparison for both Core constraints, so a case-only
difference satisfies its API comparison but fails an explicit Core constraint.

Proposed draft correction: remove the Group `equals` constraint and
`format.matchversions` from xregistry/spec#715 and require the API comparison
separately, as in xregistry/spec#571. Clarify string case for Core `equals`
separately. W24 in [xregistry/spec#721](https://github.com/xregistry/spec/issues/721)
records both proposals and keeps the case-insensitive comparison of the full
`format` value.
`ApiSuccessorModelExposesDifferingVersionFormatComparisons` uses the exact
`e86c3b4c` artifact and verifies the difference between the API and Core
comparisons. The shipped model uses the API comparison without either Core
constraint.

## Absolute URI fragments

[Core](https://github.com/xregistry/spec/blob/d290b1ec38d9e5436decb5ba0854f2321401a118/core/spec.md#L876-L890)
defines `uriabsolute` and `urlabsolute` using
[RFC 3986 section 4.3](https://www.rfc-editor.org/rfc/rfc3986#section-4.3),
whose `absolute-URI` grammar excludes fragments, and defines `uri` as the
union of absolute and relative forms. The
[Schema specification](https://github.com/xregistry/spec/blob/d290b1ec38d9e5436decb5ba0854f2321401a118/schema/spec.md#L573-L601)
nevertheless uses absolute URIs with fragments to select schema objects, and
the Message [`dataschemauri`](https://github.com/xregistry/spec/blob/d290b1ec38d9e5436decb5ba0854f2321401a118/message/spec.md#L762-L769)
attribute has type `uri`.

W35 in [xregistry/spec#721](https://github.com/xregistry/spec/issues/721)
proposes fragment-capable selector syntax for `dataschemauri`, including the
representation, percent encoding and namespace bindings of XSD XPath
selectors, without broadening unrelated URI fields. The implementation
currently accepts fragments in `uriabsolute` and `urlabsolute` values, so its
general scalar behavior still needs reconciliation with the Core grammar.

## Active Message artifact differences

The packaged Message model combines the retained SPEC-020 correction with the
HTTP `query` array definition from `upstream-4165ba00`. That definition is
unchanged in the selected merged baseline and PR #571 head.
`sync_models.py --check` verifies the resulting package bytes. Other
differences still need explicit disposition.

| Artifact difference | Current disposition |
|---|---|
| Earlier HTTP Message prose and draft models disagreed on the query shape, and the original model omitted `status`. | The selected merged model and the selected [xregistry/spec#571](https://github.com/xregistry/spec/pull/571) Message model both define the query array. The packaged Message model uses that array and retains `status`. Query names are not Core map keys; names can repeat and keep their order. Absent or null `required` flags complete to `false`. Reconcile W09 in [xregistry/spec#721](https://github.com/xregistry/spec/issues/721) against the current sources rather than treating the old Message model conflict as current. |
| The `MQTT/5.0` prose describes binary `correlation_data`, but the merged model calls it `uritemplate`. For `content_type`, [xregistry/spec#771](https://github.com/xregistry/spec/pull/771) changed the prose from `symbol` to `uritemplate` without changing the model. Both now use `uritemplate`, which excludes valid media-type values containing spaces or quoted parameters. | SPEC-013 supplies canonical base64 and media-type string declarations, retained in SPEC-020. Open [xregistry/spec#772](https://github.com/xregistry/spec/pull/772) proposes a Core `binary` type and changes the Message model to use it for correlation data and `string` for content type. W11 in [xregistry/spec#721](https://github.com/xregistry/spec/issues/721) records that #771 merged and proposes modeling MQTT `content_type` and AMQP `content-type` as MIME strings while keeping AMQP `content-encoding` separate. |
| CloudEvents and AMQP declaration maps use ordinary Core object and map traversal in the merged model. | Approved corrections preserve literal nulls and protocol names through opaque boundaries, with mandatory domain validation. This is an implementation authoring boundary, not permission to ignore invalid declarations. W12 in [xregistry/spec#721](https://github.com/xregistry/spec/issues/721) proposes scoped opaque boundaries for these Message declarations. |
| HTTP and NATS headers, MQTT user properties and Kafka header items lack the complete common declaration fields in the merged model. | SPEC-020 retains opaque declaration items with domain checks and defaults. Their documentation belongs to the owning attribute because Core item shapes do not admit annotation fields. W12 also proposes completing the common members across these families. |
| The pinned `upstream-d290b1ec` HTTP heading lists HTTP/1.1, HTTP/2 and HTTP/3, while the body, model and example select `HTTP`. | [xregistry/spec#775](https://github.com/xregistry/spec/pull/775) merged `HTTP` as the selector at `c196b8c`. [xregistry/spec#571](https://github.com/xregistry/spec/pull/571) at `b6a3e152` removes the versioned branches from its Endpoint and Message models, refreshes the Media snapshots and regenerates the affected schemas. The compiled presets select only `HTTP` for HTTP-specific behavior, without regard to case. Other identifiers follow their applicable model. Explicit Media validation requires a supported selector. The local changes remain untested. W18 in [xregistry/spec#721](https://github.com/xregistry/spec/issues/721) tracks the selector inconsistency. The merged prose is retained at `upstream-c196b8c4` as a review-only successor and does not replace the selected normative source. |
| Kafka prose calls topic/key strings and key_base64 binary; the model calls topic/key URI templates and key_base64 a string. | The domain preserves string values and Level-1 templates, and validates canonical base64 independently of Core shape. Whether the model's named types should be changed remains a source-artifact decision, not evidence of full Kafka wire qualification. |

These observations do not change the frozen source composition or edit upstream
text. Complete runnable example/schema comparison and imported protocol
qualification remain open. Registry definition admission does not serialize an
application message or prove that a broker accepts it.

## Core binary type

[xregistry/spec#724](https://github.com/xregistry/spec/pull/724) at `fb86afa7`
removes `binary` from the Core model schema because current Core prose does not
define that attribute type. [xregistry/spec#772](https://github.com/xregistry/spec/pull/772)
at `1f31f7de` instead adds the type to Core and uses it in the Message model
without changing the model schema. Merging both proposals without reconciling
the schema would leave the new Message attributes unrepresentable.

Proposed correction: reconcile the Core type, model schema and generators
before merging the proposals. W03 in
[xregistry/spec#721](https://github.com/xregistry/spec/issues/721) records this
proposal. The approved [xregistry/spec#677](https://github.com/xregistry/spec/pull/677)
revision defines `binary` as a scalar with standard Base64 JSON serialization.
The implementation accepts canonical Base64 in modeled attributes, defaults,
and enumeration values, as well as binary scalar and map-member HTTP metadata
headers. The `binary` Document flag is separate. Equality and inequality
filters compare the octets using case-sensitive canonical Base64. W03 also
proposes specifying the binary filter literal syntax and defining whether
ordering filters and sorting are supported.

## Descriptor artifact generation

At the pinned [xregistry/spec#796](https://github.com/xregistry/spec/pull/796)
revision, the Descriptor Avro artifact reproduces with
`--avro-nullable-optionals`. The JSON Schema, JSON Structure, and OpenAPI
artifacts differ from output generated with the pinned model and generator.
For example, the generated Resource schemas add `entries`, `entityid`,
`entitytype`, and `bundleurl`, and the OpenAPI output uses `xRegistry-`
header components instead of the checked-in `resource-` components. The
OpenAPI reproduction uses the template whose Git blob matches that revision.
`test_pinned_descriptor_artifact_drift_is_reproducible` checks these differences
offline. It passes the artifact's `$id` to the JSON schema generators and the
artifact's `name` to the JSON Structure generator. It uses the OpenAPI
template retained at `upstream-4165ba00`, which has the same Git blob as the
template in the pinned PR.

W68 in [xregistry/spec#721](https://github.com/xregistry/spec/issues/721)
proposes documenting the Descriptor generation commands and reconciling the
checked-in JSON Schema, JSON Structure, and OpenAPI artifacts with the
intended Resource, Version, and HTTP representations before merging.

## OpenAPI conditional branch collisions

The CloudEvents and Media OpenAPI documents in
[xregistry/spec#571](https://github.com/xregistry/spec/pull/571) at `b6a3e152`
map both the Message and Endpoint `NATS` discriminators to
`#/components/schemas/protocol_NATS`. That component contains Endpoint options,
not the Message `reply-to` and `headers` options. Neither discriminator owner
connects its mapping to a `oneOf`, `anyOf` or `allOf` branch.

Open [xregistry/spec#724](https://github.com/xregistry/spec/pull/724) at
`fb86afa7` generates separate inline NATS branches for CloudEvents Message and
Endpoint schemas. Its changed artifacts do not include the Media OpenAPI
document, so Media regeneration and its branch behavior remain unverified.
W04 in [xregistry/spec#721](https://github.com/xregistry/spec/issues/721)
proposes regenerating the #571 Media OpenAPI document with the #724 generator
so that the Message and Endpoint branches no longer share one component.

The earlier case-insensitive branch proposal in
[xregistry/spec#703](https://github.com/xregistry/spec/pull/703) closed without
merging. W14 in [xregistry/spec#721](https://github.com/xregistry/spec/issues/721)
records that closure and proposes completing the strict scalar enum projection
through xregistry/spec#724, which also generates the case-insensitive
conditional guards.

## Conflicting Media validation drafts

The Media validation draft in
[xregistry/spec#571](https://github.com/xregistry/spec/pull/571) at `b6a3e152`
prohibits a validator from inferring codec, protocol or format incompatibility
beyond the media-kind check and the declared `streamformat` enumeration.
[xregistry/spec#716](https://github.com/xregistry/spec/pull/716) at `832c7f9a`
instead requires rejection of known invalid format and codec combinations. W26
in [xregistry/spec#721](https://github.com/xregistry/spec/issues/721) records
the no-matrix decision for #571. W65 records the conflicting #716 rule and the
`usage` role conflict described below.

Proposed correction: reconcile the two validator requirements and their vectors
before either draft is treated as a shared conformance contract. The local
validator follows #716 for known incompatibilities. The historical FLV
mapping does not imply enhanced RTMP signaling, so the validator rejects
AV1, H265, VP8, VP9 and Opus there. It also rejects two `none` codecs but
keeps unknown identifiers open. The [#571 model](https://github.com/xregistry/spec/blob/2d072a03bc8647f1d07efddede571076e8cf6553/workingdrafts/models/media-endpoints/model.json#L11-L23)
defines `usage` as an optional array of `subscriber`, `consumer` and
`producer` roles and prefers single-role declarations, while #716 requires one
`producer` or `consumer` role. The model's optional shape and the
Media-specific semantic validator, which enforces one `producer` or
`consumer` role, need to be described separately.

## Remaining Core and HTTP conflicts

Each bulleted conflict names the
[xregistry/spec#721](https://github.com/xregistry/spec/issues/721) item that
records its proposal.

- **Creating a dangling cross-reference (W91).** [Resource creation](https://github.com/xregistry/spec/blob/996c62d130becee9efcf830dfe3f5149db715826/core/events.md#L431-L440)
  requires a `version.created` event, but [Core](https://github.com/xregistry/spec/blob/cbce9e42d867398e27a6aaed924952883e7bb8d9/core/spec.md#L3194-L3213)
  allows a missing target and does not follow a second hop. Neither case
  exposes a Version to name in the event. Emit `resource.created` and
  `group.updated` at creation, then `version.created` at each source XID
  when its Version becomes visible.
- **Required complex metadata in HTTP (W80).** The [required aspect](https://github.com/xregistry/spec/blob/d290b1ec38d9e5436decb5ba0854f2321401a118/core/model.md#L389-L391)
  requires serialization, but [raw HTTP Document responses](https://github.com/xregistry/spec/blob/d290b1ec38d9e5436decb5ba0854f2321401a118/core/http.md#L1625-L1647)
  forbid complex metadata headers. Require those attributes in the metadata
  view rather than on the raw Document response.
- **Model-update diagnostics (W79).** The [general model update rule](https://github.com/xregistry/spec/blob/d290b1ec38d9e5436decb5ba0854f2321401a118/core/model.md#L1244-L1260)
  requires `model_compliance_error`, but also specifies `model_error` for
  unknown model-language attributes and
  [`hasdocument_violation`](https://github.com/xregistry/spec/blob/d290b1ec38d9e5436decb5ba0854f2321401a118/core/model.md#L828-L833)
  for prohibited Document removal. State that the specific errors take
  precedence over the general compliance error.
- **Compound `any` values (W78).** [Core Data Types](https://github.com/xregistry/spec/blob/d290b1ec38d9e5436decb5ba0854f2321401a118/core/spec.md#L842-L870)
  requires `any` to hold a concrete type and separately requires homogeneous
  arrays. Clarify whether an `any` value can carry mixed-type arrays and
  nested nulls as JSON, or whether the concrete array and object rules apply.
- **Capability error diagnostics (W76).** [HTTP capability updates](https://github.com/xregistry/spec/blob/d290b1ec38d9e5436decb5ba0854f2321401a118/core/http.md#L990-L993)
  require `capability_error` for unknown keys, while [Core](https://github.com/xregistry/spec/blob/d290b1ec38d9e5436decb5ba0854f2321401a118/core/spec.md#L2106-L2120)
  specifies `capability_unknown` for unknown keys and `capability_value` for
  invalid values. Use the specific Core diagnostics in HTTP and reserve
  `capability_error` for other unsupported changes.
- **Startup model source (W77).** [GET `/modelsource`](https://github.com/xregistry/spec/blob/d290b1ec38d9e5436decb5ba0854f2321401a118/core/http.md#L1060-L1067)
  requires `{}` when the model was never specified via `modelsource`.
  Clarify whether an authored model supplied at startup counts as a model
  source even if no client has sent `PUT /modelsource`.
- **Equal Group and Resource enums (W75).** The [Core model](https://github.com/xregistry/spec/blob/d290b1ec38d9e5436decb5ba0854f2321401a118/core/model.md#L669-L674)
  says a Group enum must be a proper subset of a strict Resource enum. The
  compiler rejects equality, including reordered or repeated values. Specify
  whether identical sets are valid, and use "subset" if equality is allowed.
- **Required-attribute diagnostics (W39).** The [Core model](https://github.com/xregistry/spec/blob/d290b1ec38d9e5436decb5ba0854f2321401a118/core/model.md#L376-L384)
  requires `invalid_attribute` when a required value is absent after processing.
  [HTTP PUT](https://github.com/xregistry/spec/blob/d290b1ec38d9e5436decb5ba0854f2321401a118/core/http.md#L227-L238)
  instead requires `required_attribute_missing` for the same outcome, while the
  [general HTTP rules](https://github.com/xregistry/spec/blob/d290b1ec38d9e5436decb5ba0854f2321401a118/core/http.md#L329-L335)
  require `invalid_attribute` for deletion of a mandatory mutable attribute.
  Proposed: define the diagnostic for creation, omission and explicit deletion.
- **Default Version attributes (W36).** [Core](https://github.com/xregistry/spec/blob/d290b1ec38d9e5436decb5ba0854f2321401a118/core/spec.md#L3124-L3128)
  says changing the default alone must not change any Version attribute, but
  [`isdefault`](https://github.com/xregistry/spec/blob/d290b1ec38d9e5436decb5ba0854f2321401a118/core/spec.md#L3331-L3344)
  identifies the current default and therefore changes in the Version
  representations. [Conditional model definitions](https://github.com/xregistry/spec/blob/d290b1ec38d9e5436decb5ba0854f2321401a118/core/model.md#L474-L499)
  can also introduce required siblings based on a scalar value. Proposed:
  distinguish derived `isdefault` values from stored changes and define
  conditional sibling behavior when the default switches.
- **Resource POST responses (W46).** The [general HTTP response rules](https://github.com/xregistry/spec/blob/d290b1ec38d9e5436decb5ba0854f2321401a118/core/http.md#L360-L379)
  require `200 OK` without `Location` for Resource POST, but the
  [document response](https://github.com/xregistry/spec/blob/d290b1ec38d9e5436decb5ba0854f2321401a118/core/http.md#L2314-L2346)
  also permits `201 Created` and `303 See Other` with `Location`, and its
  [example](https://github.com/xregistry/spec/blob/d290b1ec38d9e5436decb5ba0854f2321401a118/core/http.md#L2355-L2385)
  returns `201`. Proposed: state which Resource POST status and location rules
  override the general response rule.
- **Version metadata suffix (W47).** [HTTP](https://github.com/xregistry/spec/blob/d290b1ec38d9e5436decb5ba0854f2321401a118/core/http.md#L1565-L1566)
  requires `bad_details` when `$details` is used on any non-Resource entity,
  but [Version GET](https://github.com/xregistry/spec/blob/d290b1ec38d9e5436decb5ba0854f2321401a118/core/http.md#L2790-L2807)
  and [Version PUT and PATCH](https://github.com/xregistry/spec/blob/d290b1ec38d9e5436decb5ba0854f2321401a118/core/http.md#L2916-L2931)
  explicitly permit the suffix. Proposed: exclude Versions from the
  non-Resource rejection and retain the Resource and Version rules.

The document-header omission rule is a specific exception to PUT replacement:
the [header rules](https://github.com/xregistry/spec/blob/d290b1ec38d9e5436decb5ba0854f2321401a118/core/http.md#L1632-L1644)
preserve omitted attributes, and the [PATCH rules](https://github.com/xregistry/spec/blob/d290b1ec38d9e5436decb5ba0854f2321401a118/core/http.md#L240-L253)
confirm that document headers use PATCH semantics. The incorrect map-header
separator example is already removed by
[xregistry/spec#689](https://github.com/xregistry/spec/pull/689), and
[xregistry/spec#677](https://github.com/xregistry/spec/pull/677) already
proposes response-local document-view `self` pointers. Its proposed Core text
requires an immutable "effective value" without defining that term. The
[review discussion](https://github.com/xregistry/spec/pull/677#discussion_r4357406343)
explains that response-local pointers for one entity may differ while still
identifying that entity. W69 in
[xregistry/spec#721](https://github.com/xregistry/spec/issues/721) proposes
defining that invariant in the open #677 Core text.

## Offline TD composition

The [selected WoT draft's Section 6.2](https://github.com/xregistry/spec/blob/a20aed1520279903058200fc21e970ce98fc1398/workingdrafts/models/wot/spec.md#62-thing-description-to-thing-description)
defines how to select the exact TD supplied to `td:extends`, `td:subthing`,
or `td:ref`. The linked [TD composition proposal](https://github.com/marcschier/wot-thing-description/blob/f66f89ab59196be3d19b088692f9ce7c22e7785e/proposals/td-composition/spec.md)
is explicitly non-normative. It leaves inheritance, override rules,
reference paths, and preservation of form and security ownership open.

W66 in [xregistry/spec#721](https://github.com/xregistry/spec/issues/721)
proposes scoping the current draft's TD-to-TD conformance to target selection
and closure, and requiring resolved TD output only once a pinned profile defines
inheritance, overrides, allowed reference paths, and form and security
ownership.

The [selected WoT draft's version resolution](https://github.com/xregistry/spec/blob/a20aed1520279903058200fc21e970ce98fc1398/workingdrafts/models/wot/spec.md#54-versioned-reference-resolution)
also defines floors for several TD `type` links, whereas
[WoT TD 1.1 Section 9.4](https://www.w3.org/TR/wot-thing-description11/#derivation-of-thing-description-instances)
limits a TD instance to one such link. W67 in
[xregistry/spec#721](https://github.com/xregistry/spec/issues/721) proposes
identifying multiple `type` links as an explicit extension and distinguishing
their resolution from ordinary TD 1.1 instantiation.

## Additional clarification candidates

[xregistry/spec#721](https://github.com/xregistry/spec/issues/721) records each
of the following candidates under the item named in its label. They remain
proposals, not selected requirements.

- **WoT lookup paths (W57).** The [WoT draft](https://github.com/xregistry/spec/blob/2d072a03bc8647f1d07efddede571076e8cf6553/workingdrafts/models/wot/spec.md#L972-L993)
  uses `GET /thingmodels?filter=...` and requires a Registry-wide lookup to
  return every match. The [Core HTTP binding](https://github.com/xregistry/spec/blob/d290b1ec38d9e5436decb5ba0854f2321401a118/core/http.md#L109-L125)
  defines Resource collections under a Group path, not at that root path.
  The [later #571 draft](https://github.com/xregistry/spec/blob/3cf6cd204a0ac8c03ea6138fe35730b8398ca6f3/workingdrafts/models/wot/spec.md#L1090-L1119)
  addresses the path mismatch: it uses the Group collection and directs
  Registry-wide lookup through Core operations over the relevant Groups.
- **WoT filtered lookup (W57).** The [draft](https://github.com/xregistry/spec/blob/2d072a03bc8647f1d07efddede571076e8cf6553/workingdrafts/models/wot/spec.md#L972-L993)
  recommends a `wotid` filter, but [Core filters](https://github.com/xregistry/spec/blob/d290b1ec38d9e5436decb5ba0854f2321401a118/core/spec.md#L4090-L4114)
  compare strings without regard to case and interpret an unescaped `*` as a
  wildcard. Distinct case-sensitive URI paths can therefore match the same
  filter, and Group uniqueness is a recommendation rather than a guarantee.
  [HTTP filtering](https://github.com/xregistry/spec/blob/d290b1ec38d9e5436decb5ba0854f2321401a118/core/http.md#L3166-L3169)
  is optional. Proposed: define escaping, post-filtering, ambiguity handling
  and lookup behavior when filtering is unsupported.
- **WoT URI comparison (W57).** The [draft](https://github.com/xregistry/spec/blob/2d072a03bc8647f1d07efddede571076e8cf6553/workingdrafts/models/wot/spec.md#L867-L875)
  preserves a document's `id` verbatim as `wotid`, but its
  [resolver](https://github.com/xregistry/spec/blob/2d072a03bc8647f1d07efddede571076e8cf6553/workingdrafts/models/wot/spec.md#L1223-L1241)
  does not specify whether equivalent URI spellings identify the same target.
  Proposed: define URI comparison and ambiguity handling without rewriting the
  stored identifier.
- **WoT identifier fragments (W57).** [WoT Thing Description](https://www.w3.org/TR/wot-thing-description11/#td-vocab-id--Thing)
  permits an `id` expressed as a URI, whose generic syntax can include a
  fragment. The [draft](https://github.com/xregistry/spec/blob/2d072a03bc8647f1d07efddede571076e8cf6553/workingdrafts/models/wot/spec.md#L867-L875)
  retains that `id` as `wotid`, but its
  [reference lookup](https://github.com/xregistry/spec/blob/2d072a03bc8647f1d07efddede571076e8cf6553/workingdrafts/models/wot/spec.md#L1223-L1227)
  removes the reference fragment before matching. Proposed: define whether
  identifiers may contain fragments or how their identity differs from a
  document selector.
- **HTTP filter values (W48).** The [HTTP binding](https://github.com/xregistry/spec/blob/d290b1ec38d9e5436decb5ba0854f2321401a118/core/http.md#L3166-L3185)
  separates AND expressions with commas but does not state how to represent a
  literal comma in one value or when percent decoding occurs. Proposed: define
  value encoding and the order of decoding and expression splitting.
- **Redirect bodies (W46).** [HTTP](https://github.com/xregistry/spec/blob/d290b1ec38d9e5436decb5ba0854f2321401a118/core/http.md#L1596-L1599)
  requires exact document bytes when `$details` is absent, while
  [Resource GET](https://github.com/xregistry/spec/blob/d290b1ec38d9e5436decb5ba0854f2321401a118/core/http.md#L1969-L1979)
  permits an empty `303` response for an external document. Proposed: apply the
  byte requirement to messages whose bodies carry a document.
- **Redirect locations (W46).** The [document header rules](https://github.com/xregistry/spec/blob/d290b1ec38d9e5436decb5ba0854f2321401a118/core/http.md#L1688-L1693)
  restrict `Location` to creation and equate it with `self`, but Resource GET
  requires an external document URL in `Location` for a `303`. Proposed:
  explicitly permit the redirect location.
- **Creation with an external document (W46).** The [general response rules](https://github.com/xregistry/spec/blob/d290b1ec38d9e5436decb5ba0854f2321401a118/core/http.md#L364-L374)
  require `201` and a `self` location for a newly created entity, but the
  [document response](https://github.com/xregistry/spec/blob/d290b1ec38d9e5436decb5ba0854f2321401a118/core/http.md#L2138-L2165)
  also lists `303`. Proposed: define the status and location when creation
  selects an external document.
- **Version metadata and document locations (W45).** A [Resource document response](https://github.com/xregistry/spec/blob/d290b1ec38d9e5436decb5ba0854f2321401a118/core/http.md#L2022-L2025)
  requires `Content-Location` to equal `meta.defaultversionurl`, which
  [Core](https://github.com/xregistry/spec/blob/d290b1ec38d9e5436decb5ba0854f2321401a118/core/spec.md#L3149-L3161)
  defines as the Version metadata URL. The HTTP examples also use
  suffix-free document URLs for Version locations. Proposed: distinguish the
  metadata identity from the represented document and align the examples.
- **Multiple created Versions (W45).** [Resource processing](https://github.com/xregistry/spec/blob/d290b1ec38d9e5436decb5ba0854f2321401a118/core/spec.md#L2637-L2699)
  can create multiple Versions and then prune them, while the
  [HTTP response rule](https://github.com/xregistry/spec/blob/d290b1ec38d9e5436decb5ba0854f2321401a118/core/http.md#L370-L374)
  requires one created Version in `Content-Location`. Proposed: identify the
  last newly created Version that survives retention, or omit the header if
  none survives.
- **Single-Version pruning (W40).** [Core](https://github.com/xregistry/spec/blob/d290b1ec38d9e5436decb5ba0854f2321401a118/core/model.md#L786-L795)
  requires pruning the oldest root but also says that with `maxversions: 1`
  the old default is deleted and the new Version becomes default. A newly
  created Version can sort older than the existing default. Proposed: define
  the survivor and response for that case.
- **Header value encoding (W43).** [HTTP](https://github.com/xregistry/spec/blob/d290b1ec38d9e5436decb5ba0854f2321401a118/core/http.md#L3275-L3321)
  restricts values to `U+0021` through `U+007E` but uses literal spaces and
  treats unquoted commas as separators. Proposed: permit space and horizontal
  tab as field whitespace while encoding other nonprintable data, and specify
  that a literal comma in one scalar value is percent encoded or enclosed in a
  quoted group.
- **Control header collisions (W44).** [Events](https://github.com/xregistry/spec/blob/d290b1ec38d9e5436decb5ba0854f2321401a118/core/events.md#L149-L166)
  uses `xRegistry-xregcorrelationid` for an interaction ID, while
  [document serialization](https://github.com/xregistry/spec/blob/d290b1ec38d9e5436decb5ba0854f2321401a118/core/http.md#L1605-L1610)
  uses the same prefix for admitted scalar attributes. Proposed: distinguish
  interaction-control headers from colliding Resource attribute names. With
  the selected `xRegistry-txid` and `xRegistry-detailsurl` controls, this
  implementation rejects ambiguous document responses with `header_error`
  instead of overwriting the extension. The JSON metadata view retains it.
- **Document-view validation reasons (W37).** The [document-view rule](https://github.com/xregistry/spec/blob/d290b1ec38d9e5436decb5ba0854f2321401a118/core/spec.md#L3903-L3907)
  removes the two Version validation statuses, while the corresponding
  [reason attributes](https://github.com/xregistry/spec/blob/d290b1ec38d9e5436decb5ba0854f2321401a118/core/spec.md#L3493-L3506)
  depend on the presence and value of those statuses. Proposed: state whether
  the reasons are also omitted in document view.
- **Unknown extensions (W41).** [Core notation](https://github.com/xregistry/spec/blob/d290b1ec38d9e5436decb5ba0854f2321401a118/core/spec.md#L120-L126)
  requires storage of server-unknown extension attributes, while the
  [model rules](https://github.com/xregistry/spec/blob/d290b1ec38d9e5436decb5ba0854f2321401a118/core/spec.md#L985-L1004)
  reject names that the model does not admit. Proposed: distinguish an
  admitted attribute with unknown semantics from an inadmissible name.
- **Sticky-default overrides (W31).** [Core](https://github.com/xregistry/spec/blob/d290b1ec38d9e5436decb5ba0854f2321401a118/core/spec.md#L3197-L3219)
  permits a Resource model to set the `defaultversionsticky` default to `true`.
  W31 proposes applying the Resource type's model default, which is `false`
  unless the model overrides it, to omitted request input.
- **XSD selectors (W35).** [Schema](https://github.com/xregistry/spec/blob/d290b1ec38d9e5436decb5ba0854f2321401a118/schema/spec.md#L537-L545)
  allows XPath selection but does not define its URI encoding or namespace
  bindings. Proposed: define the URI representation, percent encoding and
  namespace context for an XSD selector.
- **API format components (W58).** The [API draft](https://github.com/xregistry/spec/blob/5f9d0134407927c0fae3b95e0aa844548e3756d6/workingdrafts/models/api/spec.md#L227-L268)
  requires nonempty Group identifiers and Version values of the form
  `<SPEC>[/<VERSION>]`, but does not define the characters allowed in either
  component. Proposed: define their syntax while retaining additional profiles.
- **OpenRPC external examples (W61).** The [API draft](https://github.com/xregistry/spec/blob/b6a3e1522e4cfbbb2fe6d01723a2b0c9cc025133/workingdrafts/models/api/spec.md#openrpc)
  identifies `OpenRPC/1.4`, but the publisher's
  [1.4.1 schema](https://github.com/open-rpc/spec/blob/v1.4.1/spec/1.4/schema.json)
  requires `value`, does not define an `externalValue` property and permits
  additional properties. Its description says the two fields are mutually
  exclusive, while the publisher's
  [1.3 prose](https://github.com/open-rpc/spec/blob/v1.4.1/spec/1.3/spec.md#example-object)
  defines `externalValue` as an alternative. Proposed: state whether the
  xRegistry profile defines a rule for these examples or defers to the
  publisher's resolution.
- **gRPC descriptor options (W60).** The [API draft](https://github.com/xregistry/spec/blob/5f9d0134407927c0fae3b95e0aa844548e3756d6/workingdrafts/models/api/spec.md#L448-L465)
  requires a serialized `FileDescriptorSet`. Descriptor validation must account
  for each file's syntax or edition. A descriptor can contain an
  `uninterpreted_option` entry and a value encoded in the option field for the
  same setting. The [Protobuf descriptor schema](https://github.com/protocolbuffers/protobuf/blob/9af5ded0528ec2a5917a13eedfa1eb22886d3cc6/src/google/protobuf/descriptor.proto#L414-L420)
  describes these entries as parser-stage data. Proposed: specify whether
  consumers interpret retained options and how they handle conflicting values.
- **GraphQL introspection (W59).** The [API draft](https://github.com/xregistry/spec/blob/5f9d0134407927c0fae3b95e0aa844548e3756d6/workingdrafts/models/api/spec.md#L548-L568)
  requires schema reconstruction from complete introspection data.
  [GraphQL introspection](https://spec.graphql.org/September2025/#sec-Schema-Introspection)
  exposes directive definitions but not arbitrary applications to schema
  elements. Proposed: define the reconstruction scope or provide supplemental
  information for applied directives.
- **Introspection completeness (W59).** The same draft requires all named types and
  deprecated members. A standalone introspection response cannot establish
  whether an unreferenced type was omitted or deprecated members were filtered.
  Proposed: distinguish the producer's completeness obligation from the
  evidence available to a consumer validating the response.
- **Introspection field aliases (W59).** [GraphQL](https://spec.graphql.org/September2025/#sec-Field-Alias)
  permits response names to differ from their field names. A response alone
  cannot always identify which field an aliased member represents, so identical
  JSON can describe different query and mutation roots. Proposed: require
  canonical response names or supply the query or alias mapping used for
  reconstruction.
- **GraphQL meta-field locators (W59).** The API draft identifies root schema fields,
  while [GraphQL](https://spec.graphql.org/September2025/#sec-Type-Name-Introspection)
  defines `__typename` implicitly and excludes it from a subscription root
  selection. Proposed: specify whether locators include implicit meta-fields
  and whether subscription selection restrictions apply.
- **OPC UA companion dependency (W54).** [The binding draft](https://github.com/xregistry/spec/blob/b6a3e1522e4cfbbb2fe6d01723a2b0c9cc025133/workingdrafts/bindings/opcua.md#2-normative-references)
  identifies the companion model as Version `0.11.0` without listing an
  artifact for that version. Proposed: identify how implementers obtain the
  reviewed dependency when it is available without implying publication.
- **OPC UA HTTPS endpoint scheme (W92).** The [catalog](https://github.com/xregistry/spec/blob/e1584f3b90b507a79e17279a542378aaf2f6ccdc/workingdrafts/models/registry/spec.md#L779-L787)
  requires a native endpoint. The [binding](https://github.com/xregistry/spec/blob/e1584f3b90b507a79e17279a542378aaf2f6ccdc/workingdrafts/bindings/opcua.md#L2975-L2983)
  mentions `https`, but [Part 6](https://reference.opcfoundation.org/specs/OPC-10000-6/v1.05.07/7.4.1)
  specifies `opc.https` for the UA endpoint. This implementation follows
  Part 6. [xregistry/spec#721](https://github.com/xregistry/spec/issues/721)
  asks whether the catalog also accepts the underlying `https` scheme.
- **Authored WoT replay pins (W93).** [Floors and Pins](https://github.com/xregistry/spec/blob/351e3fb1d5860c2c8c10ec0ec178958f9130d7bb/workingdrafts/models/wot/spec.md#L1427-L1437)
  prohibits replay pins in authored references without defining their
  expanded member IRIs or a validation diagnostic. The resolver accepts
  replay pins only as caller inputs. It does not reserve arbitrary vendor
  fields named `versionid` or `digest`. A captured exact Version URI is
  a separate identity mapping. [xregistry/spec#721](https://github.com/xregistry/spec/issues/721)
  asks which authored representations require rejection.
- **Document request headers (W94).** The [Resource PUT outline](https://github.com/xregistry/spec/blob/cbce9e42d867398e27a6aaed924952883e7bb8d9/core/http.md#L2183-L2211)
  and the corresponding Resource POST and Version PUT outlines omit optional
  markers on the two navigation headers. Version PUT also shows `isdefault`
  without a marker. The [update rule](https://github.com/xregistry/spec/blob/cbce9e42d867398e27a6aaed924952883e7bb8d9/core/http.md#L1712-L1718)
  and creation examples allow omission. The client leaves those values to
  the server, which accepts replay without trusting the submitted links.
  [xregistry/spec#721](https://github.com/xregistry/spec/issues/721) asks
  for consistent request notation. W44 covers explicit extension collisions.
- **Repeated deployment `begin` after a model change (W95).** The
  [descriptor rule](https://github.com/xregistry/spec/blob/e1584f3b90b507a79e17279a542378aaf2f6ccdc/workingdrafts/federation/spec.md#L1562-L1570)
  requires `validation_error` when the descriptor conflicts with `hasdocument`.
  The [stage reuse rule](https://github.com/xregistry/spec/blob/e1584f3b90b507a79e17279a542378aaf2f6ccdc/workingdrafts/federation/spec.md#L1593-L1597)
  returns the live stage for the same mode and descriptor. The receiver checks
  the current model first without consuming or extending the stage. An old
  commit token still fails with `stale_precondition` before revalidation.
  [xregistry/spec#721](https://github.com/xregistry/spec/issues/721) asks
  which rule takes precedence on `begin`.

The grouped header example needs no correction. Markdown code spans remove one
leading and one trailing space, so the rendered grouped values match the
application value. W43 records the remaining header-value proposals, because
[xregistry/spec#689](https://github.com/xregistry/spec/pull/689) at `94ede5e`
leaves that section unchanged. That PR already removes the separate map-header
separator example, so that example does not need another proposal.
