// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text;
using XRegistry.Models;
using XRegistry.Server;

namespace XRegistry.Federation;

public static partial class WotRegistryResolver
{
    /// <summary>Completes and conditionally publishes a Thing Description derived from one captured model entry.</summary>
    /// <remarks>
    /// Supports the same composition subset as partial Thing Description preparation. The caller supplies
    /// the concrete Thing's absolute identifier, instance values and communication metadata, and validates
    /// the completed Description before publication. Supply a fresh version.instance in completion for a changed
    /// view or closure. The authored model's identifier is not reused as a default.
    /// Each optional omission must identify a whole affordance; omitted affordances do not use placeholder
    /// values and must not have a completion entry.
    /// The Registry checks access to the destination before deriving the view and again when publishing it.
    /// Cancellation stops waiting for validation; a late result cannot publish the view.
    /// Captured source Documents must carry the required WoT format markers.
    /// No source is fetched or rewritten. Changes to the resulting bytes or captured graph can publish a new Version.
    /// </remarks>
    public static async ValueTask<WotDescriptionPublicationResult> PublishCapturedThingDescriptionAsync(
        RegistryEngine engine, RegistryPath resource, WotCapturedDependencyGraph graph, string thingDescriptionId,
        RegistryJson instanceValues, RegistryJson completion, RegistryOperationContext context,
        Func<RegistryJson, CancellationToken, ValueTask> validate,
        IReadOnlyList<string>? omittedOptionalAffordances = null, FederationReadBudget? budget = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(resource);
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentNullException.ThrowIfNull(thingDescriptionId);
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(validate);
        cancellationToken.ThrowIfCancellationRequested();
        if (resource.Kind != RegistryPathKind.Resource || resource.HasView)
        {
            throw new ArgumentException("A Thing Description publication requires a Resource Document route.", nameof(resource));
        }
        var destination = await engine.DescribeAsync(RegistryAction.Post, resource, context, cancellationToken).ConfigureAwait(false);
        if (!destination.AllowedActions.Contains(RegistryAction.Post) ||
            destination.ResourceDefinition is not { Singular: "thingdescription", HasDocument: true } definition ||
            definition.Annotations.ModelCompatibleWith != RegistryDomainRules.WotModelUri)
        {
            throw new FederationException(FederationErrorCode.UnsupportedOperation,
                "The destination must accept publication to a WoT Thing Description Resource.");
        }
        if (graph.Entries is not [var entry])
        {
            throw FederationJson.Invalid("A Thing Description publication requires exactly one captured model entry.");
        }

        var readBudget = budget ?? new();
        readBudget.CheckObjectBytes(Encoding.UTF8.GetByteCount(thingDescriptionId));
        readBudget.ChargeWork(1L + thingDescriptionId.Length);
        if (!UriSyntax.IsInternationalizedReference(thingDescriptionId, out var absolute) || !absolute)
        {
            throw FederationJson.Invalid("A published Thing Description requires a concrete Thing's absolute identifier.");
        }
        foreach (var node in graph.Nodes)
        {
            WotPublicationClosure.ValidateFormatMarkers(node, graph.Contexts, readBudget, cancellationToken);
        }
        var partial = await PrepareCapturedPartialThingDescriptionAsync(graph, entry, instanceValues,
            omittedOptionalAffordances ?? [], readBudget, cancellationToken).ConfigureAwait(false);
        RegistryJson instance;
        try
        {
            instance = RegistryJson.Create(writer =>
            {
                writer.WriteStartObject();
                writer.WriteString("id", thingDescriptionId);
                foreach (var member in partial.RootElement.EnumerateObject())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    readBudget.ChargeWork();
                    if (!member.NameEquals("id")) { member.WriteTo(writer); }
                }
                writer.WriteEndObject();
            }, new()
            {
                MaxBytes = readBudget.Limits.MaxObjectBytes,
                MaxDepth = readBudget.Limits.MaxJsonDepth,
            });
        }
        catch (RegistryException exception)
        {
            throw FederationJson.FromCore(exception);
        }
        var result = WotThingDescriptionCompletion.Complete(instance, completion, readBudget, cancellationToken);
        WotPublicationClosure.ValidateTdContext(result.RootElement);
        var fingerprint = FingerprintCapturedDependencyGraph(graph, readBudget, cancellationToken);
        var text = result.RootElement.GetRawText();
        var length = Encoding.UTF8.GetByteCount(text);
        readBudget.CheckResultBytes(length);
        readBudget.CheckObjectBytes(length);
        readBudget.ChargeWork(1L + length);
        cancellationToken.ThrowIfCancellationRequested();
        await validate(result, cancellationToken).AsTask().WaitAsync(cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        using var document = new MemoryStream(Encoding.UTF8.GetBytes(text), writable: false);
        return await engine.PublishResolvedWotDescriptionIfChangedAsync(resource, document, fingerprint, context,
            destination.ModelRevision, cancellationToken).ConfigureAwait(false);
    }
}
