// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Security.Claims;
using Opc.Ua;
using Opc.Ua.Server;
using XRegistry.Federation;
using XRegistry.Server;

namespace XRegistry.Bindings.OpcUa.Server;

/// <summary>Authorized caller and stable authorization view for one local file operation.</summary>
public sealed record OpcUaDocumentAccess(ClaimsPrincipal Caller, string View);

/// <summary>Session-bound FileType services for locally hosted document Resources and exact Versions.
/// Share one instance across all mapped files of a Registry, including the logical and exact views.</summary>
public sealed partial class OpcUaDocumentFiles
{
    private sealed class Handle(FileState file, NodeId session, string view, RegistryPath version,
        RegistryDocumentPin pin, string? contentType, MemoryStream stream, bool write, bool erase)
    {
        internal FileState File { get; } = file;
        internal NodeId Session { get; } = session;
        internal string View { get; } = view;
        internal RegistryPath Version { get; } = version;
        internal RegistryDocumentPin Pin { get; } = pin;
        internal string? ContentType { get; } = contentType;
        internal MemoryStream Stream { get; } = stream;
        internal bool Write { get; } = write;
        internal bool Dirty { get; set; } = erase;
        internal bool Failed { get; set; }
        internal bool Closing { get; set; }
    }

    private readonly RegistryEngine _engine;
    private readonly Func<IUserIdentity, RegistryPath, bool, OpcUaDocumentAccess?> _authorize;
    private readonly Func<RegistryPath, RegistryDocument, RegistryJson>? _deriveMetadata;
    private readonly Func<RegistryPath, bool>? _isUsableDefault;
    private readonly Dictionary<uint, Handle> _handles = [];
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<FileState, RegistryPath> _bindings = new();
    private uint _lastHandle;

    /// <summary>The mapper authorizes the entire file for the requested access (true for write).
    /// Return null on denial; change the view when access changes. Core checks access independently.
    /// The optional domain callbacks derive attributes from staged bytes and decide whether a
    /// selected default Version is usable. A rejected default never selects another Version.</summary>
    public OpcUaDocumentFiles(RegistryEngine engine, Func<IUserIdentity, RegistryPath, bool, OpcUaDocumentAccess?> authorize,
        Func<RegistryPath, RegistryDocument, RegistryJson>? deriveMetadata = null,
        Func<RegistryPath, bool>? isUsableDefault = null)
    {
        _engine = engine ?? throw new ArgumentNullException(nameof(engine));
        _authorize = authorize ?? throw new ArgumentNullException(nameof(authorize));
        _deriveMetadata = deriveMetadata;
        _isUsableDefault = isUsableDefault;
    }

