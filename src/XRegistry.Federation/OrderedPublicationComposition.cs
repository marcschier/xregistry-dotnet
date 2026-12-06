// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using XRegistry.Publication;

namespace XRegistry.Federation;

/// <summary>Reconstructs a producer view using the xregistry-dotnet identity-mapping policy.</summary>
public static class OrderedPublicationComposition
{
    private const int MaxSources = 8;

    /// <summary>The supported local policy format. Publication does not define a common policy language.</summary>
    public const string PolicyFormat = "urn:xregistry-dotnet:publication-policy:ordered-sources:1";

    /// <summary>The optional local model envelope format for replaying retained includes without acquisition.</summary>
    public const string RetainedModelFormat = "urn:xregistry-dotnet:publication-model:retained-includes:1";

    /// <summary>Opens a producer view over checked constituent snapshots in recorded precedence order.</summary>
    /// <remarks>This policy preserves source XIDs and selects whole Resources. It does not remap identifiers
    /// or acquire external model includes. The composition record, policy, and model must each fit the read budget's object limit
    /// before either is opened. The read budget reserves the policy, model, and constituent manifests together.
    /// The object limit also applies to constituent Registry documents.
    /// The caller owns the returned view.</remarks>
    public static async ValueTask<ProducerRegistryView> OpenViewAsync(PublicationOpenedSnapshot snapshot,
        FederationReadBudget? budget = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        budget ??= new();
        var (composition, policyBytes, modelBytes) = await snapshot.ReadCompositionDefinitionAsync(MaxSources,
            budget.Limits.MaxObjectBytes, cancellationToken,
            (bytes, requests, sources) => budget.ReserveReads(bytes, requests, sources))
            .ConfigureAwait(false);
        var policy = FederationJson.Parse(policyBytes, budget, cancellationToken);
        if (!string.Equals(FederationJson.String(policy, "format"), PolicyFormat, StringComparison.Ordinal))
        {
            throw FederationJson.Invalid("The Publication composition policy format is not supported.");
        }
        RequireOnly(policy, "format", "root", "registryid", "precedence");
        var root = FederationJson.String(policy, "root");
        if (!UriSyntax.IsInternationalizedReference(root, out var absolute) || !absolute ||
            !Uri.TryCreate(root, UriKind.Absolute, out var publicRoot))
        {
            throw FederationJson.Invalid("The composition policy requires an absolute public Registry root.");
        }
        var registryId = FederationJson.String(policy, "registryid");
        var precedence = FederationJson.Required(policy, "precedence");
        if (precedence.ValueKind != JsonValueKind.Array ||
            precedence.GetArrayLength() != composition.Sources.Count)
        {
            throw FederationJson.Invalid("The composition policy must order each of its one to eight source pins.");
        }

        var indices = new HashSet<int>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ordered = new List<(int Index, string Name)>();
        try
        {
            try { _ = ProducerRegistryView.ValidatePublicRoot(publicRoot); }
            catch (ArgumentException exception)
            {
                throw FederationJson.Invalid($"Invalid composition view parameters: {exception.Message}");
            }
            _ = RegistryId.Parse(registryId);
            foreach (var entry in precedence.EnumerateArray())
            {
                cancellationToken.ThrowIfCancellationRequested();
                FederationJson.RequireObject(entry);
                RequireOnly(entry, "source", "name");
                var source = FederationJson.Required(entry, "source");
                var name = RegistryId.Parse(FederationJson.String(entry, "name")).Value;
                if (source.ValueKind != JsonValueKind.Number || !source.TryGetInt32(out var index) ||
                    index < 0 || index >= composition.Sources.Count || !indices.Add(index) || !names.Add(name))
                {
                    throw FederationJson.Invalid("The composition policy must select each source once with a unique name.");
                }
                ordered.Add((index, name));
            }

            var model = CompileModel(
                FederationJson.Parse(modelBytes, budget, cancellationToken), budget, cancellationToken, out var retainedIncludes);
            var sources = await snapshot.OpenCompositionSourcesAsync(composition, budget.Limits.MaxObjectBytes,
                cancellationToken, budget.ReserveReads).ConfigureAwait(false);
            CheckCompositionPolicy(cancellationToken);
            var registrations = ordered.Select(entry => new FederationSourceRegistration(
                entry.Name, FederationRepresentation.DocumentView, async (sourceBudget, token) =>
                {
                    var source = await CapturedRegistryReadSource.FromPublicationAsync(sources[entry.Index],
                        model: null, budget: sourceBudget, sourceAndRegistryReserved: ReferenceEquals(sourceBudget, budget),
                        cancellationToken: token).ConfigureAwait(false);
                    return new FederationSourceLease(source, static () => ValueTask.CompletedTask);
                })
            { SourceSlotReserved = true }).ToArray();
            return new ProducerRegistryView(model, publicRoot, registryId, registrations, budget)
            {
                CheckViewPolicy = snapshot.HasVersionPolicy ? CheckCompositionPolicy : null,
                CompareIncludeResolvedSource = retainedIncludes
            };

            void CheckCompositionPolicy(CancellationToken token)
            {
                try { snapshot.RecheckCompositionDefinitionPolicies(composition, token); }
                catch (PublicationException exception) when (exception.Code == "policy_denied")
                {
                    throw new FederationException(FederationErrorCode.PolicyDenied,
                        "A retained Publication composition definition is no longer authorized.", innerException: exception);
                }
            }
        }
        catch (RegistryException exception) { throw FederationJson.FromCore(exception); }

    }

