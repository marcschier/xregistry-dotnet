// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace XRegistry.Federation;

/// <summary>Completes communication metadata of a partial Thing Description using explicit host values.</summary>
public static class WotThingDescriptionCompletion
{
    private static readonly RegistryNumber s_jsonLdVersion = RegistryNumber.Parse("1.1");

    /// <summary>Adds missing forms and security metadata without replacing authored declarations.</summary>
    /// <remarks>
    /// The completion object may contain root <c>base</c>, <c>forms</c>, <c>security</c>, <c>securityDefinitions</c>,
    /// <c>schemaDefinitions</c>, <c>uriVariables</c>, and <c>version.instance</c>, plus <c>forms</c> or <c>uriVariables</c>
    /// on existing affordances. Security definitions, named schemas and URI variable maps can add names
    /// but cannot replace existing entries in the same map.
    /// This operation uses canonical TD JSON member names, checks title, identity, form shape and security names, and never
    /// dereferences an address. Full TD and protocol validation remain the caller's responsibility.
    /// </remarks>
    public static RegistryJson Complete(RegistryJson partial, RegistryJson completion, FederationReadBudget? budget = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(partial);
        ArgumentNullException.ThrowIfNull(completion);
        cancellationToken.ThrowIfCancellationRequested();
        budget ??= new();
        var root = FederationJson.BoundedObject(partial.RootElement, budget, cancellationToken);
        var additions = FederationJson.BoundedObject(completion.RootElement, budget, cancellationToken);
        if (root["title"] is not JsonValue title || !title.TryGetValue<string>(out _))
        {
            throw FederationJson.Invalid("A Thing Description requires a string title.");
        }
        ValidatePresentation(root);
        ValidateThingMetadata();
        ValidateAuthoredContext();
        if (root.TryGetPropertyValue("id", out var identity))
        {
            if (!TryText(identity, out var id))
            {
                throw FederationJson.Invalid("A Thing Description id must be an absolute URI.");
            }
            budget.ChargeWork(1L + id.Length);
            if (!UriSyntax.IsInternationalizedReference(id, out var absolute) || !absolute)
            {
                throw FederationJson.Invalid("A Thing Description id must be an absolute URI.");
            }
        }
        // Transfer owned completion nodes without cloning their subtrees.
        foreach (var (name, value) in DetachMembers(additions))
        {
            cancellationToken.ThrowIfCancellationRequested();
            budget.ChargeWork(1L + name.Length);
            if (name == "version")
            {
                if (value is not JsonObject { Count: 1 } suppliedVersion ||
                    !suppliedVersion.ContainsKey("instance"))
                {
                    throw FederationJson.Invalid("A Thing Description completion may only add version.instance.");
                }
                if (!root.TryGetPropertyValue(name, out var authoredVersion))
                {
                    AddMissing(root, name, suppliedVersion);
                }
                else if (authoredVersion is JsonObject version)
                {
                    var instance = suppliedVersion["instance"];
                    suppliedVersion.Clear();
                    AddMissing(version, "instance", instance);
                }
                else
                {
                    throw FederationJson.Invalid("A Thing Description version must be an object.");
                }
                continue;
            }
            if (name is "securityDefinitions" or "schemaDefinitions" or "uriVariables")
            {
                AddNamedEntries(root, name, value);
                continue;
            }
            if (name is "base" or "forms" or "security")
            {
                AddMissing(root, name, value);
                continue;
            }
            if (name is not ("properties" or "actions" or "events") || value is not JsonObject configured ||
                root[name] is not JsonObject existing)
            {
                throw FederationJson.Invalid("A Thing Description completion may only add communication metadata to existing declarations.");
            }
            foreach (var (affordance, patch) in configured)
            {
                cancellationToken.ThrowIfCancellationRequested();
                budget.ChargeWork(1L + affordance.Length);
                if (existing[affordance] is not JsonObject target || patch is not JsonObject { Count: > 0 } fields)
                {
                    throw FederationJson.Invalid("An affordance completion must add metadata to an existing affordance.");
                }
                foreach (var (member, declaration) in DetachMembers(fields))
                {
                    if (member is not ("forms" or "uriVariables"))
                    {
                        throw FederationJson.Invalid("An affordance completion may only add forms or uriVariables.");
                    }
                    if (member == "uriVariables") { AddNamedEntries(target, member, declaration); }
                    else { AddMissing(target, member, declaration); }
                }
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        var resultLimits = new RegistryJsonLimits
        {
            MaxBytes = budget.Limits.MaxResultBytes,
            MaxDepth = budget.Limits.MaxJsonDepth
        };
        BoundedJsonBufferWriter encoded;
        try
        {
            encoded = RegistryJson.WriteBounded(writer => root.WriteTo(writer), resultLimits);
        }
        catch (RegistryException exception)
        {
            throw FederationJson.FromCore(exception);
        }

        if (root.TryGetPropertyValue("version", out var completedVersion))
        {
            if (completedVersion is not JsonObject version ||
                version["instance"] is not JsonValue instance || !instance.TryGetValue<string>(out _) ||
                version.TryGetPropertyValue("model", out var model) &&
                (model is not JsonValue modelValue || !modelValue.TryGetValue<string>(out _)))
            {
                throw FederationJson.Invalid("A Thing Description version requires a string instance and an optional string model.");
            }
        }

        if (root.TryGetPropertyValue("base", out var authoredBase))
        {
            if (!TryText(authoredBase, out var documentBase) || documentBase.Contains('#'))
            {
                throw FederationJson.Invalid("A Thing Description base must be an absolute URI without a fragment.");
            }
            FederationJson.DocumentAbsoluteReference(documentBase, budget, cancellationToken);
        }

        if (root["securityDefinitions"] is not JsonObject { Count: > 0 } definitions)
        {
            throw FederationJson.Invalid("A Thing Description requires named security definitions.");
        }
        var dependencies = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var (name, definition) in definitions)
        {
            cancellationToken.ThrowIfCancellationRequested();
            budget.ChargeWork(1L + name.Length);
            if (name.Length == 0 || definition is not JsonObject scheme || !TryText(scheme["scheme"], out var kind))
            {
                throw FederationJson.Invalid("Each named security definition must declare a scheme.");
            }
            ValidatePresentation(scheme, includeTitle: false);
            if (scheme.TryGetPropertyValue("proxy", out var proxy))
            {
                ValidateReference(proxy, "A Thing Description security scheme proxy");
            }
            var one = scheme.TryGetPropertyValue("oneOf", out var oneOf);
            var all = scheme.TryGetPropertyValue("allOf", out var allOf);
            if (kind != "combo")
            {
                if (one || all) { throw FederationJson.Invalid("Only a combo security scheme can declare combo dependencies."); }
                if (kind is "basic" or "digest" or "apikey" or "bearer") { ValidateCredentialPlacement(scheme, kind); }
                if (kind == "psk") { ValidateSecurityText(scheme, kind, "identity"); }
                if (kind == "oauth2") { ValidateOAuth2(scheme); }
                continue;
            }
            if (one == all || (one ? oneOf : allOf) is not JsonArray { Count: >= 2 } members)
            {
                throw FederationJson.Invalid("A combo security scheme requires one list of at least two dependencies.");
            }
            var distinct = new HashSet<string>(StringComparer.Ordinal);
            var children = new List<string>(members.Count);
            foreach (var member in members)
            {
                var child = ReadSecurityName(member);
                if (!distinct.Add(child))
                {
                    throw FederationJson.Invalid("A combo security scheme requires distinct dependencies.");
                }
                children.Add(child);
            }
            dependencies.Add(name, children);
        }
        ValidateComboDependencies(dependencies, budget, cancellationToken);
        ValidateSecurity(root["security"]);
        ValidateUriVariableDeclarations(root);
        if (root.TryGetPropertyValue("schemaDefinitions", out var namedSchemas))
        {
            ValidateSchemaMap(namedSchemas, "schemaDefinitions", 1, scalarOnly: false);
        }
        if (root.TryGetPropertyValue("links", out var links)) { ValidateLinks(links); }
        if (root.TryGetPropertyValue("forms", out var rootForms)) { ValidateForms(rootForms, category: null, owner: root); }
        foreach (var category in new[] { "properties", "actions", "events" })
        {
            if (!root.TryGetPropertyValue(category, out var value)) { continue; }
            if (value is not JsonObject map)
            {
                throw FederationJson.Invalid("A Thing Description affordance map must be an object.");
            }
            foreach (var (name, definition) in map)
            {
                cancellationToken.ThrowIfCancellationRequested();
                budget.ChargeWork(1L + name.Length);
                if (definition is not JsonObject affordance)
                {
                    throw FederationJson.Invalid("A Thing Description affordance must be an object.");
                }
                ValidateAffordanceMetadata(affordance, category);
                ValidateUriVariableDeclarations(affordance);
                ValidateForms(affordance["forms"], category, affordance);
            }
        }

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            return RegistryJson.Parse(encoded.WrittenSpan, resultLimits);
        }
        catch (RegistryException exception)
        {
            throw FederationJson.FromCore(exception);
        }

        void AddNamedEntries(JsonObject owner, string member, JsonNode? value)
        {
            if (!owner.TryGetPropertyValue(member, out var authored))
            {
                AddMissing(owner, member, value);
                return;
            }
            if (authored is not JsonObject existing || value is not JsonObject supplied)
            {
                throw FederationJson.Invalid($"A Thing Description {member} member must be a definitions map.");
            }
            foreach (var (key, definition) in DetachMembers(supplied))
            {
                cancellationToken.ThrowIfCancellationRequested();
                budget.ChargeWork(1L + key.Length);
                if (existing.ContainsKey(key))
                {
                    throw FederationJson.Invalid($"Thing Description completion must not replace '{key}' in {member}.");
                }
                existing.Add(key, definition);
            }
        }

        void ValidateAuthoredContext()
        {
            if (!root.TryGetPropertyValue("@context", out var context)) { return; }
            if (context is JsonArray entries)
            {
                foreach (var entry in entries) { ValidateEntry(entry); }
            }
            else
            {
                ValidateEntry(context);
            }

            void ValidateEntry(JsonNode? entry)
            {
                cancellationToken.ThrowIfCancellationRequested();
                budget.ChargeWork();
                if (entry is JsonObject inline)
                {
                    if (inline.TryGetPropertyValue("@language", out var language) && language is not null)
                    {
                        if (!TryText(language, out var tag))
                        {
                            throw FederationJson.Invalid("A Thing Description context @language must be a language tag or null.");
                        }
                        ValidateLanguageTag(tag, "context @language");
                    }
                    if (inline.TryGetPropertyValue("@direction", out var direction) && direction is not null &&
                        (!TryText(direction, out var textDirection) || textDirection is not ("ltr" or "rtl")))
                    {
                        throw FederationJson.Invalid("A Thing Description context @direction must be ltr, rtl, or null.");
                    }
                    if (inline.TryGetPropertyValue("@version", out var version) &&
                        (version?.GetValueKind() != JsonValueKind.Number ||
                            !ReadSchemaNumber(version).Equals(s_jsonLdVersion)))
                    {
                        throw FederationJson.Invalid("A Thing Description context @version must be the number 1.1.");
                    }
                    if (inline.TryGetPropertyValue("@base", out var contextBase))
                    {
                        ValidateContextReference(contextBase, "@base", allowNull: true);
                    }
                    if (inline.TryGetPropertyValue("@import", out var import))
                    {
                        ValidateContextReference(import, "@import", allowNull: false);
                    }
                    foreach (var member in new[] { "@propagate", "@protected" })
                    {
                        if (inline.TryGetPropertyValue(member, out var flag) &&
                            flag?.GetValueKind() is not (JsonValueKind.True or JsonValueKind.False))
                        {
                            throw FederationJson.Invalid($"A Thing Description context {member} must be Boolean.");
                        }
                    }
                    return;
                }
                if (!TryText(entry, out var reference))
                {
                    throw FederationJson.Invalid("A Thing Description context entry must be an object or URI or IRI reference.");
                }
                budget.ChargeWork(reference.Length);
                if (!UriSyntax.IsInternationalizedReference(reference, out _))
                {
                    throw FederationJson.Invalid("A Thing Description context entry must be an object or URI or IRI reference.");
                }
            }

            void ValidateContextReference(JsonNode? value, string member, bool allowNull)
            {
                if (allowNull && value is null) { return; }
                if (value is not JsonValue json || !json.TryGetValue<string>(out var reference) || reference is null)
                {
                    throw InvalidReference();
                }
                budget.ChargeWork(1L + reference.Length);
                if (!UriSyntax.IsInternationalizedReference(reference, out _))
                {
                    throw InvalidReference();
                }

                FederationException InvalidReference() => FederationJson.Invalid(
                    $"A Thing Description context {member} must be an IRI reference{(allowNull ? " or null" : "")}.");
            }
        }

        void ValidateThingMetadata()
        {
            foreach (var name in new[] { "created", "modified" })
            {
                if (!root.TryGetPropertyValue(name, out var value)) { continue; }
                if (!TryText(value, out var text))
                {
                    throw FederationJson.Invalid($"A Thing Description {name} must be an RFC 3339 timestamp.");
                }
                budget.ChargeWork(1L + text.Length);
                if (!ScalarValues.TryTimestamp(text, out _))
                {
                    throw FederationJson.Invalid($"A Thing Description {name} must be an RFC 3339 timestamp.");
                }
            }
            if (root.TryGetPropertyValue("support", out var support))
            {
                ValidateReference(support, "A Thing Description support");
            }
            if (root.TryGetPropertyValue("profile", out var profile))
            {
                if (profile is JsonArray profiles)
                {
                    foreach (var item in profiles) { ValidateReference(item, "A Thing Description profile"); }
                }
                else
                {
                    ValidateReference(profile, "A Thing Description profile");
                }
            }
        }

        void ValidateReference(JsonNode? value, string subject)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!TryText(value, out var text))
            {
                throw FederationJson.Invalid($"{subject} must contain a URI or IRI reference.");
            }
            budget.ChargeWork(1L + text.Length);
            if (!UriSyntax.IsInternationalizedReference(text, out _))
            {
                throw FederationJson.Invalid($"{subject} must contain a URI or IRI reference.");
            }
        }

        void ValidateLinks(JsonNode? value)
        {
            if (value is not JsonArray links)
            {
                throw FederationJson.Invalid("A Thing Description links member must be an array of Link objects.");
            }
            foreach (var item in links)
            {
                cancellationToken.ThrowIfCancellationRequested();
                budget.ChargeWork();
                if (item is not JsonObject link)
                {
                    throw FederationJson.Invalid("A Thing Description link must be an object.");
                }
                ValidateLinkReference(link["href"], "href");
                if (link.TryGetPropertyValue("anchor", out var anchor)) { ValidateLinkReference(anchor, "anchor"); }
                if (link.TryGetPropertyValue("type", out var mediaType))
                {
                    ValidateMediaType(mediaType, "A Thing Description link type");
                }
                if (link.TryGetPropertyValue("sizes", out var sizes))
                {
                    ValidateIconSizes(link["rel"], sizes);
                }
                foreach (var (member, field) in link)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    budget.ChargeWork();
                    if (member == "rel" && field?.GetValueKind() != JsonValueKind.String)
                    {
                        throw FederationJson.Invalid($"A Thing Description link {member} must be a string.");
                    }
                    if (member != "hreflang") { continue; }
                    if (field is JsonValue json && json.TryGetValue<string>(out var tag) && tag is not null)
                    {
                        ValidateLanguageTag(tag, "link hreflang");
                        continue;
                    }
                    if (field is not JsonArray languages)
                    {
                        throw FederationJson.Invalid("A Thing Description link hreflang must be a string or an array of strings.");
                    }
                    foreach (var language in languages)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        budget.ChargeWork();
                        if (language is not JsonValue entry || !entry.TryGetValue<string>(out var languageTag) || languageTag is null)
                        {
                            throw FederationJson.Invalid("A Thing Description link hreflang must be a string or an array of strings.");
                        }
                        ValidateLanguageTag(languageTag, "link hreflang");
                    }
                }
            }
        }

        void ValidateIconSizes(JsonNode? relation, JsonNode? value)
        {
            if (!TryText(relation, out var rel) || !rel.Equals("icon", StringComparison.OrdinalIgnoreCase))
            {
                throw FederationJson.Invalid("A Thing Description link sizes member applies only to icon links.");
            }
            if (!TryText(value, out var text))
            {
                throw FederationJson.Invalid("A Thing Description icon sizes member requires one or more dimensions written as heightxwidth.");
            }
            budget.ChargeWork(1L + text.Length);
            var remaining = text.AsSpan().Trim(' ');
            if (remaining.IsEmpty)
            {
                throw FederationJson.Invalid("A Thing Description icon sizes member requires one or more dimensions written as heightxwidth.");
            }
            while (!remaining.IsEmpty)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var separator = remaining.IndexOf(' ');
                var size = separator < 0 ? remaining : remaining[..separator];
                var cross = size.IndexOf('x');
                if (cross < 0 || !PositiveDigits(size[..cross]) || !PositiveDigits(size[(cross + 1)..]))
                {
                    throw FederationJson.Invalid("A Thing Description icon sizes member requires positive dimensions written as heightxwidth.");
                }
                remaining = separator < 0 ? [] : remaining[(separator + 1)..].TrimStart(' ');
            }

            static bool PositiveDigits(ReadOnlySpan<char> digits) =>
                !digits.IsEmpty && !digits.ContainsAnyExceptInRange('0', '9') && digits.ContainsAnyExcept('0');
        }

        void ValidateLinkReference(JsonNode? value, string member)
        {
            if (value is not JsonValue json || !json.TryGetValue<string>(out var text) || text is null)
            {
                throw FederationJson.Invalid($"A Thing Description link {member} must be a URI or IRI reference.");
            }
            budget.ChargeWork(1L + text.Length);
            if (!UriSyntax.IsInternationalizedReference(text, out _))
            {
                throw FederationJson.Invalid($"A Thing Description link {member} must be a URI or IRI reference.");
            }
        }

        void ValidateAffordanceMetadata(JsonObject affordance, string category)
        {
            if (category != "properties") { ValidatePresentation(affordance); }
            switch (category)
            {
                case "properties":
                    CheckBoolean("observable");
                    ValidateDataSchema(affordance, 1, scalarOnly: false);
                    break;
                case "actions":
                    CheckBoolean("safe");
                    CheckBoolean("idempotent");
                    CheckBoolean("synchronous");
                    CheckSchema("input");
                    CheckSchema("output");
                    break;
                case "events":
                    CheckSchema("subscription");
                    CheckSchema("data");
                    CheckSchema("dataResponse");
                    CheckSchema("cancellation");
                    break;
            }

            void CheckBoolean(string member)
            {
                if (affordance.TryGetPropertyValue(member, out var value) &&
                    (value is not JsonValue json || !json.TryGetValue<bool>(out _)))
                {
                    throw FederationJson.Invalid($"Thing Description affordance {member} must be Boolean.");
                }
            }

            void CheckSchema(string member)
            {
                if (!affordance.TryGetPropertyValue(member, out var value)) { return; }
                if (value is not JsonObject schema)
                {
                    throw FederationJson.Invalid($"Thing Description affordance {member} must be a DataSchema object.");
                }
                ValidateDataSchema(schema, 1, scalarOnly: false);
            }
        }

        void ValidateSemanticTypes(JsonObject owner)
        {
            if (!owner.TryGetPropertyValue("@type", out var value)) { return; }
            if (value is JsonArray types)
            {
                foreach (var type in types) { ValidateType(type); }
                return;
            }
            ValidateType(value);

            void ValidateType(JsonNode? type)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!TryText(type, out var text))
                {
                    throw FederationJson.Invalid("A Thing Description @type must be a nonempty string or an array of nonempty strings.");
                }
                budget.ChargeWork(1L + text.Length);
            }
        }

        void ValidatePresentation(JsonObject owner, bool includeTitle = true)
        {
            ValidateSemanticTypes(owner);
            if (includeTitle && owner.TryGetPropertyValue("title", out var localTitle) && localTitle?.GetValueKind() != JsonValueKind.String ||
                owner.TryGetPropertyValue("description", out var description) && description?.GetValueKind() != JsonValueKind.String)
            {
                throw FederationJson.Invalid("A Thing Description title or description must be a string.");
            }
            if (includeTitle) { ValidateLanguageMap("titles"); }
            ValidateLanguageMap("descriptions");

            void ValidateLanguageMap(string member)
            {
                if (!owner.TryGetPropertyValue(member, out var value)) { return; }
                if (value is not JsonObject map)
                {
                    throw FederationJson.Invalid($"A Thing Description {member} member must be a language map.");
                }
                foreach (var (language, text) in map)
                {
                    ValidateLanguageTag(language, member);
                    if (text?.GetValueKind() != JsonValueKind.String)
                    {
                        throw FederationJson.Invalid($"A Thing Description {member} language map must contain string values.");
                    }
                }
            }
        }

        void ValidateLanguageTag(string tag, string member)
        {
            cancellationToken.ThrowIfCancellationRequested();
            budget.ChargeWork(1L + tag.Length);
            if (!WotLanguageTag.IsWellFormed(tag))
            {
                throw FederationJson.Invalid($"A Thing Description {member} language tag must be well-formed BCP 47.");
            }
        }

        void ValidateForms(JsonNode? value, string? category, JsonObject owner)
        {
            if (value is not JsonArray { Count: > 0 } forms)
            {
                throw FederationJson.Invalid("A Thing Description forms member must be a nonempty array.");
            }
            foreach (var item in forms)
            {
                cancellationToken.ThrowIfCancellationRequested();
                budget.ChargeWork();
                if (item is not JsonObject form || !TryText(form["href"], out var target))
                {
                    throw FederationJson.Invalid("A Thing Description form requires an authored href.");
                }
                budget.ChargeWork(target.Length);
                if (!UriSyntax.IsInternationalizedReference(target, out _) &&
                    (!target.Contains('{') || !UriSyntax.IsTemplate(target)))
                {
                    throw FederationJson.Invalid("A Thing Description form href must be a URI reference or URI template.");
                }
                ValidateFormMedia(form);
                ValidateFormResponses(form);
                ValidateScopes(form, "form");
                if (form.TryGetPropertyValue("op", out var operations))
                {
                    if (operations is JsonArray { Count: > 0 } list)
                    {
                        foreach (var operation in list) { ValidateOperation(operation, category); }
                    }
                    else
                    {
                        ValidateOperation(operations, category);
                    }
                }
                else if (category is null)
                {
                    throw FederationJson.Invalid("A Thing-level form requires an explicit op.");
                }
                if (!form.TryGetPropertyValue("security", out var security)) { security = root["security"]; }
                ValidateTemplateVariables(target, owner, security);
            }
        }

        void ValidateScopes(JsonObject owner, string subject)
        {
            if (!owner.TryGetPropertyValue("scopes", out var value)) { return; }
            if (value is JsonArray scopes)
            {
                foreach (var scope in scopes) { ValidateName(scope); }
                return;
            }
            ValidateName(value);

            void ValidateName(JsonNode? scope)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!TryText(scope, out var name))
                {
                    throw FederationJson.Invalid($"A Thing Description {subject} scopes member requires a scope identifier or an array of scope identifiers.");
                }
                budget.ChargeWork(1L + name.Length);
            }
        }

        void ValidateTemplateVariables(string target, JsonObject owner, JsonNode? security)
        {
            var pending = new Queue<string>();
            if (security is JsonArray { Count: > 0 } names)
            {
                foreach (var name in names) { pending.Enqueue(ReadSecurityName(name)); }
            }
            else
            {
                pending.Enqueue(ReadSecurityName(security));
            }
            var visited = new HashSet<string>(StringComparer.Ordinal);
            var securityVariables = new HashSet<string>(StringComparer.Ordinal);
            while (pending.TryDequeue(out var name))
            {
                cancellationToken.ThrowIfCancellationRequested();
                budget.ChargeWork(1L + name.Length);
                if (!visited.Add(name)) { continue; }
                if (dependencies.TryGetValue(name, out var children))
                {
                    foreach (var child in children)
                    {
                        budget.ChargeWork();
                        pending.Enqueue(child);
                    }
                }
                var scheme = definitions[name]!.AsObject();
                if (!TryText(scheme["in"], out var placement) || placement != "uri") { continue; }
                if (!TryText(scheme["name"], out var variable))
                {
                    throw FederationJson.Invalid("A URI security scheme must name its form template variable.");
                }
                budget.ChargeWork(1L + variable.Length);
                securityVariables.Add(variable);
            }

            var local = owner["uriVariables"] as JsonObject;
            var shared = root["uriVariables"] as JsonObject;
            foreach (var name in WotRegistryResolver.EnumerateValidatedTemplateVariables(target, budget, cancellationToken)
                .Distinct(StringComparer.Ordinal))
            {
                var declared = local?.ContainsKey(name) == true || shared?.ContainsKey(name) == true;
                if (securityVariables.Remove(name))
                {
                    if (declared) { throw FederationJson.Invalid("A form URI variable cannot be declared for both data and security."); }
                }
                else if (!declared)
                {
                    throw FederationJson.Invalid("A form URI template variable requires a matching uriVariables declaration or URI security scheme.");
                }
            }
            if (securityVariables.Count != 0)
            {
                throw FederationJson.Invalid("A form target must include the variables named by its URI security schemes.");
            }
        }

        void ValidateUriVariableDeclarations(JsonObject owner)
        {
            if (!owner.TryGetPropertyValue("uriVariables", out var value)) { return; }
            ValidateSchemaMap(value, "uriVariables", 1, scalarOnly: true);
        }

        void ValidateSchemaMap(JsonNode? value, string member, int depth, bool scalarOnly)
        {
            if (value is not JsonObject map)
            {
                throw FederationJson.Invalid($"A Thing Description {member} member must be a map of DataSchemas.");
            }
            foreach (var (name, definition) in map)
            {
                cancellationToken.ThrowIfCancellationRequested();
                budget.ChargeWork(1L + name.Length);
                ValidateDataSchema(definition, depth, scalarOnly);
            }
        }

        void ValidateDataSchema(JsonNode? value, int depth, bool scalarOnly)
        {
            cancellationToken.ThrowIfCancellationRequested();
            budget.CheckDepth(depth);
            budget.ChargeWork();
            if (value is not JsonObject schema)
            {
                throw FederationJson.Invalid("A Thing Description DataSchema must be an object.");
            }
            ValidatePresentation(schema);
            var integer = false;
            if (schema.TryGetPropertyValue("type", out var type))
            {
                if (!TryText(type, out var name) ||
                    name is not ("string" or "number" or "integer" or "boolean" or "null" or "object" or "array"))
                {
                    throw FederationJson.Invalid("A Thing Description DataSchema has an invalid type.");
                }
                if (scalarOnly && name is ("object" or "array"))
                {
                    throw FederationJson.Invalid("A Thing Description URI variable cannot use a non-scalar DataSchema type.");
                }
                integer = name == "integer";
            }
            ValidateDataSchemaConstraints(schema, integer);
            if (schema.TryGetPropertyValue("oneOf", out var alternatives))
            {
                if (alternatives is not JsonArray { Count: > 0 } options)
                {
                    throw FederationJson.Invalid("A Thing Description DataSchema oneOf must be a nonempty array of DataSchemas.");
                }
                foreach (var option in options) { ValidateDataSchema(option, depth + 1, scalarOnly); }
            }
            if (schema.TryGetPropertyValue("properties", out var properties))
            {
                ValidateSchemaMap(properties, "DataSchema properties", depth + 1, scalarOnly: false);
            }
            if (schema.TryGetPropertyValue("items", out var items))
            {
                if (items is JsonArray tuple)
                {
                    foreach (var item in tuple) { ValidateDataSchema(item, depth + 1, scalarOnly: false); }
                }
                else
                {
                    ValidateDataSchema(items, depth + 1, scalarOnly: false);
                }
            }
        }

        void ValidateDataSchemaConstraints(JsonObject schema, bool integer)
        {
            RegistryNumber? minimum = null, maximum = null, exclusiveMinimum = null, exclusiveMaximum = null;
            RegistryNumber? minItems = null, maxItems = null, minLength = null, maxLength = null;
            foreach (var (member, value) in schema)
            {
                cancellationToken.ThrowIfCancellationRequested();
                budget.ChargeWork();
                switch (member)
                {
                    case "readOnly" or "writeOnly" when value?.GetValueKind() is not (JsonValueKind.True or JsonValueKind.False):
                        throw FederationJson.Invalid($"DataSchema {member} must be Boolean.");
                    case "unit" or "format" or "pattern" or "contentEncoding" or "contentMediaType"
                        when value?.GetValueKind() != JsonValueKind.String:
                        throw FederationJson.Invalid($"DataSchema {member} must be a string.");
                    case "enum" when value is not JsonArray:
                        throw FederationJson.Invalid("DataSchema enum must be an array.");
                    case "required":
                        if (value is not JsonArray names)
                        {
                            throw FederationJson.Invalid("DataSchema required must be an array of strings.");
                        }
                        foreach (var name in names)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            budget.ChargeWork();
                            if (name?.GetValueKind() != JsonValueKind.String)
                            {
                                throw FederationJson.Invalid("DataSchema required must be an array of strings.");
                            }
                        }
                        break;
                    case "minimum" or "maximum" or "exclusiveMinimum" or "exclusiveMaximum":
                        if (value is null || value.GetValueKind() != JsonValueKind.Number)
                        {
                            throw FederationJson.Invalid($"DataSchema {member} must be a number.");
                        }
                        var bound = ReadSchemaNumber(value);
                        if (integer && !bound.IsInteger)
                        {
                            throw FederationJson.Invalid($"Integer DataSchema {member} must be an integer.");
                        }
                        switch (member)
                        {
                            case "minimum": minimum = bound; break;
                            case "maximum": maximum = bound; break;
                            case "exclusiveMinimum": exclusiveMinimum = bound; break;
                            case "exclusiveMaximum": exclusiveMaximum = bound; break;
                        }
                        break;
                    case "minItems" or "maxItems" or "minLength" or "maxLength":
                        if (value is null || value.GetValueKind() != JsonValueKind.Number)
                        {
                            throw FederationJson.Invalid($"DataSchema {member} must be an unsigned integer in the 32-bit range.");
                        }
                        var count = ReadSchemaNumber(value);
                        if (!WotDataSchemaConstraints.IsUnsignedInt(count, budget))
                        {
                            throw FederationJson.Invalid($"DataSchema {member} must be an unsigned integer in the 32-bit range.");
                        }
                        switch (member)
                        {
                            case "minItems": minItems = count; break;
                            case "maxItems": maxItems = count; break;
                            case "minLength": minLength = count; break;
                            case "maxLength": maxLength = count; break;
                        }
                        break;
                    case "multipleOf":
                        if (value is null || value.GetValueKind() != JsonValueKind.Number ||
                            ReadSchemaNumber(value) is not { Significand.Sign: > 0 } multiple)
                        {
                            throw FederationJson.Invalid("DataSchema multipleOf must be a positive number.");
                        }
                        if (integer && !multiple.IsInteger)
                        {
                            throw FederationJson.Invalid("Integer DataSchema multipleOf must be an integer.");
                        }
                        break;
                }
            }
            CheckOrder(minimum, maximum, false, "minimum", "maximum");
            CheckOrder(minimum, exclusiveMaximum, true, "minimum", "exclusiveMaximum");
            CheckOrder(exclusiveMinimum, maximum, true, "exclusiveMinimum", "maximum");
            CheckOrder(exclusiveMinimum, exclusiveMaximum, true, "exclusiveMinimum", "exclusiveMaximum");
            CheckOrder(minItems, maxItems, false, "minItems", "maxItems");
            CheckOrder(minLength, maxLength, false, "minLength", "maxLength");

            void CheckOrder(RegistryNumber? lower, RegistryNumber? upper, bool exclusive, string lowerName, string upperName)
            {
                if (lower is null || upper is null) { return; }
                var comparison = lower.CompareNumeric(upper, budget.ChargeWork);
                if (comparison > 0 || exclusive && comparison == 0)
                {
                    throw FederationJson.Invalid($"DataSchema {lowerName} and {upperName} define an inverted or empty range.");
                }
            }
        }

        RegistryNumber ReadSchemaNumber(JsonNode value)
        {
            try
            {
                return RegistryNumber.FromElement(value.GetValue<JsonElement>(), limits: null, budget.ChargeWork);
            }
            catch (RegistryException exception)
            {
                throw FederationJson.FromCore(exception);
            }
        }

        void ValidateFormMedia(JsonObject form)
        {
            if (form.TryGetPropertyValue("contentType", out var declaredType)) { ValidateMediaType(declaredType); }
            if (form.TryGetPropertyValue("contentCoding", out var coding))
            {
                if (!TryText(coding, out var text))
                {
                    throw FederationJson.Invalid("A form contentCoding must be a nonempty string.");
                }
                budget.ChargeWork(1L + text.Length);
            }
            if (form.TryGetPropertyValue("subprotocol", out var subprotocol))
            {
                if (!TryText(subprotocol, out var text))
                {
                    throw FederationJson.Invalid("A form subprotocol must be a nonempty string.");
                }
                budget.ChargeWork(1L + text.Length);
            }
        }

        void ValidateMediaType(JsonNode? declaredType, string subject = "A form contentType")
        {
            if (!TryText(declaredType, out var text))
            {
                throw FederationJson.Invalid($"{subject} must be a concrete media type.");
            }
            budget.ChargeWork(1L + text.Length);
            if (!MediaTypeHeaderValue.TryParse(text, out var parsed) ||
                parsed.MediaType is not { } mediaType || mediaType.Contains('*'))
            {
                throw FederationJson.Invalid($"{subject} must be a concrete media type.");
            }
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var parameter in parsed.Parameters)
            {
                cancellationToken.ThrowIfCancellationRequested();
                budget.ChargeWork();
                if (parameter.Value is null || !names.Add(parameter.Name))
                {
                    throw FederationJson.Invalid($"{subject} requires distinct, valued media type parameters.");
                }
            }
        }

        void ValidateFormResponses(JsonObject form)
        {
            if (form.TryGetPropertyValue("response", out var response))
            {
                if (response is not JsonObject primary || !primary.TryGetPropertyValue("contentType", out var contentType))
                {
                    throw FederationJson.Invalid("A form response must be an object with a contentType.");
                }
                ValidateMediaType(contentType);
            }
            if (!form.TryGetPropertyValue("additionalResponses", out var additional)) { return; }
            if (additional is not JsonArray responses)
            {
                throw FederationJson.Invalid("Form additionalResponses must be an array of objects.");
            }
            foreach (var value in responses)
            {
                cancellationToken.ThrowIfCancellationRequested();
                budget.ChargeWork();
                if (value is not JsonObject item)
                {
                    throw FederationJson.Invalid("Form additionalResponses must be an array of objects.");
                }
                if (item.TryGetPropertyValue("contentType", out var contentType)) { ValidateMediaType(contentType); }
                if (item.TryGetPropertyValue("success", out var success) &&
                    (success is not JsonValue flag || !flag.TryGetValue<bool>(out _)))
                {
                    throw FederationJson.Invalid("An additional form response success value must be Boolean.");
                }
                if (item.TryGetPropertyValue("schema", out var reference))
                {
                    if (!TryText(reference, out var name) || root["schemaDefinitions"] is not JsonObject schemas ||
                        schemas[name] is not JsonObject)
                    {
                        throw FederationJson.Invalid("An additional form response schema must name an entry in schemaDefinitions.");
                    }
                    budget.ChargeWork(1L + name.Length);
                }
            }
        }

        void ValidateOperation(JsonNode? value, string? category)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!TryText(value, out var operation))
            {
                throw FederationJson.Invalid("A form op must be a string or a nonempty array of operation strings.");
            }
            budget.ChargeWork(1L + operation.Length);
            var allowed = category switch
            {
                "properties" => operation is "readproperty" or "writeproperty" or "observeproperty" or "unobserveproperty",
                "actions" => operation is "invokeaction" or "queryaction" or "cancelaction",
                "events" => operation is "subscribeevent" or "unsubscribeevent",
                _ => operation is "readallproperties" or "writeallproperties" or "readmultipleproperties" or
                    "writemultipleproperties" or "observeallproperties" or "unobserveallproperties" or "queryallactions" or
                    "subscribeallevents" or "unsubscribeallevents"
            };
            if (!allowed)
            {
                throw FederationJson.Invalid("A form op is not defined for its Thing or affordance owner.");
            }
        }

        void ValidateCredentialPlacement(JsonObject scheme, string kind)
        {
            ValidateSecurityText(scheme, kind, "name");
            if (scheme.TryGetPropertyValue("in", out var value))
            {
                if (!TryText(value, out var placement) ||
                    (placement is not ("header" or "query" or "body" or "cookie" or "auto") &&
                     !(kind == "apikey" && placement == "uri")))
                {
                    throw FederationJson.Invalid($"The {kind} security scheme has an invalid credential placement.");
                }
            }
            if (kind == "digest" && scheme.TryGetPropertyValue("qop", out var qop) &&
                (!TryText(qop, out var protection) || protection is not ("auth" or "auth-int")))
            {
                throw FederationJson.Invalid("The digest security scheme qop must be auth or auth-int.");
            }
            if (kind == "bearer")
            {
                ValidateSecurityText(scheme, kind, "alg");
                ValidateSecurityText(scheme, kind, "format");
                ValidateSecurityEndpoint(scheme, "bearer", "authorization");
            }
        }

        void ValidateSecurityText(JsonObject scheme, string kind, string member)
        {
            if (!scheme.TryGetPropertyValue(member, out var value)) { return; }
            if (value is not JsonValue json || !json.TryGetValue<string>(out var text) || text is null)
            {
                throw FederationJson.Invalid($"The {kind} security scheme {member} must be a string.");
            }
            budget.ChargeWork(1L + text.Length);
        }

        void ValidateOAuth2(JsonObject scheme)
        {
            ValidateScopes(scheme, "OAuth2 security scheme");
            if (!TryText(scheme["flow"], out var flow))
            {
                throw FederationJson.Invalid("An OAuth 2.0 security scheme requires a flow.");
            }
            budget.ChargeWork(1L + flow.Length);
            var authorization = scheme.ContainsKey("authorization");
            var token = scheme.ContainsKey("token");
            if (flow == "code" && (!authorization || !token))
            {
                throw FederationJson.Invalid("The OAuth 2.0 code flow requires authorization and token endpoints.");
            }
            if (flow == "client" && (authorization || !token))
            {
                throw FederationJson.Invalid("The OAuth 2.0 client flow requires a token endpoint and must omit authorization.");
            }
            foreach (var member in new[] { "authorization", "token", "refresh" })
            {
                ValidateSecurityEndpoint(scheme, "OAuth 2.0", member);
            }
        }

        void ValidateSecurityEndpoint(JsonObject scheme, string kind, string member)
        {
            if (scheme.TryGetPropertyValue(member, out var value))
            {
                if (!TryText(value, out var endpoint))
                {
                    throw FederationJson.Invalid($"The {kind} {member} endpoint must be a URI reference.");
                }
                budget.ChargeWork(1L + endpoint.Length);
                if (!UriSyntax.IsInternationalizedReference(endpoint, out _))
                {
                    throw FederationJson.Invalid($"The {kind} {member} endpoint must be a URI reference.");
                }
            }
        }

        void ValidateSecurity(JsonNode? value)
        {
            if (value is JsonArray { Count: > 0 } names)
            {
                foreach (var name in names) { _ = ReadSecurityName(name); }
            }
            else
            {
                _ = ReadSecurityName(value);
            }
        }

        string ReadSecurityName(JsonNode? value)
        {
            cancellationToken.ThrowIfCancellationRequested();
            budget.ChargeWork();
            if (!TryText(value, out var name) || !definitions.ContainsKey(name))
            {
                throw FederationJson.Invalid("Thing Description security must name a declared security definition.");
            }
            budget.ChargeWork(name.Length);
            return name;
        }

    }

    internal static void ValidateComboDependencies(Dictionary<string, List<string>> dependencies,
        FederationReadBudget budget, CancellationToken cancellationToken)
    {
        var parents = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var remaining = new Dictionary<string, int>(StringComparer.Ordinal);
        var depths = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var (parent, children) in dependencies)
        {
            cancellationToken.ThrowIfCancellationRequested();
            budget.ChargeWork();
            remaining.Add(parent, 0);
            depths.Add(parent, 2);
            foreach (var child in children)
            {
                cancellationToken.ThrowIfCancellationRequested();
                budget.ChargeWork();
                if (!dependencies.ContainsKey(child)) { continue; }
                remaining[parent]++;
                if (!parents.TryGetValue(child, out var list)) { parents.Add(child, list = []); }
                list.Add(parent);
            }
        }
        var pending = new Queue<string>(remaining.Where(pair => pair.Value == 0).Select(pair => pair.Key));
        var checkedCount = 0;
        while (pending.TryDequeue(out var name))
        {
            cancellationToken.ThrowIfCancellationRequested();
            budget.ChargeWork();
            var depth = depths[name];
            budget.CheckDepth(depth);
            checkedCount++;
            if (!parents.TryGetValue(name, out var list)) { continue; }
            foreach (var parent in list)
            {
                cancellationToken.ThrowIfCancellationRequested();
                budget.ChargeWork();
                depths[parent] = Math.Max(depths[parent], depth + 1);
                if (--remaining[parent] == 0) { pending.Enqueue(parent); }
            }
        }
        if (checkedCount != dependencies.Count)
        {
            throw FederationJson.Invalid("Combo security definitions contain a dependency cycle.");
        }
    }

    private static KeyValuePair<string, JsonNode?>[] DetachMembers(JsonObject source)
    {
        var members = source.ToArray();
        source.Clear();
        return members;
    }

    private static void AddMissing(JsonObject target, string name, JsonNode? value)
    {
        if (target.ContainsKey(name))
        {
            throw FederationJson.Invalid("Thing Description completion must not replace authored communication metadata.");
        }
        target.Add(name, value);
    }

    private static bool TryText(JsonNode? value, out string text)
    {
        if (value is JsonValue scalar && scalar.TryGetValue<string>(out var result) && !string.IsNullOrEmpty(result))
        {
            text = result;
            return true;
        }
        text = "";
        return false;
    }
}
