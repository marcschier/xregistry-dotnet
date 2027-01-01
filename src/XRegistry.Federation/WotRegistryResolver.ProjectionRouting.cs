// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Text;
using System.Text.Json;
using XRegistry.Models;

namespace XRegistry.Federation;

/// <summary>A named security scheme selected from the form owner's captured document.</summary>
public sealed record WotProjectionFormSecurityScheme(string Name, JsonElement Definition)
{
    /// <summary>Gets the captured authoring context of the scheme, even after name qualification.</summary>
    public WotProjectionRoutingOrigin? Origin { get; internal init; }

    /// <summary>Gets the original definition before any reference rewriting.</summary>
    public JsonElement AuthoredDefinition { get; internal init; }
    internal IReadOnlyDictionary<string, string>? EndpointTargets { get; init; }
    internal (string Term, IReadOnlyList<string> Names)? ComboDependencies { get; init; }
}

/// <summary>Qualified direct form references and their rewritten security definitions.</summary>
public sealed record WotProjectionQualifiedFormSecurity(IReadOnlyList<string> Security,
    IReadOnlyList<WotProjectionFormSecurityScheme> Definitions);

/// <summary>One authored form and the security scope assigned to its routing owner in the output.</summary>
public sealed record WotProjectionFormRequest(WotProjectionAffordanceSelection Selection, int FormIndex, string? SourceName);

/// <summary>An offline form target reference and the qualified security references it uses.</summary>
/// <param name="TargetReference">The absolute URI or unexpanded URI template text.</param>
/// <param name="Target">The absolute URI, or null when the target is an unexpanded template.</param>
/// <param name="Security">The qualified effective security scheme names.</param>
public sealed record WotProjectionFormRoute(string TargetReference, Uri? Target, IReadOnlyList<string> Security)
{
    /// <summary>Gets the copied form with its target and security updated, before final context relocation.</summary>
    public JsonElement Form { get; internal init; }
    /// <summary>Matches this resolved Form's exact absolute address against a caller-selected,
    /// materialized Endpoint Group. Templates do not match. This does not authorize a connection.</summary>
    public bool MatchesEndpoint(EndpointDefinition endpoint)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        if (Target is not { IsAbsoluteUri: true } || Target.OriginalString != TargetReference) { return false; }
        var addresses = endpoint.GetProtocolOption("endpoints");
        return addresses.ValueKind == JsonValueKind.Array && addresses.EnumerateArray().Any(address =>
            address.TryGetProperty("uri", out var uri) && uri.ValueKind == JsonValueKind.String &&
            uri.GetString() == TargetReference);
    }
    internal IReadOnlyList<WotProjectionUriVariable> UriVariables { get; init; } = [];
    internal IReadOnlySet<string>? SecurityVariables { get; init; }
}

/// <summary>Resolved form routes in request order and the shared qualified security definitions they require.</summary>
public sealed record WotProjectionFormRouting(IReadOnlyList<WotProjectionFormRoute> Routes,
    IReadOnlyList<WotProjectionFormSecurityScheme> SecurityDefinitions);

/// <summary>A named URI variable and its exact captured declaration location.</summary>
public sealed record WotProjectionUriVariable(string Name, JsonElement Definition, WotProjectionRoutingOrigin Origin)
{
    internal string ScopePointer { get; init; } = "";
    internal string MapMember { get; init; } = "";
}

/// <summary>A copied affordance with prepared forms and the security definitions those forms require.</summary>
public sealed record WotProjectionRoutedAffordance(RegistryJson Definition, WotProjectionFormRouting Routing)
{
    internal string? FormsMember { get; init; }
    internal JsonElement AuthoredForms { get; init; }
}

public static partial class WotRegistryResolver
{
    internal sealed record ProjectionResponseSchema(string ResponsePointer, string Member, string Name,
        string DefinitionPointer, JsonElement Definition);
    internal const string ProjectionSecurityIri = "https://www.w3.org/2019/wot/td#hasSecurityConfiguration";
    internal const string ProjectionFormIri = "https://www.w3.org/2019/wot/td#hasForm";
    internal const string ProjectionFormTargetIri = "https://www.w3.org/2019/wot/hypermedia#hasTarget";
    internal const string ProjectionResponseSchemaIri = "https://www.w3.org/2019/wot/hypermedia#hasAdditionalOutputSchema";
    internal const string ProjectionUriVariablesIri = "https://www.w3.org/2019/wot/td#hasUriTemplateSchema";

    /// <summary>Installs all prepared forms in a copied affordance when the forms and definition share an owner.</summary>
    /// <remarks>The returned security definitions must accompany the copy in the output document.
    /// This does not move forms from a different owner, apply selector annotations, or validate a TD/TM.</remarks>
    public static ValueTask<WotProjectionRoutedAffordance> PrepareProjectionAffordanceRoutingAsync(
        WotProjectionAffordanceSelection selection, string? sourceName, IReadOnlyDictionary<Uri, FederationDocument> capturedContexts,
        FederationReadBudget? budget = null, CancellationToken cancellationToken = default) =>
        PrepareProjectionAffordanceRoutingCoreAsync(selection, sourceName, capturedContexts, requireSameOwner: true,
            budget ?? new(), cancellationToken);