    private static RegistryModel CompileModel(JsonElement input, FederationReadBudget budget, CancellationToken token,
        out bool retainedIncludes)
    {
        retainedIncludes = input.TryGetProperty("format", out var format) && format.ValueKind == JsonValueKind.String &&
            format.ValueEquals(RetainedModelFormat);
        if (!retainedIncludes)
        {
            return CapturedRegistryReadSource.CompileRetainedModel(input, budget, token);
        }

        RequireOnly(input, "format", "sourceUri", "model", "includes");
        var sourceUri = ReadDocumentUri(input, "sourceUri");
        var model = FederationJson.Required(input, "model");
        var includes = FederationJson.Required(input, "includes");
        if (includes.ValueKind != JsonValueKind.Array)
        {
            throw FederationJson.Invalid("A retained model requires an array of include documents.");
        }
        var maxDocuments = new RegistryModelCompilationOptions().MaxIncludeDocuments;
        if (includes.GetArrayLength() > maxDocuments)
        {
            throw new FederationException(FederationErrorCode.LimitExceeded, "Too many retained model include documents.");
        }

        var documents = new Dictionary<ModelIncludes.DocumentKey, JsonElement>();
        var sourceKey = ModelIncludes.DocumentIdentity(sourceUri);
        foreach (var entry in includes.EnumerateArray())
        {
            token.ThrowIfCancellationRequested();
            FederationJson.RequireObject(entry);
            RequireOnly(entry, "uri", "document");
            var uri = ReadDocumentUri(entry, "uri");
            var document = FederationJson.Required(entry, "document");
            FederationJson.RequireObject(document);
            var key = ModelIncludes.DocumentIdentity(uri);
            if (key == sourceKey || !documents.TryAdd(key, document))
            {
                throw FederationJson.Invalid("A retained model cannot repeat a document URI or shadow its source URI.");
            }
        }
        var interpreted = CapturedRegistryReadSource.CompileRetainedModel(model, budget, token, sourceUri,
            new RetainedModelResolver(documents, budget, token));
        // The view compares authored source and import identity against its constituents. Use the
        // resolved include source (not the effective model), which still carries import declarations.
        return CapturedRegistryReadSource.CompileRetainedModel(interpreted.ResolvedSource.RootElement, budget, token);

        Uri ReadDocumentUri(JsonElement value, string name)
        {
            token.ThrowIfCancellationRequested();
            var text = FederationJson.String(value, name);
            budget.ChargeWork(1L + text.Length);
            if (text.Contains('#', StringComparison.Ordinal))
            {
                throw FederationJson.Invalid("A retained model document URI must be fragment-free.");
            }
            return FederationJson.AbsoluteUri(text);
        }
    }

    private sealed class RetainedModelResolver(Dictionary<ModelIncludes.DocumentKey, JsonElement> documents,
        FederationReadBudget budget, CancellationToken token) : IRegistryModelResolver
    {
        public RegistryJson Resolve(Uri documentUri)
        {
            token.ThrowIfCancellationRequested();
            budget.ChargeWork(1L + documentUri.OriginalString.Length);
            if (!documents.TryGetValue(ModelIncludes.DocumentIdentity(documentUri), out var document))
            {
                throw FederationJson.Invalid("An external model include is missing from the retained composition model.");
            }
            return RegistryJson.FromElement(document, new()
            {
                MaxBytes = budget.Limits.MaxObjectBytes,
                MaxDepth = budget.Limits.MaxJsonDepth,
                MaxNodes = (int)Math.Min(int.MaxValue, budget.Limits.MaxWork)
            });
        }
    }

    private static void RequireOnly(JsonElement value, params string[] names)
    {
        foreach (var property in value.EnumerateObject())
        {
            if (!names.Contains(property.Name, StringComparer.Ordinal))
            {
                throw FederationJson.Invalid($"Unsupported composition field '{property.Name}'.");
            }
        }
    }
}