    /// <summary>Binds an unregistered FileState to an exact Version or logical Resource.
    /// Only opt a logical file into writing when the domain allows delegated writes.</summary>
    public void Bind(ISystemContext context, FileState file, RegistryPath path, bool writable)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (path.HasView || path.Kind is not (RegistryPathKind.Resource or RegistryPathKind.Version))
        {
            throw new ArgumentException("Supply a Resource or exact Version XID.", nameof(path));
        }
        OpcUaSnapshotFile.CreateMembers(context, file, 0, null);
        _bindings.Add(file, path);
        file.Size!.OnSimpleReadValue = static (ISystemContext _, NodeState _, ref Variant _) => StatusCodes.BadNotSupported;
        file.Writable!.Value = writable && !_engine.IsReadOnly;
        file.UserWritable!.OnSimpleReadValue = (ISystemContext current, NodeState _, ref Variant value) =>
        {
            value = new Variant(file.Writable.Value && Access(current, path, true) is not null);
            return ServiceResult.Good;
        };
        file.Open!.OnCallMethod2Async = async (current, _, owner, inputs, outputs, token) =>
        {
            if (owner != file.NodeId) { return StatusCodes.BadMethodInvalid; }
            if (inputs.Count != 1 || !inputs[0].TryGetValue(out byte mode) || mode is not (1 or 2 or 6))
            {
                return StatusCodes.BadInvalidArgument;
            }
            var write = mode != 1;
            if (write && !file.Writable.Value) { return StatusCodes.BadNotWritable; }
            if (Access(current, path, write) is not { } access) { return StatusCodes.BadUserAccessDenied; }
            try
            {
                var caller = new RegistryOperationContext(access.Caller);
                var result = await _engine.ExecuteAsync(new(RegistryAction.Read, path) { CaptureLocalDocument = true },
                    caller, token).ConfigureAwait(false);
                if (result.DocumentVersion is not { } version || result.Document is not { } document ||
                    result.DocumentPin is not { } pin) { return StatusCodes.BadNotSupported; }
                if (path.Kind == RegistryPathKind.Resource && _isUsableDefault?.Invoke(version) == false)
                {
                    return StatusCodes.BadNotFound;
                }
                if (write)
                {
                    if (pin.ReadOnly) { return StatusCodes.BadNotWritable; }
                    await _engine.AuthorizeRequestAsync(RegistryAction.Replace, version, caller, token).ConfigureAwait(false);
                }
                token.ThrowIfCancellationRequested();
                var status = Reserve(current, file, access.View, version, pin, document, result.ContentType, mode,
                    pending: false, out var id);
                if (ServiceResult.IsGood(status)) { outputs[0] = new Variant(id); }
                return status;
            }
            catch (RegistryException error) { return Failure(error); }
        };
        file.Read!.OnCall = (ISystemContext current, MethodState _, NodeId owner, uint id, int length, ref ByteString bytes) =>
        {
            bytes = default;
            if (length <= 0) { return StatusCodes.BadInvalidArgument; }
            var access = Access(current, path, false);
            lock (_handles)
            {
                if (Find(current, owner, id) is not { } handle) { return StatusCodes.BadInvalidArgument; }
                if (handle.Write) { return StatusCodes.BadNotReadable; }
                if (access?.View != handle.View) { return StatusCodes.BadUserAccessDenied; }
                var stream = handle.Stream;
                var count = (int)Math.Min(length, stream.Length - stream.Position);
                bytes = ByteString.From(stream.GetBuffer().AsSpan((int)stream.Position, count).ToArray());
                stream.Position += count;
                return ServiceResult.Good;
            }
        };
        file.Write!.OnCall = (current, _, owner, id, bytes) =>
        {
            var access = Access(current, path, true);
            lock (_handles)
            {
                if (Find(current, owner, id) is not { } handle) { return StatusCodes.BadInvalidArgument; }
                if (!handle.Write) { return StatusCodes.BadNotWritable; }
                if (handle.Failed) { return StatusCodes.BadInvalidState; }
                handle.Failed = true;
                if (access?.View != handle.View) { return StatusCodes.BadUserAccessDenied; }
                if (bytes.Length > _engine.Limits.MaxDocumentBytes - handle.Stream.Position)
                {
                    return StatusCodes.BadEncodingLimitsExceeded;
                }
                handle.Stream.Write(bytes.Span);
                handle.Dirty = true;
                handle.Failed = false;
                return ServiceResult.Good;
            }
        };
        file.GetPosition!.OnCall = (ISystemContext current, MethodState _, NodeId owner, uint id, ref ulong position) =>
        {
            lock (_handles)
            {
                if (Find(current, owner, id) is not { } handle) { return StatusCodes.BadInvalidArgument; }
                position = (ulong)handle.Stream.Position;
                return ServiceResult.Good;
            }
        };
        file.SetPosition!.OnCall = (current, _, owner, id, position) =>
        {
            lock (_handles)
            {
                if (Find(current, owner, id) is not { } handle) { return StatusCodes.BadInvalidArgument; }
                handle.Stream.Position = (long)Math.Min(position, (ulong)handle.Stream.Length);
                return ServiceResult.Good;
            }
        };
        file.Close!.OnCallMethod2Async = async (current, _, owner, inputs, outputs, token) =>
        {
            outputs.Clear();
            if (inputs.Count != 1 || !inputs[0].TryGetValue(out uint id)) { return StatusCodes.BadInvalidArgument; }
            Handle handle;
            lock (_handles)
            {
                if (Find(current, owner, id) is not { } found) { return StatusCodes.BadInvalidArgument; }
                handle = found;
                handle.Closing = true;
            }
            try
            {
                if (handle.Failed) { return StatusCodes.BadInvalidState; }
                if (!handle.Dirty) { return ServiceResult.Good; }
                var access = Access(current, path, true);
                if (access is null || access.View != handle.View) { return StatusCodes.BadUserAccessDenied; }
                var caller = new RegistryOperationContext(access.Caller);
                await _engine.AuthorizeRequestAsync(RegistryAction.Read, handle.Version, caller, token).ConfigureAwait(false);
                var metadata = _deriveMetadata?.Invoke(handle.Version, new RegistryDocument(handle.Stream.ToArray()));
                if (_deriveMetadata is not null && metadata?.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object)
                {
                    return StatusCodes.BadInvalidArgument;
                }
                handle.Stream.Position = 0;
                await _engine.ExecuteAsync(new(RegistryAction.Replace, handle.Version)
                {
                    ExpectedDocument = handle.Pin,
                    OpcUaWriteEpoch = handle.Pin.Epoch,
                    ValidateNativeTimestamp = OpcUaMetadataWriter.ValidateTimestamp,
                    IsProjectedLabelKey = OpcUaLabelKey.IsValid,
                    Metadata = metadata,
                    Document = handle.Stream,
                    ContentType = handle.ContentType
                }, caller, token).ConfigureAwait(false);
                return ServiceResult.Good;
            }
            catch (RegistryConcurrencyException) { return StatusCodes.BadInvalidState; }
            catch (RegistryException error) { return Failure(error); }
            finally
            {
                lock (_handles) { Release(current, id, handle); }
            }
        };

