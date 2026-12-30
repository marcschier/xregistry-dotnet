# xRegistry working-draft editorial rules

<!-- words: backticks walkthrough -->

These rules apply to specification drafts, design notes, explanatory table
cells, and human-readable descriptions in model sources. They supplement the
[contribution guide](../../docs/CONTRIBUTING.md#spec-formatting-conventions).
They guide editorial review, not protocol conformance: a form or behavior
that Core permits is not a conformance error because the guide prefers
different wording.

An editorial change preserves the approved behavior, normative force,
formal names, literals, links, and table associations. A change to the
contract or an unresolved ambiguity is a separate review decision. The
before-and-after examples illustrate wording; they do not establish new
requirements.

## Requirements, explanation, and examples

### RULE-001: Match the document's purpose

A specification defines terms and requirements and gives the context needed
to apply them. The scope identifies what the document covers and who uses it.
An overview explains the main concepts without duplicating their requirements.
Design notes and primers can explain alternatives and tradeoffs. Proposed
behavior is distinct from requirements the specification already defines.

**Before:** The Scope describes the Registry, lists all validation steps,
and explains why another design was rejected.

**After:** The Scope identifies the Registry and its intended users. The
operation clause defines validation, and the design note explains the
alternative.

### RULE-002: Preserve normative force

Normative keywords appear in uppercase, as in
[Core's notational conventions](../../core/spec.md#notational-conventions).
The word itself signals the requirement, recommendation, or permission;
bold does not add force. Descriptions and definitions use ordinary prose.
An edit does not turn a permission or description into an obligation. If
the intended force is unclear, the editor flags it for a decision.
A modifier in a governing specification, such as Core's STRONGLY
RECOMMENDED, does not by itself define another requirement level.
The edit preserves the source wording and flags any ambiguity in force.

**Before:** The server **MAY** retain the cached value.

**After:** The server MAY retain the cached value.

### RULE-003: Use declarative prose, not commands

An independent implementation obligation names the actor and uses the
appropriate normative keyword. In a table or ordered procedure governed by
an explicit requirement, the entries can inherit the actor and normative
force from the lead-in when both are clear. Field descriptions state what
the field means rather than directing the reader. A sample caption or
informative walkthrough can use imperatives to name a task or tell the
reader how to carry out an example. This rule does not change quoted or
literal instructions.

**Before:** Store the timestamp before sending the notification.

**After:** The server MUST store the timestamp before sending the
notification.

### RULE-004: Use examples to resolve ambiguity

An example has an introduction and explains the relevant result. It
illustrates a requirement without adding one or serving as its only
definition. A block presented as a concrete JSON payload parses as JSON.
Declared pseudo-JSON, annotated or abbreviated exchanges, and full HTTP
messages with headers are not literal JSON payloads. Omissions and
placeholders use the document's declared notation. A walkthrough can
appear inside a normative specification when it is clearly identified as
informative and does not define requirements by example.

**Before:** The server compares decoded strings exactly. A walkthrough
shows how to create and compare two records.

**After:** The server compares decoded strings exactly. For example, `"/"`
and `"\/"` denote the same JSON string after decoding.

### RULE-005: Follow the surrounding document's format

Prose wraps at 80 columns where practical and follows the document's
heading scheme, link conventions, notation, and defined terms. Backticks
mark literal attribute names, values, and operation names. Formal names
and literal examples retain their spelling. When a generated artifact gets a
description from a model source, the edit belongs in the source and the
artifact is regenerated. A generated declaration replaces prose only
when the reader can see the same information in the result.

**Before:** The schema shows `versionid` as an identifier. Only the
generated description was edited.

**After:** The description changes in the model source, and the schema
is regenerated from that source.

## Actors, conditions, and outcomes

### RULE-006: Name the actor and its action

A sentence identifies who checks, maps, stores, returns, or reports a
value. Missing input, a conflict, or a state change can trigger an action;
it does not perform it. The actor is the role already established by
the specification. A shared lead-in can name the actor once for a table
or procedure. An entry names its actor if responsibility changes or
would otherwise be ambiguous. A field can contain a value, a record can
identify a Resource, and a specification can define a rule.

**Before:** A mismatch reports the source field.

**After:** If the values disagree, the server reports the source field.

### RULE-007: Place the condition where its scope is clear

For a single action with a short condition, the actor and action usually
come first. The condition comes first when it establishes the scope of
several actions, distinguishes alternatives, or makes their order clear.
The sentence keeps the same actor, condition, and normative force.

**Before:** If the requested interval is outside the range, the server
MUST reject the request.

**After:** The server MUST reject the request if the requested interval
is outside the range.

### RULE-008: Name the operation that fails and its result

A failure rule identifies the operation, triggering condition, actor,
and exact result. It states the effect on existing state when the
contract defines one. The clause can link to the error definition rather
than reproduce it; the trigger and any retry restriction or state effect
belong with the operation. A vague contrast such as "rather than silently
falling back" adds nothing when the failure already fixes the outcome.
A distinct retry restriction, diagnostic, or recovery guarantee stays
in the rule.

**Before:** An invalid interval fails as `invalid-interval` rather than
silently using the default.

**After:** The server rejects schedule creation with `invalid-interval`
if the supplied interval is invalid.

### RULE-009: Distinguish omitted, invalid, and unavailable values

A default rule states the condition that selects the default. Omitted
input, explicit `null`, invalid input, and an unresolved reference are
distinct inputs, but they need not have different outcomes. If the
governing rule equates two cases, the draft states that equivalence and
the context in which it applies. Availability is separate from validity;
a present zero is not an unavailable value. A field omitted from a
representation is not evidence that an operation removed it from the
source. The write rules determine what omission does in a request.

**Before:** The server uses the configured interval only when the request
omits it. The server does not use it when the request supplies an interval.

**After:** The server uses the configured interval only when the request
omits it.

**Before:** An omitted field does not make the saved value absent.

**After:** An omitted field does not establish that the saved record lacks
the value.

### RULE-010: State the scope of a value or operation precisely

A rule names the owning entity, applicable operation, and exact reference
target when those details affect its meaning. A field name includes its
owner when it might name more than one field. An exact placement does not
replace a separate requirement about what a consumer can assume or how it
can use another value.

**Before:** The server reports provenance outside entity metadata, not
inside it. A consumer MUST NOT interpret provenance as entity metadata.

**After:** The server reports provenance outside entity metadata.
A consumer MUST NOT interpret provenance as entity metadata.

### RULE-011: Name the behavior rather than describing it vaguely

Specific verbs identify how an actor validates, stores, transfers, or
reports data. Phrases such as "does work," "excuses an error," and
"invents a value" can obscure the operation or conflate a permitted
default with an unsupported substitute. Qualifiers such as "simply" and
"by itself" remain only when they identify a real condition, limit what
evidence proves, or help distinguish cases. When a check determines an
outcome, the rule identifies the evidence it uses where that is known.

**Before:** The server simply returns the current value.

**After:** The server returns the current value.

**Before:** The default does not excuse an invalid timeout.

**After:** The server rejects an invalid timeout without applying a default.

**Before:** If the source does not supply a timestamp, the server MUST
omit the field rather than invent a value.

**After:** If the source does not supply a timestamp, the server MUST omit
the field.

### RULE-012: Separate distinct rules without splitting their conditions

A paragraph addresses one definition, behavior, or reader question.
Independently testable requirements belong in separate sentences when a
combined sentence obscures their scope. The condition, exception, result,
and citation stay with the rule they govern. A dependent procedure need
not be split just because the actor changes or a paragraph is long.

**Before:** The server MUST reject an invalid request (leaving the
configuration unchanged), and MUST record the new revision before
reporting success if it accepts the request.

**After:** The server MUST reject an invalid request without changing the
configuration. If the server accepts the request, it MUST record the
new revision before reporting success.

### RULE-013: Make list logic and step order explicit

A list's lead-in states whether all items, at least one, or exactly one
applies. Shared conditions are stated once. Tables help when different
inputs produce different outcomes, and numbering marks steps whose order
matters. A procedure's lead-in states whether the governing rule
constrains the order, the observable outcome, or both. Numbering does
not make the exact execution order mandatory when the governing rule
requires only the same outcome. A short inline list suffices when its
logic is already clear. Tuples, signatures, and literals retain their
order and spelling.

**Before:** Before publishing an update, the server MUST confirm that the
caller can modify the target, the revision matches, and the parent exists
and permits new children if the request names one.

**After:** Before publishing an update, the server MUST confirm all of
the following:

- The caller can modify the target.
- The target's revision matches the revision in the request.
- If the request identifies a parent, that parent exists and permits new
  children.

## Terms, inputs, and representations

### RULE-014: Introduce the concept before using it

A definition starts with the concept and gives its purpose or scope
afterward. A paragraph introduces the meaning and source of a named input
before using it in a requirement. A link to a formal definition replaces a
repeated field list. A term or abbreviation keeps its definition or citation
when nearby prose is removed. An ordinary article suffices when a name
identifies the referent; "this" works when the surrounding text identifies it.

**Before:** The server uses `filter` to choose which readings to return.
The `filter` parameter contains sensor identifiers.

**After:** The `filter` parameter contains sensor identifiers. The server
uses `filter` to choose which readings to return.

### RULE-015: Use established xRegistry terms

Registry, Group, Resource, Version, and Meta entity name distinct concepts.
Metadata is distinct from document bytes, and requests and operations are
distinct from their results. Collection members and map entries keep their
names. A phrase describes the relationship directly when a compound or a
stack of nouns would hide it. Conventional compounds such as "read-only"
and "non-normative" retain their spelling.

**Before:** The server returns an error for a configuration-denied request.

**After:** The server returns an error if its configuration does not permit
the request.

### RULE-016: Distinguish identifiers, selection, and declarations

An identifier names a target, while a selection rule chooses among
candidates. A reference is distinct from the value it resolves to. A rule
identifies the actor or document that supplies a declaration and what it
states. Authorization and verification are separate from the declaration.

**Before:** The resolver checks the mode claim.

**After:** The resolver checks the mode declared in the advertisement.

### RULE-017: Distinguish decoded values from their representations

"JSON string escaping" describes alternate spellings of the same decoded
string. "Escape sequence" identifies a particular sequence or a syntax
error. A rule identifies whether it compares decoded values, serialized
bytes, or normalized text. An editorial edit does not add a normalization
step or change a wire literal.

**Before:** Equivalent JSON escapes do not change the decoded label.

**After:** Differences in JSON string escaping do not change the decoded
label.

### RULE-018: Identify the source of an imported term

An imported term cites its defining specification. An adapted definition
states the adaptation. If the same term has a different meaning in another
governing specification, the prose distinguishes the meanings and
identifies any naming decision for review rather than silently renaming
formal identifiers.

**Before:** Federation's revision pin and Core's Version ID serve
different purposes.

**After:** Federation's revision pin identifies the selected state of a
binding. Core's Version ID identifies a Version of a Resource.

## Governing clauses and local behavior

### RULE-019: Cite the clause that defines inherited behavior

A citation in running prose identifies what its target governs. For
example, [Core's Version Entity section](../../core/spec.md#version-entity)
supplies the meaning of `versionid`, so the draft can state only what it
adds. When another xRegistry specification or external standard governs
the rule, the citation points there instead of to Core. A shared citation
can cover several table rows when its scope is clear. A citation that
explains the rationale does not govern the behavior. If prose gives an
external clause title separately from the link, parentheses distinguish
the title from the sentence.

**Before:** Response size limits follow the transport specification.

**After:** The transport specification's Reply Limits clause defines
the maximum reply size.

### RULE-020: Cite inherited details without losing local rules

A link and its introduction replace inherited details when they tell the
reader what applies. The draft retains its local mapping, conditions,
limits, encodings, permissions, exceptions, failure results, and examples
needed to apply the rule. A citation to an external limit does not replace
a different limit the draft defines. If a reader needs context to
understand a requirement, a short opening sentence can supply it without
repeating the requirement.

**Before:** Core's document view uses pointers into the response with
JSON Pointer escaping. In a Meta result returned on its own,
`defaultversionurl` points to the Version at `#/related/defaultversion`.

**After:** Navigation follows [Core's document-view rules](../../core/spec.md#doc-flag).
In a Meta result returned on its own, `defaultversionurl` points to the
Version at `#/related/defaultversion`.

### RULE-021: State each requirement where it applies

The clause for an operation, representation, or entity owns the rules
that constrain it. A genuinely shared requirement has one definition;
other clauses can cite it. An overview does not repeat the operative rule
as a separate requirement. A mapping table retains every source member
and its conditions, including members represented by derivation or
explicitly not exposed.

**Before:** The overview and the commit clause both require a
precondition check.

**After:** The commit clause defines the precondition check and the
overview cites it.

**Before:** A consolidated mapping row explains how the collection
count is derived but omits the collection URL.

**After:** The mapping states how it represents both the collection
count and the URL.

## Wording

### RULE-022: Prefer positive wording when it means the same thing

A definition says what something is or how it behaves. A positive
statement replaces negative wording only when it preserves the actor,
condition, scope, outcome, and force. A negative restatement is redundant
if the positive rule already excludes the same case. A separate
prohibition, exception, failure or absence case, or guarantee about what
remains unchanged stays explicit.

**Before:** The server MUST return exactly one result per input. It MUST
NOT return a second result for any input.

**After:** The server MUST return exactly one result per input.

The rule "The resolver MUST NOT try another source after an integrity
failure" is not redundant merely because the resolver reports the
failure. Reporting and retrying are separate behaviors.

### RULE-023: Use a direct negative verb for an absence condition

When a condition depends on whether input is present, a direct negative
verb such as "does not supply" or "does not contain" states that condition.
This does not change a count requirement, a concise table value, or a
defined term. A real absence condition does not become an affirmative
assertion simply to avoid a negative sentence.

**Before:** If the request supplies no interval, the server uses the
configured interval.

**After:** If the request does not supply an interval, the server uses the
configured interval.

### RULE-024: State a verifiable result without inventing behavior

A requirement identifies the condition, observable result, and any
state it leaves unchanged. A tester can check the behavior,
artifact, or declaration the rule actually governs. If existing text
does not establish the outcome or criterion, the editor flags that gap
rather than choosing a mechanism, limit, or error.

**Before:** The server MUST use a robust cache.

**After:** The contract needs a decision about when caching matters
and what result an implementation guarantees.

### RULE-025: Describe current behavior in the present tense

A first edition describes what the specification defines without implying
a comparison with an earlier draft or edition. Continuity language applies
when a value or behavior stays unchanged through an operation or over
time. "Has" or a direct statement of the applicable rule describes a
static relationship. This convention applies to descriptions of current
behavior, not to informative history, migration notes, or explicitly
labeled proposals.

**Before:** Direct reads keep their own error contract.

**After:** Direct reads have their own error contract.

### RULE-026: Keep tooling out of specifications

Specification examples explain the model, wire format, or observable
behavior. Fixture descriptions, helper scripts, tests, and commands for
generating, running, or checking examples belong in supporting
documentation, as do tool-specific command tips. Client behavior that
changes what is sent, stored, or returned belongs in its defining clause
even when a tool performs it. Conformance describes what implementations
do.

**Before:** A conforming resolver rejects a package with a missing
internal record and passes the sample validation script.

**After:** A resolver rejects a package with a missing internal record.
The sample validation command belongs in the supporting guide.
