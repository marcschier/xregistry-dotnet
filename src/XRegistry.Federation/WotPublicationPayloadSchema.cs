// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using XRegistry.Publication;
using XRegistry.Validation;

namespace XRegistry.Federation;

/// <summary>An out-of-band agreement for one explicit subscribeevent Form in a captured TD 1.1.
/// The schema member is written as its full IRI. Both documents must originate in the same authorized
/// Registry. The only supported schema format is self-contained JSON Schema 2020-12.</summary>
public sealed record WotEventSchemaProfile(string ThingDescriptionVersion, string EventName, string MemberIri,
    string OriginRegistry, string HttpRegistryRoot, bool Required);

/// <summary>The exact verified schema bytes and their publication association, not a live retrieval URL.</summary>
public sealed record WotPublicationPayloadSchema(PublicationDocument Association, FederationDocument Document)
{
    /// <summary>The supported schema format. No remote schema resolver is installed.</summary>
    public const string Format = "JsonSchema/draft/2020-12";

    /// <summary>Checks a staged publication before promotion or replays an opened snapshot under the same
    /// independently agreed profile. Null means an optional member was absent on the unique selected Form.</summary>
    public static async ValueTask<WotPublicationPayloadSchema?> ReadAsync(PublicationOpenedSnapshot snapshot,
        WotEventSchemaProfile profile, FederationReadBudget? budget = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(profile);
        cancellationToken.ThrowIfCancellationRequested();
        budget ??= new();
        ArgumentException.ThrowIfNullOrEmpty(profile.EventName);
        ArgumentException.ThrowIfNullOrEmpty(profile.MemberIri);
        ArgumentException.ThrowIfNullOrEmpty(profile.ThingDescriptionVersion);
        ArgumentException.ThrowIfNullOrEmpty(profile.HttpRegistryRoot);
        ArgumentException.ThrowIfNullOrEmpty(profile.OriginRegistry);
        budget.ChargeWork(1L + profile.EventName.Length + profile.MemberIri.Length + profile.ThingDescriptionVersion.Length +
            profile.OriginRegistry.Length + profile.HttpRegistryRoot.Length);
        _ = FederationJson.AbsoluteUri(profile.MemberIri);
        _ = FederationJson.AbsoluteUri(profile.OriginRegistry);
        var root = FederationJson.AbsoluteUri(profile.HttpRegistryRoot);
        if (root.Scheme is not ("https" or "http") || root.Query.Length != 0 || root.Fragment.Length != 0 ||
            profile.HttpRegistryRoot.EndsWith('/'))
        {
            throw FederationJson.Invalid("The agreed HTTP Registry root must omit a trailing slash, query and fragment.");
        }
        var source = CapturedRegistryReadSource.FromPublicationMetadata(snapshot, null, budget, cancellationToken);
        var td = snapshot.Manifest.FindDocument(profile.ThingDescriptionVersion)
            ?? throw FederationJson.Invalid("The agreed exact TD Version has no captured document.");
        if (td.OriginRegistry != profile.OriginRegistry)
        {
            throw new FederationException(FederationErrorCode.PolicyDenied, "The TD origin is not authorized by this profile.");
        }
        if (!IsKind(td, "thingdescription")) { throw FederationJson.Invalid("The selected Version is not a TD."); }
        var bytes = await ReadBytesAsync(td).ConfigureAwait(false);
        var document = FederationJson.Parse(bytes, budget, cancellationToken);
        var form = SelectForm(document, profile.EventName, budget, cancellationToken);
        if (!form.TryGetProperty(profile.MemberIri, out var member))
        {
            if (profile.Required) { throw FederationJson.Invalid("The selected Form has no required schema member."); }
            source.CheckRetainedDocumentPolicy(td.ViewVersion, cancellationToken);
            source.CheckRetainedContextPolicy(cancellationToken);
            return null;
        }
        if (member.ValueKind != JsonValueKind.String || member.GetString() is not { } reference ||
            reference.Contains('#'))
        {
            throw FederationJson.Invalid("The schema member must be a single fragment-free URI-reference.");
        }
        var associationBase = FederationJson.AbsoluteUri(td.Base);
        var effectiveBase = document.TryGetProperty("base", out _)
            ? FederationJson.AbsoluteUri(FederationJson.String(document, "base")) : associationBase;
        var url = WotReferenceUriResolver.Resolve(reference, effectiveBase, associationBase).DocumentUri.OriginalString;
        PublicationDocument? schema = null;
        foreach (var candidate in snapshot.Manifest.Documents)
        {
            cancellationToken.ThrowIfCancellationRequested();
            budget.ChargeWork(1L + candidate.OriginVersion.Length + profile.HttpRegistryRoot.Length);
            if (candidate.OriginRegistry != profile.OriginRegistry ||
                profile.HttpRegistryRoot + candidate.OriginVersion != url || !IsKind(candidate, "schema")) { continue; }
            if (schema is not null)
            {
                throw new FederationException(FederationErrorCode.Ambiguous, "Multiple captured Schemas match the Form.");
            }
            schema = candidate;
        }
        if (schema is null) { throw FederationJson.Invalid("The Form does not identify a captured exact Schema Version."); }
        var metadata = source.GetCapturedVersionMetadata(Key(schema));
        if (!metadata.TryGetProperty("format", out var format) || format.ValueKind != JsonValueKind.String ||
            !string.Equals(format.GetString(), Format, StringComparison.OrdinalIgnoreCase))
        {
            throw new FederationException(FederationErrorCode.UnsupportedOperation, "Unsupported captured schema format.");
        }
        var schemaBytes = await ReadBytesAsync(schema).ConfigureAwait(false);
        var options = new DocumentValidationOptions
        {
            DocumentUri = FederationJson.AbsoluteUri(schema.Base),
            MaxDocumentBytes = budget.Limits.MaxObjectBytes,
            MaxTotalBytes = budget.Limits.MaxTotalBytes,
            MaxDepth = Math.Min(128, budget.Limits.MaxJsonDepth),
            MaxWork = Math.Max(1, budget.Limits.MaxWork - budget.Work)
        };
        var validation = await new BuiltInDocumentValidator().ValidateAsync(Format, schemaBytes, options, cancellationToken)
            .ConfigureAwait(false);
        if (validation.Status != DocumentValidationStatus.Valid)
        {
            if (validation.Diagnostics.Any(d => d.Code.StartsWith("limit.", StringComparison.Ordinal)))
            {
                throw new FederationException(FederationErrorCode.LimitExceeded, "The schema validation budget was exceeded.");
            }
            throw FederationJson.Invalid("The selected Schema is invalid or cannot be interpreted within its captured document.");
        }
        source.CheckRetainedDocumentPolicy(td.ViewVersion, cancellationToken);
        source.CheckRetainedDocumentPolicy(schema.ViewVersion, cancellationToken);
        source.CheckRetainedContextPolicy(cancellationToken);
        budget.CheckResultBytes(schemaBytes.Length);
        return new(schema, FederationDocument.TakeOwnership(schemaBytes, "application/schema+json", documentBase: schema.Base,
            publicationOrigin: new(schema.OriginRegistry, schema.OriginVersion, schema.Base)));

        static string Key(PublicationDocument association) =>
            DocumentTreeFormat.XidPath(FederationSyntax.Xid(association.ViewVersion));

        bool IsKind(PublicationDocument association, string kind)
        {
            var parts = FederationSyntax.Xid(association.ViewVersion);
            source.RequireDocumentIdentityTarget(DocumentTreeFormat.XidPath(parts), version: true);
            var resource = DocumentTreeFormat.XidPath(parts[..4]);
            return DocumentTreeFormat.Resource(source.Model, parts).Singular == kind &&
                source.IsCapturedDocumentOwner(resource, resource, budget, cancellationToken);
        }

        async ValueTask<byte[]> ReadBytesAsync(PublicationDocument association)
        {
            if (association.Content.Size > budget.Limits.MaxObjectBytes)
            {
                throw new FederationException(FederationErrorCode.LimitExceeded, "Captured document exceeds the byte limit.");
            }
            budget.CheckRemainingBytes((long)association.Content.Size);
            budget.CheckRemainingObjects(1);
            source.CheckRetainedDocumentPolicy(td.ViewVersion, cancellationToken);
            budget.ChargeRequest();
            var result = await snapshot.ReadDocumentAsync(association.ViewVersion, cancellationToken).ConfigureAwait(false);
            source.ValidateSelectedPublicationDocument(Key(association), result, cancellationToken);
            return result;
        }
    }