    internal static async ValueTask<WotProjectionRoutedAffordance> PrepareProjectionAffordanceRoutingCoreAsync(
        WotProjectionAffordanceSelection selection, string? sourceName, IReadOnlyDictionary<Uri, FederationDocument> capturedContexts,
        bool requireSameOwner, FederationReadBudget readBudget, CancellationToken cancellationToken)
    {
        var reader = CreateRoutingReader(selection, 0, capturedContexts, readBudget, cancellationToken);
        if (requireSameOwner && !ProjectionFormsShareDefinitionOwner(selection))
        {
            throw new FederationException(FederationErrorCode.UnsupportedOperation,
                "Forms that have a different routing owner require separate context relocation.");
        }
        if ((requireSameOwner && (sourceName is null) != (selection.Source is null)) || sourceName is { Length: 0 })
        {
            throw new ArgumentException("Supply a source alias for an imported affordance, or null for a local one.", nameof(sourceName));
        }

        var (definition, forms) = await reader.ReadFormsAsync().ConfigureAwait(false);
        var requests = new List<WotProjectionFormRequest>();
        var count = forms.Value.GetArrayLength();
        if (count == 0) { throw FederationJson.Invalid("The selected routing owner has no authored forms."); }
        readBudget.ChargeWork(count);
        for (var index = 0; index < count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            requests.Add(new(selection, index, sourceName));
        }
        var routing = await ResolveProjectionFormRoutingCoreAsync(requests, capturedContexts,
            readBudget, reader, cancellationToken).ConfigureAwait(false);
        try
        {
            var copy = RegistryJson.Create(writer =>
            {
                writer.WriteStartObject();
                foreach (var member in definition.EnumerateObject())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    readBudget.ChargeWork(1L + member.Name.Length);
                    if (member.Name != forms.Name)
                    {
                        FederationJson.CountWork(member.Value, readBudget, cancellationToken);
                        member.WriteTo(writer);
                        continue;
                    }
                    writer.WriteStartArray(member.Name);
                    foreach (var route in routing.Routes)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        FederationJson.CountWork(route.Form, readBudget, cancellationToken);
                        route.Form.WriteTo(writer);
                    }
                    writer.WriteEndArray();
                }
                writer.WriteEndObject();
            }, new RegistryJsonLimits { MaxBytes = readBudget.Limits.MaxResultBytes, MaxDepth = readBudget.Limits.MaxJsonDepth });
            return new(copy, routing) { FormsMember = forms.Name, AuthoredForms = forms.Value };
        }

        catch (RegistryException exception) when (exception.Diagnostic.Code.EndsWith("_limit", StringComparison.Ordinal))
        {
            throw new FederationException(FederationErrorCode.LimitExceeded,
                "The copied routed affordance exceeds its result budget.", innerException: exception);
        }
    }

    internal static bool ProjectionFormsShareDefinitionOwner(WotProjectionAffordanceSelection selection) =>
        selection.RoutingOrigin is { } origin && ReferenceEquals(origin.Owner, selection.Owner) &&
        origin.AuthoredPointer == selection.SourcePointer &&
        string.Equals(origin.DocumentUri.OriginalString, DefinitionUri(selection).OriginalString, StringComparison.Ordinal);

    internal static async ValueTask<string?> FindProjectionAuthoredFormsMemberAsync(WotProjectionAffordanceSelection selection,
        IReadOnlyDictionary<Uri, FederationDocument> capturedContexts, FederationReadBudget readBudget,
        CancellationToken cancellationToken)
    {
        var reader = CreateRoutingReader(selection, 0, capturedContexts, readBudget, cancellationToken);
        var (_, forms) = await reader.FindFormsAsync().ConfigureAwait(false);
        return forms?.Name;
    }

    internal static async ValueTask<IReadOnlyList<ProjectionResponseSchema>> ReadProjectionFormResponseSchemasAsync(
        WotProjectionAffordanceSelection selection, IReadOnlyDictionary<Uri, FederationDocument> capturedContexts,
        FederationReadBudget readBudget, CancellationToken cancellationToken)
    {
        const string responsesIri = "https://www.w3.org/2019/wot/hypermedia#additionalReturns";
        const string schemaMapIri = "https://www.w3.org/2019/wot/td#schemaDefinitions";
        var reader = CreateRoutingReader(selection, 0, capturedContexts, readBudget, cancellationToken);
        var (_, forms) = await reader.ReadFormsAsync().ConfigureAwait(false);
        var formArray = WotJsonLdBaseResolver.AppendPointer(reader.Origin.AuthoredPointer!, forms.Name,
            readBudget, cancellationToken);
        var schemas = new List<ProjectionResponseSchema>();
        long retainedBytes = 0;
        JsonProperty? definitions = null;
        for (var index = 0; index < forms.Value.GetArrayLength(); index++)
        {
            var formPointer = WotJsonLdBaseResolver.AppendPointer(formArray,
                index.ToString(CultureInfo.InvariantCulture), readBudget, cancellationToken);
            var responses = await reader.FindMemberAsync(forms.Value[index], formPointer, responsesIri).ConfigureAwait(false);
            if (responses is not { } additional) { continue; }
            if (additional.Value.ValueKind != JsonValueKind.Array)
            {
                throw FederationJson.Invalid("Additional responses must be an array.");
            }
            var responseArray = WotJsonLdBaseResolver.AppendPointer(formPointer, additional.Name, readBudget, cancellationToken);
            for (var responseIndex = 0; responseIndex < additional.Value.GetArrayLength(); responseIndex++)
            {
                var responsePointer = WotJsonLdBaseResolver.AppendPointer(responseArray,
                    responseIndex.ToString(CultureInfo.InvariantCulture), readBudget, cancellationToken);
                var reference = await reader.FindMemberAsync(additional.Value[responseIndex], responsePointer,
                    ProjectionResponseSchemaIri).ConfigureAwait(false);
                if (reference is not { } schema) { continue; }
                if (schema.Value.ValueKind != JsonValueKind.String || schema.Value.GetString() is not { Length: > 0 } name)
                {
                    throw FederationJson.Invalid("An additional response schema must name a definition.");
                }
                readBudget.ChargeWork(name.Length);
                definitions ??= await reader.FindMemberAsync(await reader.ReadRootAsync().ConfigureAwait(false), "",
                    schemaMapIri).ConfigureAwait(false);
                if (definitions is not { Value.ValueKind: JsonValueKind.Object } map ||
                    !map.Value.TryGetProperty(name, out var definition) || definition.ValueKind != JsonValueKind.Object)
                {
                    throw FederationJson.Invalid("The routing owner does not define the named response schema.");
                }
                var mapPointer = WotJsonLdBaseResolver.AppendPointer("", map.Name, readBudget, cancellationToken);
                var definitionPointer = WotJsonLdBaseResolver.AppendPointer(mapPointer, name, readBudget, cancellationToken);
                retainedBytes += (long)Encoding.UTF8.GetByteCount(responsePointer) + Encoding.UTF8.GetByteCount(schema.Name) +
                    Encoding.UTF8.GetByteCount(name) + Encoding.UTF8.GetByteCount(definitionPointer);
                readBudget.CheckResultBytes(retainedBytes);
                schemas.Add(new(responsePointer, schema.Name, name, definitionPointer, definition));
            }
        }
        return schemas;
    }

    /// <summary>Prepares form targets and shared security definitions for one projection output scope.</summary>
    /// <remarks>Each source alias, and the plan scope, must identify one captured routing owner. This does
    /// not assemble a final TD/TM, supply host-owned forms, or authorize any network access.</remarks>
    public static ValueTask<WotProjectionFormRouting> ResolveProjectionFormRoutingAsync(
        IReadOnlyList<WotProjectionFormRequest> forms, IReadOnlyDictionary<Uri, FederationDocument> capturedContexts,
        FederationReadBudget? budget = null, CancellationToken cancellationToken = default) =>
        ResolveProjectionFormRoutingCoreAsync(forms, capturedContexts, budget ?? new(), null, cancellationToken);

    private static async ValueTask<WotProjectionFormRouting> ResolveProjectionFormRoutingCoreAsync(
        IReadOnlyList<WotProjectionFormRequest> forms, IReadOnlyDictionary<Uri, FederationDocument> capturedContexts,
        FederationReadBudget readBudget, ProjectionRoutingReader? retainedReader, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(forms);
        ArgumentNullException.ThrowIfNull(capturedContexts);
        cancellationToken.ThrowIfCancellationRequested();
        var owners = new Dictionary<string, WotProjectionRoutingOrigin>(StringComparer.Ordinal);
        var routes = new List<WotProjectionFormRoute>();
        var definitions = new List<WotProjectionFormSecurityScheme>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        long resultBytes = 0;
        foreach (var request in forms)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ArgumentNullException.ThrowIfNull(request);
            var reader = retainedReader ?? CreateRoutingReader(request.Selection, request.FormIndex, capturedContexts, readBudget,
                cancellationToken);
            var owner = reader.Origin;
            if (request.SourceName is { Length: 0 })
            {
                throw new ArgumentException("A source name cannot be empty.", nameof(forms));
            }
            var scope = request.SourceName ?? "";
            readBudget.ChargeWork(1L + scope.Length + owner.DocumentUri.OriginalString.Length);
            if (!owners.TryAdd(scope, owner))
            {
                var existing = owners[scope];
                readBudget.ChargeWork(existing.DocumentUri.OriginalString.Length);
                if (!ReferenceEquals(existing.Owner, owner.Owner) ||
                    !string.Equals(existing.DocumentUri.OriginalString, owner.DocumentUri.OriginalString, StringComparison.Ordinal))
                {
                    throw FederationJson.Invalid("One projection security scope cannot refer to different captured routing owners.");
                }
            }

            var (_, form, formPointer) = await reader.ReadFormAsync(request.FormIndex).ConfigureAwait(false);
            var (reference, hrefMember) = await ReadProjectionFormTargetAsync(reader, form, formPointer).ConfigureAwait(false);
            var root = await reader.ReadRootAsync().ConfigureAwait(false);
            var baseUri = await reader.ReadEffectiveBaseAsync(root).ConfigureAwait(false);
            var target = reference.Contains('{') ? null : reader.ResolveReference(reference, baseUri);
            var targetReference = target?.OriginalString ?? ResolveFormTemplate(reference, path => reader.ResolveReference(path, baseUri),
                readBudget, cancellationToken);
            var security = await QualifyProjectionFormSecurityCoreAsync(reader, request.FormIndex, request.SourceName,
                readBudget, cancellationToken).ConfigureAwait(false);
            var securityVariables = new HashSet<string>(StringComparer.Ordinal);
            foreach (var scheme in security.Definitions)
            {
                const string vocabulary = "https://www.w3.org/2019/wot/security#";
                var pointer = scheme.Origin!.AuthoredPointer!;
                var placement = await reader.FindMemberAsync(scheme.AuthoredDefinition, pointer, vocabulary + "in").ConfigureAwait(false);
                if (placement is not { Value.ValueKind: JsonValueKind.String } member || member.Value.GetString() != "uri")
                {
                    continue;
                }
                var name = await reader.FindMemberAsync(scheme.AuthoredDefinition, pointer, vocabulary + "name").ConfigureAwait(false);
                if (name is not { Value.ValueKind: JsonValueKind.String } named || named.Value.GetString() is not { Length: > 0 } variable)
                {
                    throw FederationJson.Invalid("A URI security scheme must name its form template variable.");
                }
                readBudget.ChargeWork(1L + variable.Length);
                securityVariables.Add(variable);
            }
            var variables = target is null || securityVariables.Count != 0
                ? await ReadProjectionFormUriVariablesCoreAsync(reader, request.FormIndex,
                    securityVariables, readBudget, cancellationToken).ConfigureAwait(false)
                : [];
            var authoredSecurity = await reader.FindMemberAsync(form, formPointer, ProjectionSecurityIri).ConfigureAwait(false);
            var securityMember = authoredSecurity?.Name ?? ProjectionSecurityIri;
            if (authoredSecurity is null && form.TryGetProperty(securityMember, out _))
            {
                throw FederationJson.Invalid("The form redefines the security term needed for the relocated reference.");
            }
            var prepared = PrepareForm(form, hrefMember, targetReference, securityMember, security.Security);
            AddBytes(Encoding.UTF8.GetByteCount(targetReference));
            AddBytes(Encoding.UTF8.GetByteCount(prepared.GetRawText()));
            foreach (var name in security.Security)
            {
                cancellationToken.ThrowIfCancellationRequested();
                readBudget.ChargeWork(1L + name.Length);
                AddBytes(name.Length);
            }
            foreach (var definition in security.Definitions)
            {
                cancellationToken.ThrowIfCancellationRequested();
                readBudget.ChargeWork(1L + definition.Name.Length);
                if (!names.Add(definition.Name)) { continue; }
                AddBytes((long)definition.Name.Length + Encoding.UTF8.GetByteCount(definition.Definition.GetRawText()));
                definitions.Add(definition);
            }
            routes.Add(new(targetReference, target, security.Security)
            {
                Form = prepared,
                UriVariables = variables,
                SecurityVariables = securityVariables.Count == 0 ? null : securityVariables
            });
        }
        return new(routes.AsReadOnly(), definitions.AsReadOnly());

        void AddBytes(long size)
        {
            resultBytes += size;
            readBudget.CheckResultBytes(resultBytes);
        }

        JsonElement PrepareForm(JsonElement form, string hrefMember, string targetReference, string securityMember,
            IReadOnlyList<string> security)
        {
            try
            {
                return RegistryJson.Create(writer =>
                {
                    writer.WriteStartObject();
                    foreach (var property in form.EnumerateObject())
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        readBudget.ChargeWork(1L + property.Name.Length);
                        if (property.Name == hrefMember) { writer.WriteString(hrefMember, targetReference); }
                        else if (property.Name != securityMember)
                        {
                            FederationJson.CountWork(property.Value, readBudget, cancellationToken);
                            property.WriteTo(writer);
                        }
                    }
                    writer.WriteStartArray(securityMember);
                    foreach (var name in security)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        readBudget.ChargeWork(1L + name.Length);
                        writer.WriteStringValue(name);
                    }
                    writer.WriteEndArray();
                    writer.WriteEndObject();
                }, new RegistryJsonLimits
                {
                    MaxBytes = readBudget.Limits.MaxResultBytes,
                    MaxDepth = readBudget.Limits.MaxJsonDepth
                }).RootElement;
            }
            catch (RegistryException exception) when (exception.Diagnostic.Code.EndsWith("_limit", StringComparison.Ordinal))
            {
                throw new FederationException(FederationErrorCode.LimitExceeded,
                    "The prepared form exceeds the result budget.", innerException: exception);
            }
        }
    }

    /// <summary>Resolves one authored form's target against the base of the captured routing owner.</summary>
    /// <remarks>Does not expand URI templates, fetch the target, or establish that the form is executable.</remarks>
    public static async ValueTask<Uri> ResolveProjectionFormTargetAsync(WotProjectionAffordanceSelection selection,
        int formIndex, IReadOnlyDictionary<Uri, FederationDocument> capturedContexts,
        FederationReadBudget? budget = null, CancellationToken cancellationToken = default)
    {
        var readBudget = budget ?? new();
        var reader = CreateRoutingReader(selection, formIndex, capturedContexts, readBudget, cancellationToken);
        var (_, form, formPointer) = await reader.ReadFormAsync(formIndex).ConfigureAwait(false);
        return (await ResolveProjectionFormTargetCoreAsync(reader, form, formPointer).ConfigureAwait(false)).Target;
    }

    /// <summary>Resolves a form target template with a fixed path prefix against its captured routing base.</summary>
    /// <remarks>Preserves RFC 6570 expressions without expanding them or fetching the target.
    /// Does not check variable declarations or install the template in a routed envelope.</remarks>
    public static async ValueTask<string> ResolveProjectionFormTargetTemplateAsync(WotProjectionAffordanceSelection selection,
        int formIndex, IReadOnlyDictionary<Uri, FederationDocument> capturedContexts,
        FederationReadBudget? budget = null, CancellationToken cancellationToken = default)
    {
        var readBudget = budget ?? new();
        var reader = CreateRoutingReader(selection, formIndex, capturedContexts, readBudget, cancellationToken);
        var (_, form, pointer) = await reader.ReadFormAsync(formIndex).ConfigureAwait(false);
        var (template, _) = await ReadProjectionFormTargetAsync(reader, form, pointer).ConfigureAwait(false);
        var root = await reader.ReadRootAsync().ConfigureAwait(false);
        var baseUri = await reader.ReadEffectiveBaseAsync(root).ConfigureAwait(false);
        return ResolveFormTemplate(template, path => reader.ResolveReference(path, baseUri), readBudget, cancellationToken);
    }

    private static string ResolveFormTemplate(string template, Func<string, Uri> resolveReference,
        FederationReadBudget readBudget, CancellationToken cancellationToken)
    {
        readBudget.ChargeWork(1L + template.Length);
        var first = template.IndexOf('{');
        if (first < 0 || !UriSyntax.IsTemplate(template))
        {
            throw FederationJson.Invalid("The form target is not a URI template.");
        }
        var literal = template[..first];
        var delimiter = literal.AsSpan().IndexOfAny('?', '#');
        var path = delimiter < 0 ? literal : literal[..delimiter];
        for (var start = first; start >= 0; start = template.IndexOf('{', start + 1))
        {
            cancellationToken.ThrowIfCancellationRequested();
            readBudget.ChargeWork();
            if ("+=,!@|".Contains(template[start + 1], StringComparison.Ordinal))
            {
                throw new FederationException(FederationErrorCode.UnsupportedOperation,
                    "The form template expression can change its fixed URI structure.");
            }
        }

        var firstOperator = template[first + 1];
        if (delimiter >= 0 || firstOperator is '?' or '#')
        {
            if (delimiter < 0)
            {
                var next = template.IndexOf('}', first + 1) + 1;
                var hasOnlyOptionalFragment = firstOperator == '?' &&
                    template.AsSpan(next).StartsWith("{#", StringComparison.Ordinal) &&
                    template.IndexOf('}', next + 2) == template.Length - 1;
                if (next != template.Length && !hasOnlyOptionalFragment)
                {
                    throw new FederationException(FederationErrorCode.UnsupportedOperation,
                        "A template suffix after an optional query or fragment can change the URI path.");
                }
            }
            var query = (delimiter >= 0 ? literal[delimiter] : firstOperator) == '?';
            var fixedTarget = resolveReference(path);
            if (query && delimiter < 0 && fixedTarget.Query.Length != 0)
            {
                throw new FederationException(FederationErrorCode.UnsupportedOperation,
                    "An optional template query cannot replace a query inherited from the routing base.");
            }
            var prefixText = query
                ? DocumentUriReference.Serialize(resolveReference(path + "?")).TrimEnd('?')
                : DocumentUriReference.Serialize(FederationJson.WithoutFragment(fixedTarget));
            return Finish(prefixText, template[(delimiter >= 0 ? delimiter : first)..]);
        }
        var lastSlash = path.LastIndexOf('/');
        var authority = path.IndexOf("://", StringComparison.Ordinal);
        var networkPath = path.StartsWith("//", StringComparison.Ordinal);
        var bareAuthority = authority >= 0 && lastSlash <= authority + 2 || networkPath && lastSlash < 2;
        if (bareAuthority && firstOperator == '/' && template.IndexOf('}', first + 1) == template.Length - 1)
        {
            var resolved = resolveReference(path);
            var fixedAuthority = DocumentUriReference.Serialize(resolved);
            if (resolved.Host.Length != 0 && resolved.AbsolutePath is "" or "/")
            {
                // The path expression supplies its own slash when a variable is defined.
                return Finish(fixedAuthority.TrimEnd('/'), template[first..]);
            }
        }
        if (path.Length == 0 || bareAuthority ||
            authority < 0 && !path.StartsWith("//", StringComparison.Ordinal) && path.Contains(':'))
        {
            throw new FederationException(FederationErrorCode.UnsupportedOperation,
                "Resolving a form template requires a fixed path and authority.");
        }

        // Resolve only the fixed path directory. The suffix is URI-template text, not an escaped URI.
        var prefix = lastSlash < 0 ? "." : template[..(lastSlash + 1)];
        var suffix = template[(lastSlash + 1)..];
        if (suffix.Contains('\\') || HasLiteralDotSegment(suffix))
        {
            throw new FederationException(FederationErrorCode.UnsupportedOperation,
                "Resolving a form template with a dot segment in its templated path is not supported.");
        }
        var directory = resolveReference(prefix).OriginalString;
        if (!directory.EndsWith('/'))
        {
            throw new FederationException(FederationErrorCode.UnsupportedOperation,
                "The captured form template base does not resolve to a hierarchical directory.");
        }
        return Finish(directory, suffix);

        bool HasLiteralDotSegment(string text)
        {
            var segmentStart = 0;
            for (var index = 0; index <= text.Length; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                readBudget.ChargeWork();
                if (index < text.Length && text[index] == '{')
                {
                    index = text.IndexOf('}', index + 1);
                    continue;
                }
                if (index != text.Length && text[index] is not ('/' or '?' or '#')) { continue; }
                var segment = text.AsSpan(segmentStart, index - segmentStart);
                if (segment is "." or ".." || segment.Equals("%2e", StringComparison.OrdinalIgnoreCase) ||
                    segment.Equals(".%2e", StringComparison.OrdinalIgnoreCase) ||
                    segment.Equals("%2e.", StringComparison.OrdinalIgnoreCase) ||
                    segment.Equals("%2e%2e", StringComparison.OrdinalIgnoreCase)) { return true; }
                if (index < text.Length && text[index] is '?' or '#') { break; }
                segmentStart = index + 1;
            }
            return false;
        }

        string Finish(string prefixText, string suffixText)
        {
            readBudget.ChargeWork(1L + prefixText.Length + suffixText.Length);
            var result = prefixText + suffixText;
            readBudget.CheckResultBytes(Encoding.UTF8.GetByteCount(result));
            return result;
        }
    }

    /// <summary>Reads a captured form template's data variable declarations in first-use order.</summary>
    /// <remarks>Uses affordance declarations before Thing-level declarations from the same routing owner.
    /// Rejects object and array declarations. Does not fully validate DataSchemas, resolve security-supplied
    /// variables, or install declarations in an envelope.</remarks>
    public static async ValueTask<IReadOnlyList<WotProjectionUriVariable>> ReadProjectionFormUriVariablesAsync(
        WotProjectionAffordanceSelection selection, int formIndex, IReadOnlyDictionary<Uri, FederationDocument> capturedContexts,
        FederationReadBudget? budget = null, CancellationToken cancellationToken = default)
    {
        var readBudget = budget ?? new();
        return await ReadProjectionFormUriVariablesCoreAsync(
            CreateRoutingReader(selection, formIndex, capturedContexts, readBudget, cancellationToken), formIndex,
            null, readBudget, cancellationToken).ConfigureAwait(false);
    }

    private static async ValueTask<IReadOnlyList<WotProjectionUriVariable>> ReadProjectionFormUriVariablesCoreAsync(
        ProjectionRoutingReader reader, int formIndex, HashSet<string>? securityVariables,
        FederationReadBudget readBudget, CancellationToken cancellationToken)
    {
        var (authored, form, pointer) = await reader.ReadFormAsync(formIndex).ConfigureAwait(false);
        var (template, _) = await ReadProjectionFormTargetAsync(reader, form, pointer).ConfigureAwait(false);
        readBudget.ChargeWork(1L + template.Length);
        if (!template.Contains('{'))
        {
            if (securityVariables is { Count: > 0 })
            {
                throw FederationJson.Invalid("A form target must include the variables named by its URI security schemes.");
            }
            FederationJson.UriReference(template);
            return [];
        }
        if (!UriSyntax.IsTemplate(template))
        {
            throw FederationJson.Invalid("The form target is not a URI template.");
        }

        var ownerPointer = reader.Origin.AuthoredPointer!;
        var local = ownerPointer.Length == 0 ? null :
            await ReadMapAsync(authored, ownerPointer).ConfigureAwait(false);
        var root = await reader.ReadRootAsync().ConfigureAwait(false);
        var shared = await ReadMapAsync(root, "").ConfigureAwait(false);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<WotProjectionUriVariable>();
        long resultBytes = 0;
        foreach (var name in EnumerateValidatedTemplateVariables(template, readBudget, cancellationToken))
        {
            if (!seen.Add(name)) { continue; }
            if (securityVariables?.Contains(name) == true)
            {
                if (local is { } localSecurity && localSecurity.Map.TryGetProperty(name, out _) ||
                    shared is { } sharedSecurity && sharedSecurity.Map.TryGetProperty(name, out _))
                {
                    throw FederationJson.Invalid("A form URI variable cannot be declared for both data and security.");
                }
                continue;
            }
            var declaringMap = local;
            if (declaringMap is not { } localMap || !localMap.Map.TryGetProperty(name, out var declaration))
            {
                declaringMap = shared;
                if (declaringMap is not { } sharedMap || !sharedMap.Map.TryGetProperty(name, out declaration))
                {
                    throw FederationJson.Invalid("The routing owner does not declare a required form URI variable.");
                }
            }
            if (declaration.ValueKind != JsonValueKind.Object)
            {
                throw FederationJson.Invalid("A required form URI variable must have a DataSchema object.");
            }
            var definitionPointer = WotJsonLdBaseResolver.AppendPointer(declaringMap.Value.Pointer, name,
                readBudget, cancellationToken);
            FederationJson.CountWork(declaration, readBudget, cancellationToken);
            await CheckScalarProjectionSchemaAsync(reader, declaration, definitionPointer, 0,
                readBudget, cancellationToken).ConfigureAwait(false);
            resultBytes += (long)Encoding.UTF8.GetByteCount(name) + Encoding.UTF8.GetByteCount(definitionPointer) +
                Encoding.UTF8.GetByteCount(declaration.GetRawText());
            readBudget.CheckResultBytes(resultBytes);
            result.Add(new(name, declaration, new(reader.Origin.Owner, reader.Origin.DocumentUri, definitionPointer))
            {
                ScopePointer = declaringMap.Value.ScopePointer,
                MapMember = declaringMap.Value.Member
            });
        }
        if (securityVariables is not null && !securityVariables.IsSubsetOf(seen))
        {
            throw FederationJson.Invalid("A form target must include the variables named by its URI security schemes.");
        }
        return result.AsReadOnly();

        async ValueTask<(JsonElement Map, string Pointer, string ScopePointer, string Member)?> ReadMapAsync(
            JsonElement document, string location)
        {
            var member = await reader.FindMemberAsync(document, location, ProjectionUriVariablesIri).ConfigureAwait(false);
            if (member is not { } map) { return null; }
            if (map.Value.ValueKind != JsonValueKind.Object)
            {
                throw FederationJson.Invalid("URI variable declarations must be a map.");
            }
            return (map.Value, WotJsonLdBaseResolver.AppendPointer(location, map.Name, readBudget, cancellationToken), location,
                map.Name);
        }
    }

    internal static IEnumerable<string> EnumerateValidatedTemplateVariables(string template, FederationReadBudget budget,
        CancellationToken cancellationToken)
    {
        for (var start = template.IndexOf('{'); start >= 0;)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var end = template.IndexOf('}', start + 1);
            var first = start + 1;
            if ("+#./;?&=,!@|".Contains(template[first], StringComparison.Ordinal)) { first++; }
            foreach (var variable in template[first..end].Split(','))
            {
                cancellationToken.ThrowIfCancellationRequested();
                budget.ChargeWork(1L + variable.Length);
                var modifier = variable.AsSpan().IndexOfAny(':', '*');
                yield return modifier < 0 ? variable : variable[..modifier];
            }
            start = template.IndexOf('{', end + 1);
        }
    }

    internal const string ProjectionSchemaVocabulary = "https://www.w3.org/2019/wot/json-schema#";
    internal const string ProjectionSchemaOneOf = ProjectionSchemaVocabulary + "oneOf";

    internal static bool HasCompoundProjectionSchemaType(IReadOnlySet<string> types) =>
        types.Contains(ProjectionSchemaVocabulary + "ObjectSchema") || types.Contains(ProjectionSchemaVocabulary + "ArraySchema");

    internal static void CheckProjectionScalarType(JsonElement declaration)
    {
        if (!declaration.TryGetProperty("type", out var type)) { return; }
        if (type.ValueKind != JsonValueKind.String)
        {
            throw FederationJson.Invalid("A form URI variable DataSchema type must be a string.");
        }
        switch (type.GetString())
        {
            case "array" or "object":
                throw FederationJson.Invalid("A form URI variable cannot use an object or array DataSchema.");
            case "boolean" or "integer" or "null" or "number" or "string":
                return;
            default:
                throw FederationJson.Invalid("A form URI variable has an unknown DataSchema type.");
        }
    }

    internal static ValueTask CheckProjectionSchemaAlternativesAsync(WotCapturedDependencyNode owner, string location,
        JsonProperty oneOf, int depth, Func<string, int, ValueTask<bool>> checkReference,
        IReadOnlyDictionary<Uri, FederationDocument> contexts, FederationReadBudget budget,
        CancellationToken token) =>
        CheckProjectionSchemaAlternativesCoreAsync(new(new(owner.Document, owner.DocumentUri, location), contexts, budget, token),
            location, oneOf, depth, budget, token, checkReference);

    internal static ValueTask CheckProjectionSchemaAsync(WotCapturedDependencyNode owner, JsonElement schema, string location,
        Func<string, int, ValueTask<bool>> checkReference, IReadOnlyDictionary<Uri, FederationDocument> contexts,
        FederationReadBudget budget, CancellationToken token) =>
        CheckScalarProjectionSchemaAsync(new(new(owner.Document, owner.DocumentUri, location), contexts, budget, token),
            schema, location, 0, budget, token, checkReference);

    private static async ValueTask CheckScalarProjectionSchemaAsync(ProjectionRoutingReader reader, JsonElement declaration,
        string location, int depth, FederationReadBudget budget,
        CancellationToken token, Func<string, int, ValueTask<bool>>? checkReference = null)
    {
        token.ThrowIfCancellationRequested();
        budget.CheckDepth(depth);
        budget.ChargeWork(1L + location.Length);
        if (checkReference is not null && await checkReference(location, depth).ConfigureAwait(false)) { return; }
        CheckProjectionScalarType(declaration);
        var types = await reader.ReadTypesAsync(location).ConfigureAwait(false);
        if (HasCompoundProjectionSchemaType(types))
        {
            throw FederationJson.Invalid("A form URI variable cannot use an object or array DataSchema.");
        }
        var alternatives = await reader.FindMemberAsync(declaration, location, ProjectionSchemaOneOf).ConfigureAwait(false);
        if (alternatives is { } oneOf)
        {
            await CheckProjectionSchemaAlternativesCoreAsync(reader, location, oneOf, depth, budget, token, checkReference)
                .ConfigureAwait(false);
        }
    }

    private static async ValueTask CheckProjectionSchemaAlternativesCoreAsync(ProjectionRoutingReader reader, string location,
        JsonProperty oneOf, int depth, FederationReadBudget budget,
        CancellationToken token, Func<string, int, ValueTask<bool>>? checkReference = null)
    {
        if (oneOf.Value.ValueKind != JsonValueKind.Array || oneOf.Value.GetArrayLength() == 0)
        {
            throw FederationJson.Invalid("URI variable schema alternatives must be a nonempty array.");
        }
        var array = reader.PointerMember(location, oneOf.Name);
        var index = 0;
        foreach (var alternative in oneOf.Value.EnumerateArray())
        {
            token.ThrowIfCancellationRequested();
            if (alternative.ValueKind != JsonValueKind.Object)
            {
                throw FederationJson.Invalid("A URI variable schema alternative must be a DataSchema object.");
            }
            var pointer = reader.PointerMember(array, index.ToString(CultureInfo.InvariantCulture));
            await CheckScalarProjectionSchemaAsync(reader, alternative, pointer, depth + 1, budget, token, checkReference)
                .ConfigureAwait(false);
            index++;
        }
    }

    private static async ValueTask<(Uri Target, string HrefMember)> ResolveProjectionFormTargetCoreAsync(
        ProjectionRoutingReader reader, JsonElement form, string formPointer)
    {
        var (reference, member) = await ReadProjectionFormTargetAsync(reader, form, formPointer).ConfigureAwait(false);
        var root = await reader.ReadRootAsync().ConfigureAwait(false);
        return (reader.ResolveReference(reference, await reader.ReadEffectiveBaseAsync(root).ConfigureAwait(false)), member);
    }

    private static async ValueTask<(string Reference, string Member)> ReadProjectionFormTargetAsync(
        ProjectionRoutingReader reader, JsonElement form, string formPointer)
    {
        var href = await reader.FindMemberAsync(form, formPointer, ProjectionFormTargetIri).ConfigureAwait(false);
        if (href is not { } target || target.Value.ValueKind != JsonValueKind.String ||
            target.Value.GetString() is not { Length: > 0 } reference)
        {
            throw FederationJson.Invalid("A selected form requires one nonempty target URI-reference.");
        }

        return (reference, target.Name);
    }

    /// <summary>Reads the security schemes named directly by an authored form's effective security declaration.</summary>
    /// <remarks>Uses only the captured routing owner. This does not resolve dependencies within a scheme or validate executable security.</remarks>
    public static ValueTask<IReadOnlyList<WotProjectionFormSecurityScheme>> ReadProjectionFormSecurityAsync(
        WotProjectionAffordanceSelection selection, int formIndex, IReadOnlyDictionary<Uri, FederationDocument> capturedContexts,
        FederationReadBudget? budget = null, CancellationToken cancellationToken = default) =>
        ReadProjectionFormSecuritySchemesAsync(selection, formIndex, capturedContexts, false, budget ?? new(), cancellationToken);

    /// <summary>Reads the form's named security schemes and their transitive WoT combo dependencies.</summary>
    /// <remarks>Returns the directly selected schemes first. Does not qualify scheme names, follow token endpoint
    /// URIs, or validate that the schemes are executable.</remarks>
    public static ValueTask<IReadOnlyList<WotProjectionFormSecurityScheme>> ReadProjectionFormSecurityClosureAsync(
        WotProjectionAffordanceSelection selection, int formIndex, IReadOnlyDictionary<Uri, FederationDocument> capturedContexts,
        FederationReadBudget? budget = null, CancellationToken cancellationToken = default) =>
        ReadProjectionFormSecuritySchemesAsync(selection, formIndex, capturedContexts, true, budget ?? new(), cancellationToken);

    private static async ValueTask<IReadOnlyList<WotProjectionFormSecurityScheme>> ReadProjectionFormSecuritySchemesAsync(
        WotProjectionAffordanceSelection selection, int formIndex, IReadOnlyDictionary<Uri, FederationDocument> capturedContexts,
        bool includeComboDependencies, FederationReadBudget budget, CancellationToken token) =>
        (await ReadProjectionFormSecurityCoreAsync(CreateRoutingReader(selection, formIndex, capturedContexts, budget, token),
            formIndex, includeComboDependencies, budget, token).ConfigureAwait(false)).Schemes;

    /// <summary>Qualifies and rewrites a captured form's direct security and combo references.</summary>
    /// <param name="selection">A captured projection selection retaining the routing owner.</param>
    /// <param name="formIndex">The zero-based authored form index.</param>
    /// <param name="sourceName">The routing owner's source name in the output scope, or null for plan-owned security.</param>
    /// <param name="capturedContexts">The caller's captured JSON-LD contexts.</param>
    /// <param name="budget">The shared read and result budget.</param>
    /// <param name="cancellationToken">The token used to cancel resolution.</param>
    /// <remarks>Rewrites WoT combo names and resolves standard security endpoint URIs without fetching them.</remarks>
    public static async ValueTask<WotProjectionQualifiedFormSecurity> QualifyProjectionFormSecurityAsync(
        WotProjectionAffordanceSelection selection, int formIndex, string? sourceName,
        IReadOnlyDictionary<Uri, FederationDocument> capturedContexts, FederationReadBudget? budget = null,
        CancellationToken cancellationToken = default)
    {
        if (sourceName is { Length: 0 }) { throw new ArgumentException("A source name cannot be empty.", nameof(sourceName)); }
        var readBudget = budget ?? new();
        var reader = CreateRoutingReader(selection, formIndex, capturedContexts, readBudget, cancellationToken);
        return await QualifyProjectionFormSecurityCoreAsync(reader, formIndex, sourceName, readBudget, cancellationToken)
            .ConfigureAwait(false);
    }

    private static async ValueTask<WotProjectionQualifiedFormSecurity> QualifyProjectionFormSecurityCoreAsync(
        ProjectionRoutingReader reader, int formIndex, string? sourceName, FederationReadBudget readBudget,
        CancellationToken cancellationToken)
    {
        var closure = await ReadProjectionFormSecurityCoreAsync(reader, formIndex, true, readBudget,
            cancellationToken).ConfigureAwait(false);
        Uri? effectiveBase = null;
        var prefix = sourceName is null ? "q:p:" : "q:s:" + EncodeName(sourceName) + ":";
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        long resultBytes = 0;
        foreach (var scheme in closure.Schemes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var qualified = prefix + EncodeName(scheme.Name);
            resultBytes += qualified.Length;
            readBudget.CheckResultBytes(resultBytes);
            names.Add(scheme.Name, qualified);
        }
        var direct = new List<string>(closure.DirectCount);
        var rewritten = new List<WotProjectionFormSecurityScheme>(closure.Schemes.Count);
        foreach (var scheme in closure.Schemes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            readBudget.ChargeWork(1L + scheme.Name.Length);
            var qualified = names[scheme.Name];
            if (direct.Count < closure.DirectCount)
            {
                resultBytes += qualified.Length;
                readBudget.CheckResultBytes(resultBytes);
                direct.Add(qualified);
            }
            var definition = scheme.Definition;
            var endpoints = new Dictionary<string, string>(StringComparer.Ordinal);
            var endpointTerms = new Dictionary<string, string>(StringComparer.Ordinal);
            var pointer = reader.PointerMember(closure.DefinitionsPointer, scheme.Name);
            foreach (var property in definition.EnumerateObject())
            {
                cancellationToken.ThrowIfCancellationRequested();
                readBudget.ChargeWork(1L + property.Name.Length);
                if (property.Name.StartsWith('@')) { continue; }
                var term = await reader.ExpandMemberAsync(pointer, property.Name).ConfigureAwait(false);
                if (term is not ("https://www.w3.org/2019/wot/security#authorization" or
                    "https://www.w3.org/2019/wot/security#token" or "https://www.w3.org/2019/wot/security#refresh" or
                    "https://www.w3.org/2019/wot/security#proxy")) { continue; }
                if (endpointTerms.ContainsKey(term) || property.Value.ValueKind != JsonValueKind.String ||
                    property.Value.GetString() is not { Length: > 0 } endpoint)
                {
                    throw FederationJson.Invalid("A WoT security endpoint requires one nonempty URI-reference per term.");
                }
                effectiveBase ??= await reader.ReadEffectiveBaseAsync(closure.Root).ConfigureAwait(false);
                var absolute = reader.ResolveReference(endpoint, effectiveBase).OriginalString;
                endpoints.Add(property.Name, absolute);
                endpointTerms.Add(term, absolute);
            }
            var hasCombo = closure.ComboMembers.TryGetValue(scheme.Name, out var combo);
            string? memberName = hasCombo ? combo.Member : null;
            var qualifiedDependencies = new List<string>();
            if (memberName is not null)
            {
                foreach (var value in definition.GetProperty(memberName).EnumerateArray())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var name = names[value.GetString()!];
                    readBudget.ChargeWork(1L + name.Length);
                    qualifiedDependencies.Add(name);
                }
            }
            if (memberName is not null || endpoints.Count != 0)
            {
                try
                {
                    definition = RegistryJson.Create(writer =>
                    {
                        writer.WriteStartObject();
                        foreach (var property in scheme.Definition.EnumerateObject())
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            readBudget.ChargeWork(1L + property.Name.Length);
                            if (endpoints.TryGetValue(property.Name, out var endpoint))
                            {
                                writer.WriteString(property.Name, endpoint);
                                continue;
                            }
                            if (property.Name != memberName)
                            {
                                FederationJson.CountWork(property.Value, readBudget, cancellationToken);
                                property.WriteTo(writer);
                                continue;
                            }
                            writer.WriteStartArray(property.Name);
                            foreach (var name in qualifiedDependencies)
                            {
                                cancellationToken.ThrowIfCancellationRequested();
                                readBudget.ChargeWork(1L + name.Length);
                                writer.WriteStringValue(name);
                            }
                            writer.WriteEndArray();
                        }
                        writer.WriteEndObject();
                    }, new RegistryJsonLimits
                    {
                        MaxBytes = readBudget.Limits.MaxResultBytes,
                        MaxDepth = readBudget.Limits.MaxJsonDepth
                    }).RootElement;
                }
                catch (RegistryException exception) when (exception.Diagnostic.Code.EndsWith("_limit", StringComparison.Ordinal))
                {
                    throw new FederationException(FederationErrorCode.LimitExceeded,
                        "Qualified security definitions exceed the result budget.", innerException: exception);
                }
            }
            resultBytes += Encoding.UTF8.GetByteCount(definition.GetRawText());
            readBudget.CheckResultBytes(resultBytes);
            rewritten.Add(scheme with
            {
                Name = qualified,
                Definition = definition,
                EndpointTargets = endpointTerms.Count == 0 ? null : endpointTerms,
                ComboDependencies = hasCombo ? (combo.Term, qualifiedDependencies) : null
            });
        }
        return new(direct.AsReadOnly(), rewritten.AsReadOnly());

        string EncodeName(string value)
        {
            readBudget.ChargeWork(1L + 9L * value.Length);
            try
            {
                _ = new UTF8Encoding(false, true).GetByteCount(value);
                var encoded = Uri.EscapeDataString(value);
                readBudget.CheckResultBytes(encoded.Length);
                return encoded;
            }
            catch (EncoderFallbackException exception)
            {
                throw new FederationException(FederationErrorCode.InvalidPackage,
                    "A projected security name contains invalid Unicode.", innerException: exception);
            }
        }
    }

    private sealed record ProjectionSecurityClosure(IReadOnlyList<WotProjectionFormSecurityScheme> Schemes,
        int DirectCount, Dictionary<string, (string Member, string Term)> ComboMembers, JsonElement Root, string DefinitionsPointer);

    private static async ValueTask<ProjectionSecurityClosure> ReadProjectionFormSecurityCoreAsync(
        ProjectionRoutingReader reader, int formIndex, bool includeComboDependencies, FederationReadBudget readBudget,
        CancellationToken cancellationToken)
    {
        var (authored, form, formPointer) = await reader.ReadFormAsync(formIndex).ConfigureAwait(false);
        var root = await reader.ReadRootAsync().ConfigureAwait(false);
        var declaration = await reader.FindMemberAsync(form, formPointer, ProjectionSecurityIri).ConfigureAwait(false);
        declaration ??= reader.Origin.IsSelector
            ? await reader.FindMemberAsync(authored, reader.Origin.AuthoredPointer!, ProjectionSecurityIri).ConfigureAwait(false)
            : await reader.FindMemberAsync(root, "", ProjectionSecurityIri).ConfigureAwait(false);
        if (declaration is not { } security ||
            security.Value.ValueKind != JsonValueKind.String && security.Value.ValueKind != JsonValueKind.Array)
        {
            throw FederationJson.Invalid("A selected form requires an effective security declaration.");
        }
        var definitions = await reader.FindMemberAsync(root, "",
            "https://www.w3.org/2019/wot/td#definesSecurityScheme").ConfigureAwait(false);
        if (definitions is not { } schemes || schemes.Value.ValueKind != JsonValueKind.Object)
        {
            throw FederationJson.Invalid("The selected form's routing owner has no security definitions.");
        }

        var byName = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var definition in schemes.Value.EnumerateObject())
        {
            cancellationToken.ThrowIfCancellationRequested();
            readBudget.ChargeWork(1L + definition.Name.Length);
            byName.Add(definition.Name, definition.Value);
        }
        var found = new List<WotProjectionFormSecurityScheme>();
        var included = new HashSet<string>(StringComparer.Ordinal);
        var schemesPointer = reader.PointerMember("", schemes.Name);
        long resultBytes = 0;
        if (security.Value.ValueKind == JsonValueKind.String) { AddDirect(security.Value); }
        else
        {
            foreach (var value in security.Value.EnumerateArray()) { AddDirect(value); }
        }
        if (found.Count == 0) { throw FederationJson.Invalid("A selected form requires at least one security scheme."); }
        var directCount = found.Count;
        var comboMembers = new Dictionary<string, (string Member, string Term)>(StringComparer.Ordinal);
        if (includeComboDependencies)
        {
            var active = new HashSet<string>(StringComparer.Ordinal);
            var heights = new Dictionary<string, int>(StringComparer.Ordinal);
            for (var index = 0; index < directCount; index++)
            {
                _ = await VisitAsync(found[index].Name, 0).ConfigureAwait(false);
            }

            void CheckDepth(int depth)
            {
                readBudget.CheckDepth(depth);
                readBudget.CheckHops(depth);
                if (depth > 64)
                {
                    throw new FederationException(FederationErrorCode.LimitExceeded, "WoT security dependencies exceed 64 levels.");
                }
            }

            async ValueTask<int> VisitAsync(string name, int depth)
            {
                const string vocabulary = "https://www.w3.org/2019/wot/security#";
                cancellationToken.ThrowIfCancellationRequested();
                readBudget.ChargeWork(1L + name.Length);
                CheckDepth(depth);
                if (active.Contains(name)) { throw FederationJson.Invalid("WoT security scheme dependencies contain a cycle."); }
                if (heights.TryGetValue(name, out var height))
                {
                    CheckDepth(depth + height);
                    return height;
                }
                active.Add(name);
                var definition = byName[name];
                var pointer = reader.PointerMember(schemesPointer, name);
                var oneOf = await reader.FindMemberAsync(definition, pointer, vocabulary + "oneOf").ConfigureAwait(false);
                var allOf = await reader.FindMemberAsync(definition, pointer, vocabulary + "allOf").ConfigureAwait(false);
                var types = await reader.ReadTypesAsync(pointer).ConfigureAwait(false);
                if (types.Contains(vocabulary + "ComboSecurityScheme"))
                {
                    var members = oneOf ?? allOf;
                    if (oneOf is not null && allOf is not null || members is not { } dependencies ||
                        dependencies.Value.ValueKind != JsonValueKind.Array || dependencies.Value.GetArrayLength() < 2)
                    {
                        throw FederationJson.Invalid("A WoT combo security scheme requires one set of at least two dependencies.");
                    }
                    var distinct = new HashSet<string>(StringComparer.Ordinal);
                    comboMembers.Add(name, (dependencies.Name, vocabulary + (oneOf is not null ? "oneOf" : "allOf")));
                    foreach (var value in dependencies.Value.EnumerateArray())
                    {
                        var dependency = ReadName(value);
                        if (!distinct.Add(dependency))
                        {
                            throw FederationJson.Invalid("A WoT combo security scheme requires distinct dependencies.");
                        }
                        if (included.Add(dependency)) { Retain(dependency); }
                        height = Math.Max(height, 1 + await VisitAsync(dependency, depth + 1).ConfigureAwait(false));
                    }
                }
                else if (oneOf is not null || allOf is not null)
                {
                    throw FederationJson.Invalid("Only a WoT combo security scheme can declare combo dependencies.");
                }
                active.Remove(name);
                heights.Add(name, height);
                return height;
            }
        }
        return new(found.AsReadOnly(), directCount, comboMembers, root, schemesPointer);

        void AddDirect(JsonElement value)
        {
            var name = ReadName(value);
            if (!included.Add(name)) { throw FederationJson.Invalid("A selected form requires distinct security schemes."); }
            Retain(name);
        }

        string ReadName(JsonElement value)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (value.ValueKind != JsonValueKind.String || value.GetString() is not { Length: > 0 } name)
            {
                throw FederationJson.Invalid("A security scheme reference must be a nonempty string.");
            }
            readBudget.ChargeWork(1L + name.Length);
            return name;
        }

        void Retain(string name)
        {
            if (!byName.TryGetValue(name, out var definition) || definition.ValueKind != JsonValueKind.Object)
            {
                throw FederationJson.Invalid("A selected form requires defined security schemes from its routing owner.");
            }
            FederationJson.CountWork(definition, readBudget, cancellationToken);
            resultBytes += (long)Encoding.UTF8.GetByteCount(name) + Encoding.UTF8.GetByteCount(definition.GetRawText());
            readBudget.CheckResultBytes(resultBytes);
            found.Add(new(name, definition)
            {
                Origin = new(reader.Origin.Owner, reader.Origin.DocumentUri, reader.PointerMember(schemesPointer, name)),
                AuthoredDefinition = definition
            });
        }
    }

    private static ProjectionRoutingReader CreateRoutingReader(WotProjectionAffordanceSelection selection, int formIndex,
        IReadOnlyDictionary<Uri, FederationDocument> capturedContexts, FederationReadBudget budget, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(selection);
        ArgumentNullException.ThrowIfNull(capturedContexts);
        ArgumentOutOfRangeException.ThrowIfNegative(formIndex);
        token.ThrowIfCancellationRequested();
        var routing = selection.RoutingOrigin ??
            throw new ArgumentException("The selection must retain its captured routing owner.", nameof(selection));
        if (routing.AuthoredPointer is null)
        {
            throw new FederationException(FederationErrorCode.UnsupportedOperation,
                "The projection host must supply forms before their routing can be resolved.");
        }
        return new(routing, capturedContexts, budget, token);
    }

    private sealed class ProjectionRoutingReader(WotProjectionRoutingOrigin origin,
        IReadOnlyDictionary<Uri, FederationDocument> capturedContexts, FederationReadBudget readBudget,
        CancellationToken cancellationToken)
    {
        private WotJsonLdBaseResolver.ExpandedProjectionIndex? expanded;

        internal WotProjectionRoutingOrigin Origin => origin;
        internal ValueTask<HashSet<string>> ReadTypesAsync(string pointer) =>
            ValueTask.FromResult(WotJsonLdBaseResolver.ReadExpandedProjectionTypes(
                ExpandedIndex(), pointer, readBudget, cancellationToken));

        private WotJsonLdBaseResolver.ExpandedProjectionIndex ExpandedIndex() =>
            expanded ??= WotJsonLdBaseResolver.ReadExpandedProjectionIndex(origin.Owner.Document, origin.DocumentUri,
                capturedContexts, readBudget, cancellationToken);

        internal ValueTask<JsonElement> ReadRootAsync() =>
            ParseAcquiredDocumentAsync(origin.Owner, readBudget, cancellationToken);

        internal async ValueTask<Uri> ReadEffectiveBaseAsync(JsonElement root)
        {
            var declared = await FindMemberAsync(root, "", "https://www.w3.org/2019/wot/td#baseURI").ConfigureAwait(false);
            if (declared is not { } member) { return origin.DocumentUri; }
            if (member.Value.ValueKind != JsonValueKind.String || member.Value.GetString() is not { Length: > 0 } text)
            {
                throw FederationJson.Invalid("An authored WoT base must be an absolute URI.");
            }
            readBudget.ChargeWork(text.Length);
            return FederationJson.AbsoluteUri(text);
        }

        internal Uri ResolveReference(string reference, Uri effectiveBase)
        {
            readBudget.ChargeWork(1L + reference.Length + effectiveBase.OriginalString.Length);
            var resolved = WotReferenceUriResolver.Resolve(reference, effectiveBase, Origin.DocumentUri);
            var result = DocumentUriReference.Serialize(resolved.DocumentUri) + resolved.Fragment;
            readBudget.CheckResultBytes(Encoding.UTF8.GetByteCount(result));
            return FederationJson.AbsoluteUri(result);
        }

        internal ValueTask<string?> ExpandMemberAsync(string pointer, string name)
        {
            cancellationToken.ThrowIfCancellationRequested();
            readBudget.ChargeWork(1L + pointer.Length + name.Length);
            return ValueTask.FromResult(ExpandedIndex().Members.GetValueOrDefault((pointer, name)));
        }

        internal async ValueTask<(JsonElement Authored, JsonElement Form, string FormPointer)> ReadFormAsync(int index)
        {
            var (authored, forms) = await ReadFormsAsync().ConfigureAwait(false);
            if (index >= forms.Value.GetArrayLength())
            {
                throw FederationJson.Invalid("The selected routing owner has no authored form at the requested index.");
            }
            readBudget.ChargeWork(1L + index);
            var formPointer = PointerMember(origin.AuthoredPointer!, forms.Name) + "/" + index.ToString(CultureInfo.InvariantCulture);
            return (authored, forms.Value[index], formPointer);
        }

        internal async ValueTask<(JsonElement Authored, JsonProperty Forms)> ReadFormsAsync()
        {
            var (authored, forms) = await FindFormsAsync().ConfigureAwait(false);
            if (forms is not { } authoredForms || authoredForms.Value.ValueKind != JsonValueKind.Array)
            {
                throw FederationJson.Invalid("The selected routing owner has no authored form at the requested index.");
            }
            return (authored, authoredForms);
        }

        internal async ValueTask<(JsonElement Authored, JsonProperty? Forms)> FindFormsAsync()
        {
            var pointer = origin.AuthoredPointer!;
            readBudget.ChargeWork(1L + 12L * pointer.Length);
            var authored = await SelectFragmentAsync(origin.Owner, "#" + Uri.EscapeDataString(pointer),
                readBudget, cancellationToken).ConfigureAwait(false);
            var forms = await FindMemberAsync(authored.Value, pointer, ProjectionFormIri).ConfigureAwait(false);
            return (authored.Value, forms);
        }

        internal async ValueTask<JsonProperty?> FindMemberAsync(JsonElement value, string objectPointer, string expected)
        {
            FederationJson.RequireObject(value);
            JsonProperty? match = null;
            foreach (var property in value.EnumerateObject())
            {
                cancellationToken.ThrowIfCancellationRequested();
                readBudget.ChargeWork(1L + property.Name.Length);
                if (property.Name.StartsWith('@')) { continue; }
                var meaning = await ExpandMemberAsync(objectPointer, property.Name).ConfigureAwait(false);
                if (meaning != expected) { continue; }
                if (match is not null) { throw FederationJson.Invalid("A WoT routing object contains competing members."); }
                match = property;
            }
            return match;
        }

        internal string PointerMember(string ownerPointer, string memberName)
        {
            readBudget.ChargeWork(1L + ownerPointer.Length + 3L * memberName.Length);
            return ownerPointer + "/" + memberName.Replace("~", "~0", StringComparison.Ordinal)
                .Replace("/", "~1", StringComparison.Ordinal);
        }
    }
}
