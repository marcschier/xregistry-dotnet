// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Buffers.Binary;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace XRegistry.Server;

internal sealed record RegistryDeploymentTarget(bool HasResource, RegistryRecord? Version, RegistryResourceDefinition Definition,
    bool CanCreate, bool CanReplace, bool HasExternalDocument, byte[] Fingerprint)
{
    internal bool HasVersion => Version is not null;
    internal bool HasDocument => Definition.HasDocument;
}

public sealed partial class RegistryEngine
{
    internal IRegistryPersistence DeploymentPersistence => _persistence;

    internal RegistryModel ReadDeploymentModel(IRegistrySnapshot snapshot, CancellationToken cancellationToken) =>
        LoadModel(snapshot, cancellationToken).Model;

    internal async ValueTask<RegistryDeploymentTarget> InspectDeploymentTargetAsync(IRegistrySnapshot snapshot,
        RegistryPath path, RegistryDeploymentOwner owner, RegistryOperationContext context, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (path is not { Kind: RegistryPathKind.Version, IsDetails: false })
        {
            throw ServerErrors.Create("invalid_request", path.EscapedPath, "An exact Version XID is required.");
        }
        var model = ReadDeploymentModel(snapshot, cancellationToken);
        _ = Allowed(path, model);
        if (RegistryDeploymentProtection.IsProtected(snapshot, path))
        {
            throw ServerErrors.Create("policy_denied", path.EscapedPath, "The target is protected from deployment.");
        }
        var capabilities = LoadCapabilities(snapshot, cancellationToken);
        CheckAvailability(path, RegistryAction.Read, capabilities);
        var definition = model.Groups[path.GroupType!].Resources[path.ResourceType!];
        var groupPath = RegistryPath.ForGroup(path.GroupType!, path.GroupId!);
        var resourcePath = RegistryPath.ForResource(path.GroupType!, path.GroupId!, path.ResourceType!, path.ResourceId!);
        await AuthorizeRequestAsync(RegistryAction.Read, groupPath, context, cancellationToken).ConfigureAwait(false);
        await AuthorizeRequestAsync(RegistryAction.Read, RegistryPath.Parse(resourcePath.ToXid() + "/meta"), context, cancellationToken)
            .ConfigureAwait(false);
        await AuthorizeRequestAsync(RegistryAction.Read, path, context, cancellationToken).ConfigureAwait(false);
        var group = snapshot.Find(ServerJson.Key(groupPath)) ??
            throw ServerErrors.Create("validation_error", path.EscapedPath, "The destination Group is not present.");
        var resource = snapshot.Find(ServerJson.Key(resourcePath));
        var version = snapshot.Find(ServerJson.Key(path));
        if (resource is null)
        {
            RejectCollidingId(snapshot, group.Key + "/" + definition.Plural, path.ResourceId!, path, cancellationToken);
        }
        else
        {
            var envelope = resource.Metadata.RootElement;
            if (RegistryDeploymentOwnership.Read(envelope)?.Owner != owner || Attribute(envelope, "xref").ValueKind == JsonValueKind.String)
            {
                throw ServerErrors.Create("validation_error", path.EscapedPath, "Deployment requires a managed local Resource.");
            }
            if (version is null)
            {
                RejectCollidingId(snapshot, resource.Key + "/versions", path.VersionId!, path, cancellationToken);
            }
            else if (RegistryDeploymentOwnership.Read(version.Metadata.RootElement)?.Owner != owner)
            {
                throw ServerErrors.Create("validation_error", path.EscapedPath, "Deployment requires a managed Version.");
            }
        }

        var mutable = !IsReadOnly && capabilities.Mutable("entities") &&
            (resource is null || Attribute(resource.Metadata.RootElement, "readonly").ValueKind != JsonValueKind.True);
        if (mutable)
        {
            mutable = await _authorization.AuthorizeAsync(context.Caller, RegistryAccess.Update, path, cancellationToken)
                .ConfigureAwait(false) && (version is not null ||
                await _authorization.AuthorizeAsync(context.Caller, RegistryAccess.Create, path, cancellationToken).ConfigureAwait(false));
        }
        var canCreate = mutable && version is null && definition.SetVersionId &&
            (resource is null || definition.MaxVersions <= 0 ||
             CountDeploymentVersions(snapshot, resource.Key, definition.MaxVersions, path, cancellationToken) < definition.MaxVersions);
        var hasExternalDocument = version is not null && definition.HasDocument &&
            Attribute(version.Metadata.RootElement, definition.Singular + "url").ValueKind == JsonValueKind.String;
        var canReplace = mutable && version is not null && !hasExternalDocument;

        using var fingerprint = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Add(StateRevision(snapshot));
        Add(group.Metadata.RootElement.GetRawText());
        Add(resource?.Metadata.RootElement.GetRawText());
        Add(version?.Metadata.RootElement.GetRawText());
        return new(resource is not null, version, definition, canCreate, canReplace, hasExternalDocument,
            fingerprint.GetHashAndReset());

        void Add(string? text)
        {
            Span<byte> length = stackalloc byte[sizeof(int)];
            var bytes = text is null ? null : Encoding.UTF8.GetBytes(text);
            BinaryPrimitives.WriteInt32BigEndian(length, bytes?.Length ?? -1);
            fingerprint.AppendData(length);
            if (bytes is not null) { fingerprint.AppendData(bytes); }
        }
    }

    private void RejectCollidingId(IRegistrySnapshot snapshot, string collection, RegistryId requested, RegistryPath path,
        CancellationToken cancellationToken)
    {
        var count = 0;
        foreach (var member in snapshot.GetChildren(collection))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (++count > Limits.MaxEntityOperations)
            {
                throw ServerErrors.Create("limit_exceeded", path.EscapedPath, "The destination collection exceeds the inspection budget.");
            }
            var actual = Uri.UnescapeDataString(member.Key[(member.Key.LastIndexOf('/') + 1)..]);
            if (string.Equals(actual, requested.Value, StringComparison.OrdinalIgnoreCase))
            {
                throw ServerErrors.Create("validation_error", path.EscapedPath, "The destination has a colliding exact identifier.");
            }
        }
    }

    private int CountDeploymentVersions(IRegistrySnapshot snapshot, string resource, BigInteger max, RegistryPath path,
        CancellationToken cancellationToken)
    {
        var count = 0;
        foreach (var _ in snapshot.GetChildren(resource + "/versions"))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (++count == max) { break; }
            if (count > Limits.MaxEntityOperations)
            {
                throw ServerErrors.Create("limit_exceeded", path.EscapedPath, "The Version collection exceeds the inspection budget.");
            }
        }
        return count;
    }

    private static JsonElement Attribute(JsonElement envelope, string name) =>
        envelope.GetProperty("attributes").TryGetProperty(name, out var value) ? value : default;
}
