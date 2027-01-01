// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using Opc.Ua;
using Opc.Ua.Server;
using XRegistry.Federation;
using XRegistry.Server;

namespace XRegistry.Bindings.OpcUa.Server;

public sealed partial class OpcUaDocumentFiles
{
    /// <summary>Binds a Group creation Method to a local document collection. For multiple document
    /// collections use a separately named domain Method per collection. The base names require one.</summary>
    /// <remarks>The host maps the source identity to a Resource ID without reserving it and supplies
    /// the exact Version file bound by this service. Do not expose a new hierarchy before commit.
    /// The initial document is empty and must satisfy the effective model before the Call succeeds.</remarks>
    public void BindCreation(NodeId group, RegistryPath collection, MethodState method, bool getOrCreate,
        Func<RegistryPath, RegistryId?> allocateId, Func<RegistryPath, FileState?> resolveFile)
    {
        ArgumentNullException.ThrowIfNull(collection);
        ArgumentNullException.ThrowIfNull(method);
        ArgumentNullException.ThrowIfNull(allocateId);
        ArgumentNullException.ThrowIfNull(resolveFile);
        var name = method.BrowseName;
        var qualified = name.Name is not ("CreateResource" or "GetOrCreateResource");
        if (group.IsNull || collection.Kind != RegistryPathKind.ResourceCollection || collection.HasView ||
            string.IsNullOrEmpty(name.Name) || !qualified && getOrCreate != (name.Name == "GetOrCreateResource") ||
            method.OnCallMethod is not null || method.OnCallMethod2 is not null || method.OnCallMethod2Async is not null)
        {
            throw new ArgumentException("Supply an unbound Group creation Method and a Resource collection.");
        }
        method.OnCallMethod2Async = async (current, called, owner, inputs, outputs, token) =>
        {
            if (owner != group || !ReferenceEquals(called, method) || called.BrowseName != name ||
                !qualified && current.NamespaceUris?.GetString(name.NamespaceIndex) != "http://opcfoundation.org/UA/xRegistry/")
            {
                return StatusCodes.BadMethodInvalid;
            }
            if (inputs.Count != 3 || outputs.Count != (getOrCreate ? 4 : 3) ||
                !inputs[0].TryGetValue(out string? resource) || !RegistryId.IsValid(resource) ||
                !inputs[1].TryGetValue(out string? version) || version is null ||
                version is "null" or "request" || version.Length != 0 && !RegistryId.IsValid(version) ||
                !inputs[2].TryGetValue(out bool open))
            {
                return StatusCodes.BadInvalidArgument;
            }
            var resourceId = RegistryId.Parse(resource!);
            var path = version.Length == 0
                ? RegistryPath.ForResource(collection.GroupType!, collection.GroupId!, collection.ResourceType!, resourceId)
                : RegistryPath.ForVersion(collection.GroupType!, collection.GroupId!, collection.ResourceType!, resourceId,
                    RegistryId.Parse(version));
            if (Access(current, path, true) is not { } access) { return StatusCodes.BadUserAccessDenied; }
            uint handle = 0;
            var success = false;
            try
            {
                var context = new RegistryOperationContext(access.Caller)
                {
                    PrepareResponseAsync = async (result, ct) =>
                    {
                        if (result.DocumentVersion is not { } exact || result.DocumentPin is not { } pin ||
                            result.Document is not { } document || exact.ResourceId != resourceId ||
                            version.Length != 0 && exact.VersionId!.Value != version)
                        {
                            throw new ServiceResultException(StatusCodes.BadInvalidState);
                        }
                        if (result.Kind != RegistryResultKind.Created && version.Length == 0 &&
                            _isUsableDefault?.Invoke(exact) == false)
                        {
                            throw new ServiceResultException(StatusCodes.BadNotFound);
                        }
                        var file = resolveFile(exact);
                        if (file is null || file.NodeId.IsNull || file.NodeId == group || !_bindings.TryGetValue(file, out var mapping) ||
                            mapping.ToXid() != exact.ToXid() || file.BrowseName.Name != exact.VersionId!.Value ||
                            current.NamespaceUris?.GetString(file.BrowseName.NamespaceIndex) != "http://opcfoundation.org/UA/xRegistry/")
                        {
                            throw new ServiceResultException(StatusCodes.BadInvalidArgument);
                        }
                        if (open)
                        {
                            if (pin.ReadOnly || file.Writable?.Value != true) { throw new ServiceResultException(StatusCodes.BadNotWritable); }
                            var fileAccess = Access(current, exact, true) ??
                                throw new ServiceResultException(StatusCodes.BadUserAccessDenied);
                            await _engine.AuthorizeRequestAsync(RegistryAction.Replace, exact, new(fileAccess.Caller), ct)
                                .ConfigureAwait(false);
                            var status = Reserve(current, file, fileAccess.View, exact, pin, document, result.ContentType,
                                2, pending: true, out handle);
                            if (ServiceResult.IsBad(status)) { throw new ServiceResultException(status); }
                        }
                        outputs[0] = new Variant(file.NodeId);
                        outputs[1] = new Variant(exact.VersionId.Value);
                        outputs[2] = new Variant(handle);
                        if (getOrCreate) { outputs[3] = new Variant(result.Kind == RegistryResultKind.Created); }
                    }
                };
                await _engine.ExecuteAsync(new(version.Length == 0 ? RegistryAction.Post : RegistryAction.Replace, path)
                {
                    ResourceCreation = new(getOrCreate, qualified, allocateId),
                    CaptureLocalDocument = true,
                    Document = Stream.Null,
                    OpcUaWriteEpoch = 0,
                    ValidateNativeTimestamp = OpcUaMetadataWriter.ValidateTimestamp,
                    IsProjectedLabelKey = OpcUaLabelKey.IsValid
                }, context, token).ConfigureAwait(false);
                success = true;
                return ServiceResult.Good;
            }
            catch (RegistryConcurrencyException) { return StatusCodes.BadInvalidState; }
            catch (RegistryException error) { return Failure(error); }
            catch (ServiceResultException error) { return new ServiceResult(error.StatusCode); }
            finally
            {
                if (!success) { outputs.Clear(); }
                if (handle != 0)
                {
                    lock (_handles)
                    {
                        var reserved = _handles[handle];
                        if (success && ((ServerSystemContext)current).OperationContext!.Session!.IsClosing == false)
                        {
                            reserved.Closing = false;
                            PublishCount(current, reserved.File);
                        }
                        else { Release(current, handle, reserved); }
                    }
                }
            }
        };
    }
}
