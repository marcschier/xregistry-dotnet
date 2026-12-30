// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Buffers;
using System.Collections.ObjectModel;
using System.Security.Cryptography;
using System.Text.Json;
using XRegistry.Server;

namespace XRegistry.Federation;

internal sealed record DeploymentTargetObservation(DeploymentGrant Grant, string State, bool HasDocument,
    DeploymentMode? Mode, DeploymentPrecondition? Precondition);

internal sealed class DeploymentTargetPreconditions(RegistryEngine engine, DeploymentPreconditions tokens, TimeSpan tokenLifetime)
{
    internal async ValueTask<DeploymentTargetObservation> InspectAsync(IRegistrySnapshot snapshot, string registry,
        string binding, string principal, RegistryPath path, RegistryOperationContext context, CancellationToken cancellationToken)
        => (await ObserveAsync(snapshot, registry, binding, principal, path, context, cancellationToken).ConfigureAwait(false)).Observation;

    internal async ValueTask<HttpsDeploymentReply.Inspection> InspectDetailsAsync(IRegistrySnapshot snapshot, string registry,
        string binding, string principal, DeploymentRequest.InspectTarget request, RegistryOperationContext context,
        CancellationToken cancellationToken)
    {
        var (observation, target) = await ObserveAsync(snapshot, registry, binding, principal, request.Target, context, cancellationToken)
            .ConfigureAwait(false);
        var scope = observation.Grant.Scope;
        var readable = request.Fields.Where(name => (scope.ReadableFields ?? scope.WritableFields).Contains(name) &&
            target.Definition.Attributes.TryGetValue(name, out var attribute) && !attribute.IsDocument).ToArray();
        var writable = observation.Mode is { } mode
            ? request.Fields.Where(name => scope.WritableFields.Contains(name) &&
                DeploymentVersionFields.IsWritable(target.Definition, name, mode)).ToArray()
            : [];
        IReadOnlyDictionary<string, JsonElement>? fields = null;
        DeploymentDescriptor? descriptor = null;
        var comparisonUnavailable = false;
        if (target.Version is { } version)
        {
            var attributes = version.Metadata.RootElement.GetProperty("attributes");
            var values = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (var name in readable)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var present = attributes.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null;
                if (!present)
                {
                    value = target.Definition.Attributes[name].DefaultValue;
                    present = value.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined);
                }
                values.Add(name, RegistryJson.Create(writer =>
                {
                    writer.WriteStartObject();
                    writer.WriteBoolean("present", present);
                    if (present)
                    {
                        writer.WritePropertyName("value");
                        value.WriteTo(writer);
                    }
                    writer.WriteEndObject();
                }).RootElement);
            }
            fields = new ReadOnlyDictionary<string, JsonElement>(values);
            if (target.HasDocument)
            {
                descriptor = await DescribeDocumentAsync(snapshot, version, attributes, target.HasExternalDocument,
                    scope.MaxDocumentBytes, cancellationToken).ConfigureAwait(false);
                comparisonUnavailable = descriptor is null;
            }
        }
        return new(request.Target, observation.State, observation.Mode, readable, writable, fields, descriptor,
            comparisonUnavailable, observation.Precondition?.Token, observation.Precondition?.Expires,
            observation.Precondition?.StateMarker);
    }

    private async ValueTask<(DeploymentTargetObservation Observation, RegistryDeploymentTarget Target)> ObserveAsync(
        IRegistrySnapshot snapshot, string registry, string binding, string principal, RegistryPath path,
        RegistryOperationContext context, CancellationToken cancellationToken)
    {
        var grant = DeploymentGrants.Authorize(snapshot, engine.ReadDeploymentModel(snapshot, cancellationToken), registry, binding,
            principal, path, mode: null, cancellationToken);
        var target = await ReadStateAsync(snapshot, grant, path, context, cancellationToken).ConfigureAwait(false);
        DeploymentMode? mode = target.CanCreate && grant.Scope.Modes.Contains(DeploymentMode.Create) ? DeploymentMode.Create :
            target.CanReplace && grant.Scope.Modes.Contains(DeploymentMode.Replace) ? DeploymentMode.Replace : null;
        var precondition = mode is { } selected ? tokens.Issue(Scope(grant.Owner, path, selected), target.Fingerprint, tokenLifetime) : null;
        var state = target.HasVersion ? "version_present" : target.HasResource ? "version_absent" : "resource_absent";
        return (new(grant, state, target.HasDocument, mode, precondition), target);
    }

    internal async ValueTask<DateTimeOffset> CheckAsync(IRegistrySnapshot snapshot, DeploymentStage stage, string token,
        RegistryOperationContext context, CancellationToken cancellationToken)
    {
        var grant = DeploymentGrants.RequireActive(snapshot, stage.Owner, stage.Target, stage.Mode, cancellationToken);
        var scope = Scope(stage.Owner, stage.Target, stage.Mode);
        RequireCurrent(tokens.CheckBinding(scope, token, out var expires));
        RegistryDeploymentTarget target;
        try
        {
            target = await ReadStateAsync(snapshot, grant, stage.Target, context, cancellationToken).ConfigureAwait(false);
        }
        catch (RegistryException exception) when (exception.Diagnostic.Code is "validation_error" or "not_found" or "not_available" or
            "unknown_group_type" or "unknown_resource_type")
        {
            throw new RegistryException(new("stale_precondition", "/token", "The guarded target is no longer available for deployment."), exception);
        }
        RequireCurrent(tokens.Check(scope, target.Fingerprint, token));
        if (!(stage.Mode == DeploymentMode.Create ? target.CanCreate : target.CanReplace))
        {
            throw Error("validation_error", "The target is not currently eligible for this write mode.");
        }
        return expires!.Value;
    }

    internal async ValueTask<RegistryResult> CommitAsync(IRegistrySnapshot snapshot, DeploymentStageIndex stages,
        DeploymentStageOwner owner, string id, string token, RegistryOperationContext context, RegistryJson metadata,
        FileStream? content, CancellationToken cancellationToken)
    {
        var stage = stages.Find(snapshot, owner, id, cancellationToken) ??
            throw Error("stage_not_found", "The deployment stage is no longer live.");
        var expires = await CheckAsync(snapshot, stage, token, context, cancellationToken).ConfigureAwait(false);
        return await stages.CommitAuthorizedAsync(snapshot, owner, id, engine, context, metadata, content,
            cancellationToken, expires).ConfigureAwait(false);
    }

    private static void RequireCurrent(DeploymentPreconditionStatus status)
    {
        switch (status)
        {
            case DeploymentPreconditionStatus.Invalid:
                throw Error("invalid_request", "The token does not apply to this deployment stage.");
            case DeploymentPreconditionStatus.Stale:
                throw Error("stale_precondition", "The guarded target state changed or the token expired.");
        }
    }

    private static async ValueTask<DeploymentDescriptor?> DescribeDocumentAsync(IRegistrySnapshot snapshot, RegistryRecord version,
        JsonElement attributes, bool external, ulong maxBytes, CancellationToken cancellationToken)
    {
        if (external || !version.HasDocument) { return null; }
        var contentType = attributes.TryGetProperty("contenttype", out var media) && media.ValueKind == JsonValueKind.String
            ? media.GetString() : null;
        if (contentType is not null && !FederationJson.TryParseConcreteMediaType(contentType, out _)) { return null; }
        var document = snapshot.OpenDocument(version.Key, cancellationToken);
        await using var lease = document.ConfigureAwait(false);
        if (document.CanSeek && (ulong)document.Length > maxBytes) { return null; }
        const int bufferSize = 64 * 1024;
        var buffer = ArrayPool<byte>.Shared.Rent(bufferSize);
        try
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            ulong total = 0;
            while (true)
            {
                var remaining = maxBytes - total;
                var count = remaining < bufferSize ? (int)remaining + 1 : bufferSize;
                var read = await document.ReadAsync(buffer.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
                if (read == 0) { break; }
                if ((ulong)read > remaining) { return null; }
                hash.AppendData(buffer.AsSpan(0, read));
                total += (ulong)read;
            }
            return new(total, "sha256:" + Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant(), contentType);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }

    private ValueTask<RegistryDeploymentTarget> ReadStateAsync(IRegistrySnapshot snapshot, DeploymentGrant grant, RegistryPath path,
        RegistryOperationContext context, CancellationToken cancellationToken) =>
        engine.InspectDeploymentTargetAsync(snapshot, path, new(grant.Owner.Registry, grant.Owner.GrantId), context, cancellationToken);

    private static DeploymentPreconditionScope Scope(DeploymentStageOwner owner, RegistryPath path, DeploymentMode mode) =>
        new(owner.Registry, owner.Binding, owner.Principal, owner.GrantGeneration, path, mode);

    private static RegistryException Error(string code, string message) => new(new(code, "/token", message));
}