        Handle? Find(ISystemContext current, NodeId owner, uint id) =>
            owner == file.NodeId && _handles.TryGetValue(id, out var handle) && !handle.Closing &&
            ReferenceEquals(handle.File, file) && current is ServerSystemContext { OperationContext: { } operation } &&
            operation.SessionId == handle.Session ? handle : null;
    }

    private ServiceResult Reserve(ISystemContext context, FileState file, string view, RegistryPath version,
        RegistryDocumentPin pin, RegistryDocument document, string? contentType, byte mode, bool pending, out uint id)
    {
        id = 0;
        var operation = ((ServerSystemContext)context).OperationContext!;
        var write = mode != 1;
        lock (_handles)
        {
            if (operation.Session!.IsClosing) { return StatusCodes.BadSessionIdInvalid; }
            foreach (var other in _handles.Values)
            {
                if (other.Pin.Incarnation != pin.Incarnation) { continue; }
                if (write) { return StatusCodes.BadNotWritable; }
                if (other.Write) { return StatusCodes.BadNotReadable; }
            }
            if (_handles.Count >= Math.Min(ushort.MaxValue, _engine.Limits.MaxConcurrentOperations) ||
                _lastHandle == uint.MaxValue) { return StatusCodes.BadTooManyOperations; }
            var stream = new MemoryStream();
            if (mode != 6) { stream.Write(document.Bytes.Span); }
            stream.Position = 0;
            id = ++_lastHandle;
            _handles.Add(id, new(file, operation.SessionId, view, version, pin, contentType,
                stream, write, mode == 6) { Closing = pending });
            if (!pending) { PublishCount(context, file); }
            return ServiceResult.Good;
        }
    }

    /// <summary>Discard abandoned transfers. A Close already dispatched remains responsible for its own outcome.</summary>
    public void CloseSession(ISystemContext context, NodeId sessionId)
    {
        lock (_handles)
        {
            foreach (var (id, handle) in _handles)
            {
                if (handle.Session == sessionId && !handle.Closing) { Release(context, id, handle); }
            }
        }
    }

    private void Release(ISystemContext context, uint id, Handle handle)
    {
        _handles.Remove(id);
        handle.Stream.Dispose();
        PublishCount(context, handle.File);
    }

    private void PublishCount(ISystemContext context, FileState file)
    {
        file.OpenCount!.Value = (ushort)_handles.Values.Count(handle => ReferenceEquals(handle.File, file));
        file.OpenCount.ClearChangeMasks(context, false);
    }

    private OpcUaDocumentAccess? Access(ISystemContext context, RegistryPath path, bool write)
    {
        if (context is not ServerSystemContext { OperationContext: { Session: not null } operation } ||
            operation.SessionId.IsNull || operation.UserIdentity is not { } user ||
            write && (user.TokenType == UserTokenType.Anonymous ||
                operation.ChannelContext?.EndpointDescription?.SecurityMode != MessageSecurityMode.SignAndEncrypt))
        {
            return null;
        }
        return _authorize(user, path, write) is { Caller: not null, View.Length: > 0 } access ? access : null;
    }

    internal static ServiceResult Failure(RegistryException error) => error.Diagnostic.Code switch
    {
        "unauthorized" or "forbidden" or "policy_denied" => StatusCodes.BadUserAccessDenied,
        "not_found" => StatusCodes.BadNotFound,
        "already_exists" => StatusCodes.BadNodeIdExists,
        "readonly" => StatusCodes.BadNotWritable,
        "unsupported_operation" or "cannot_doc_xref" => StatusCodes.BadNotSupported,
        "invalid_state" or "mismatched_epoch" => StatusCodes.BadInvalidState,
        "epoch_overflow" or "timestamp_range" => StatusCodes.BadOutOfRange,
        "server_busy" or "operation_limit" => StatusCodes.BadResourceUnavailable,
        _ => StatusCodes.BadInvalidArgument
    };
}