    private static JsonElement SelectForm(JsonElement td, string eventName, FederationReadBudget budget,
        CancellationToken cancellationToken)
    {
        const string context = "https://www.w3.org/2022/wot/td/v1.1";
        if (td.ValueKind != JsonValueKind.Object || !td.TryGetProperty("@context", out var declared) ||
            !(declared.ValueKind == JsonValueKind.String && declared.GetString() == context ||
              declared.ValueKind == JsonValueKind.Array && declared.GetArrayLength() == 1 &&
              declared[0].ValueKind == JsonValueKind.String && declared[0].GetString() == context) ||
            !td.TryGetProperty("events", out var events) || events.ValueKind != JsonValueKind.Object ||
            events.TryGetProperty("@context", out _) ||
            !events.TryGetProperty(eventName, out var selected) || selected.ValueKind != JsonValueKind.Object ||
            selected.TryGetProperty("@context", out _) ||
            !selected.TryGetProperty("forms", out var forms) || forms.ValueKind != JsonValueKind.Array)
        {
            throw FederationJson.Invalid("Expected a TD 1.1 event with only the supported immutable context.");
        }
        JsonElement result = default;
        foreach (var form in forms.EnumerateArray())
        {
            cancellationToken.ThrowIfCancellationRequested();
            budget.ChargeWork();
            if (form.ValueKind != JsonValueKind.Object || form.TryGetProperty("@context", out _) ||
                !form.TryGetProperty("op", out var op) || op.ValueKind != JsonValueKind.String)
            {
                throw FederationJson.Invalid("The event profile requires explicit single-operation Forms.");
            }
            if (op.GetString() != "subscribeevent") { continue; }
            if (result.ValueKind != JsonValueKind.Undefined)
            {
                throw new FederationException(FederationErrorCode.Ambiguous, "Multiple subscription Forms match the event.");
            }
            _ = FederationJson.String(form, "href", allowEmpty: false);
            result = form;
        }
        return result.ValueKind == JsonValueKind.Undefined
            ? throw FederationJson.Invalid("The selected event has no subscription Form.") : result;
    }
}
