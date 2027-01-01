// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using Opc.Ua;
using Opc.Ua.Server;
using XRegistry.Server;

namespace XRegistry.Bindings.OpcUa.Server;

/// <summary>FileType services over committed bytes, with optional exclusive capability replacement.</summary>
internal sealed class OpcUaSnapshotFile
{
    private sealed class Cursor(NodeId session, string view)
    {
        internal NodeId Session { get; } = session;
        internal string View { get; } = view;
        internal int Position { get; set; }
        internal MemoryStream? Staged { get; init; }
        internal bool Failed { get; set; }
    }

    private readonly Dictionary<uint, Cursor> _handles = [];
    private readonly FileState _file;
    private readonly bool _locatorOnly;
    private byte[] _bytes;
    private OpcUaCapabilitiesWriter? _writer;
    private bool _committing;
    private bool _unavailable;
    private readonly Func<ISystemContext, string?> _authorize;
    private uint _lastHandle;

    /// <summary>Binds an unregistered file to the layout's immutable bytes.</summary>
    /// <param name="context">Node manager context for creating Method arguments.</param>
    /// <param name="file">An unbound FileState with a server-owned String NodeId.</param>
    /// <param name="contents">The whole authorized representation, never a per-read redaction.</param>
    /// <param name="authorize">Return a stable, nonempty authorization view identifier only if the current
    /// Session may read this entire revision. Return null to deny. Called at Open and on each Read.</param>
    /// <param name="contentType">Optional media hint from the admitted Version.</param>
    /// <param name="locatorOnly">Reject Open when the Version supplies metadata instead of local bytes.</param>
    internal OpcUaSnapshotFile(ISystemContext context, FileState file, byte[] contents,
        Func<ISystemContext, string?> authorize, string? contentType = null, bool locatorOnly = false)
    {
        _authorize = authorize ?? throw new ArgumentNullException(nameof(authorize));
        _file = file;
        _bytes = contents;
        CreateMembers(context, file, (ulong)contents.Length, contentType);
        _locatorOnly = locatorOnly;
        if (locatorOnly)
        {
            file.Size!.OnSimpleReadValue = static (ISystemContext _, NodeState _, ref Variant _) => StatusCodes.BadNotSupported;
        }
        file.Open!.OnCall = Open;
        file.Close!.OnCall = Close;
        file.Read!.OnCall = Read;
        file.Write!.OnCall = static (_, _, _, _, _) => StatusCodes.BadNotWritable;
        file.GetPosition!.OnCall = GetPosition;
        file.SetPosition!.OnCall = SetPosition;
    }

    internal static void CreateMembers(ISystemContext context, FileState file, ulong size, string? contentType)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(file);
        if (!file.NodeId.TryGetValue(out string? prefix) || string.IsNullOrEmpty(prefix) ||
            file.NodeId.NamespaceIndex == 0 || file.Open is not null || file.Close is not null ||
            file.Read is not null || file.Write is not null || file.GetPosition is not null ||
            file.SetPosition is not null || file.Size is not null || file.Writable is not null ||
            file.UserWritable is not null || file.OpenCount is not null)
        {
            throw new ArgumentException("An unbound file with a server-owned String NodeId is required.", nameof(file));
        }
        NodeId Id(string name) => new(prefix + "#" + name, file.NodeId.NamespaceIndex);
        void Property(BaseVariableState property, string name, NodeId type)
        {
            property.NodeId = Id(name);
            property.BrowseName = new QualifiedName(name);
            property.DisplayName = new LocalizedText(name);
            property.ReferenceTypeId = ReferenceTypeIds.HasProperty;
            property.TypeDefinitionId = VariableTypeIds.PropertyType;
            property.DataType = type;
            property.ValueRank = ValueRanks.Scalar;
            property.AccessLevel = property.UserAccessLevel = AccessLevels.CurrentRead;
        }
        void Method(MethodState method, string name, NodeId declaration)
        {
            method.Create(context, Id(name), new QualifiedName(name), new LocalizedText(name), false);
            method.MethodDeclarationId = declaration;
            method.Executable = method.UserExecutable = true;
        }
        file.Size = PropertyState<ulong>.With<VariantBuilder>(file, size);
        file.OpenCount = PropertyState<ushort>.With<VariantBuilder>(file, 0);
        file.Writable = PropertyState<bool>.With<VariantBuilder>(file, false);
        file.UserWritable = PropertyState<bool>.With<VariantBuilder>(file, false);
        Property(file.Size, BrowseNames.Size, DataTypeIds.UInt64);
        Property(file.OpenCount, BrowseNames.OpenCount, DataTypeIds.UInt16);
        Property(file.Writable, BrowseNames.Writable, DataTypeIds.Boolean);
        Property(file.UserWritable, BrowseNames.UserWritable, DataTypeIds.Boolean);
        if (contentType is not null)
        {
            file.MimeType = PropertyState<string>.With<VariantBuilder>(file, contentType);
            Property(file.MimeType, BrowseNames.MimeType, DataTypeIds.String);
        }
        file.Open = new OpenMethodState(file);
        file.Close = new CloseMethodState(file);
        file.Read = new ReadMethodState(file);
        file.Write = new WriteMethodState(file);
        file.GetPosition = new GetPositionMethodState(file);
        file.SetPosition = new SetPositionMethodState(file);
        Method(file.Open, BrowseNames.Open, MethodIds.FileType_Open);
        Method(file.Close, BrowseNames.Close, MethodIds.FileType_Close);
        Method(file.Read, BrowseNames.Read, MethodIds.FileType_Read);
        Method(file.Write, BrowseNames.Write, MethodIds.FileType_Write);
        Method(file.GetPosition, BrowseNames.GetPosition, MethodIds.FileType_GetPosition);
        Method(file.SetPosition, BrowseNames.SetPosition, MethodIds.FileType_SetPosition);
    }

    internal void EnableReplacement(RegistryJson initial, OpcUaCapabilitiesWriter writer,
        Func<RegistryJson, Action> prepareSnapshot, Action invalidateSnapshot)
    {
        _writer = writer;
        _file.Writable!.Value = OpcUaCapabilitiesWriter.Writable(initial);
        _file.UserWritable!.OnSimpleReadValue = (ISystemContext context, NodeState _, ref Variant value) =>
        {
            value = new Variant(_file.Writable.Value && writer.Caller(context) is not null &&
                !string.IsNullOrEmpty(_authorize(context)));
            return ServiceResult.Good;
        };
        _file.Write!.OnCall = Write;
        _file.Close!.OnCall = null;
        _file.Close.OnCallMethod2Async = async (context, _, owner, inputs, outputs, token) =>
        {
            outputs.Clear();
            if (inputs.Count != 1 || !inputs[0].TryGetValue(out uint handle)) { return StatusCodes.BadInvalidArgument; }
            Cursor cursor;
            lock (_handles)
            {
                if (Find(context, owner, handle) is not { } found) { return StatusCodes.BadInvalidArgument; }
                if (found.Staged is null) { return Close(context, _file.Close, owner, handle); }
                cursor = found;
                _handles.Remove(handle);
                _committing = true;
            }
            using var staged = cursor.Staged;
            try
            {
                if (cursor.Failed) { return StatusCodes.BadInvalidState; }
                if (cursor.View != _authorize(context) || writer.Caller(context) is not { } caller)
                {
                    return StatusCodes.BadUserAccessDenied;
                }
                return await writer.CommitAsync(caller, staged.GetBuffer().AsMemory(0, (int)staged.Length),
                    Prepare, token).ConfigureAwait(false);
            }
            catch (RegistryCommitOutcomeUnknownException)
            {
                lock (_handles)
                {
                    _unavailable = true;
                    _file.Writable.Value = false;
                    invalidateSnapshot();
                }
                throw;
            }
            finally
            {
                lock (_handles)
                {
                    _committing = false;
                    PublishCount(context);
                }
            }

            Action Prepare(RegistryJson metadata)
            {
                var bytes = System.Text.Encoding.UTF8.GetBytes(metadata.RootElement.GetRawText());
                var writable = OpcUaCapabilitiesWriter.Writable(metadata);
                var publish = prepareSnapshot(metadata);
                return () =>
                {
                    lock (_handles)
                    {
                        _bytes = bytes;
                        _file.Size!.Value = (ulong)bytes.Length;
                        _file.Writable.Value = writable;
                        publish();
                        _file.Size.ClearChangeMasks(context, false);
                        _file.Writable.ClearChangeMasks(context, false);
                    }
                };
            }
        };
    }

    private ServiceResult Write(ISystemContext context, MethodState method, NodeId owner, uint handle, ByteString data)
    {
        var view = _authorize(context);
        var caller = _writer!.Caller(context);
        lock (_handles)
        {
            if (Find(context, owner, handle) is not { } cursor) { return StatusCodes.BadInvalidArgument; }
            if (cursor.Staged is not { } staged) { return StatusCodes.BadNotWritable; }
            if (cursor.Failed) { return StatusCodes.BadInvalidState; }
            if (caller is null || cursor.View != view)
            {
                cursor.Failed = true;
                return StatusCodes.BadUserAccessDenied;
            }
            if (data.Length > _writer.MaxBytes - cursor.Position)
            {
                cursor.Failed = true;
                return StatusCodes.BadEncodingLimitsExceeded;
            }
            staged.Position = cursor.Position;
            staged.Write(data.Span);
            cursor.Position = (int)staged.Position;
            return ServiceResult.Good;
        }
    }

    /// <summary>Release abandoned handles from the host's Session close notification.</summary>
    public void CloseSession(ISystemContext context, NodeId sessionId)
    {
        ArgumentNullException.ThrowIfNull(context);
        lock (_handles)
        {
            foreach (var pair in _handles)
            {
                if (pair.Value.Session == sessionId)
                {
                    pair.Value.Staged?.Dispose();
                    _handles.Remove(pair.Key);
                }
            }
            PublishCount(context);
        }
    }

    private void PublishCount(ISystemContext context)
    {
        _file.OpenCount!.Value = (ushort)(_handles.Count + (_committing ? 1 : 0));
        _file.OpenCount.ClearChangeMasks(context, false);
    }

    private ServiceResult Open(ISystemContext context, MethodState method, NodeId owner, byte mode, ref uint handle)
    {
        handle = 0;
        if (owner != _file.NodeId) { return StatusCodes.BadMethodInvalid; }
        var writing = mode == 6 && _writer is not null;
        if (mode != 1 && !writing) { return StatusCodes.BadNotWritable; }
        if (context is not ServerSystemContext { OperationContext: { Session: not null } operation } ||
            operation.SessionId.IsNull) { return StatusCodes.BadSessionIdInvalid; }
        var view = _authorize(context);
        if (string.IsNullOrEmpty(view) || writing && _writer!.Caller(context) is null)
        {
            return StatusCodes.BadUserAccessDenied;
        }
        if (_locatorOnly) { return StatusCodes.BadNotReadable; }
        lock (_handles)
        {
            if (_unavailable) { return StatusCodes.BadNoData; }
            if (writing && (!_file.Writable!.Value || _committing || _handles.Count != 0))
            {
                return StatusCodes.BadNotWritable;
            }
            if (_committing || _handles.Count == 1 && _handles.Values.First().Staged is not null)
            {
                return StatusCodes.BadNotReadable;
            }
            if (_handles.Count == ushort.MaxValue || _lastHandle == uint.MaxValue)
            {
                return StatusCodes.BadTooManyOperations;
            }
            handle = ++_lastHandle;
            _handles.Add(handle, new Cursor(operation.SessionId, view) { Staged = writing ? new MemoryStream() : null });
            PublishCount(context);
            return ServiceResult.Good;
        }
    }

    private Cursor? Find(ISystemContext context, NodeId owner, uint handle) =>
        owner == _file.NodeId && _handles.TryGetValue(handle, out var cursor) &&
        context is ServerSystemContext { OperationContext: { Session: not null } operation } &&
        cursor.Session == operation.SessionId
            ? cursor : null;

    private ServiceResult Close(ISystemContext context, MethodState method, NodeId owner, uint handle)
    {
        lock (_handles)
        {
            if (Find(context, owner, handle) is null) { return StatusCodes.BadInvalidArgument; }
            _handles.Remove(handle);
            PublishCount(context);
            return ServiceResult.Good;
        }
    }

    private ServiceResult Read(ISystemContext context, MethodState method, NodeId owner, uint handle, int length,
        ref ByteString data)
    {
        data = default;
        if (length < 0) { return StatusCodes.BadInvalidArgument; }
        var view = _authorize(context);
        lock (_handles)
        {
            var cursor = Find(context, owner, handle);
            if (cursor is null) { return StatusCodes.BadInvalidArgument; }
            if (cursor.Staged is not null) { return StatusCodes.BadNotReadable; }
            if (cursor.View != view) { return StatusCodes.BadUserAccessDenied; }
            var count = Math.Min(length, _bytes.Length - cursor.Position);
            data = ByteString.From(_bytes.AsSpan(cursor.Position, count).ToArray());
            cursor.Position += count;
            return ServiceResult.Good;
        }
    }

    private ServiceResult GetPosition(ISystemContext context, MethodState method, NodeId owner, uint handle,
        ref ulong position)
    {
        lock (_handles)
        {
            var cursor = Find(context, owner, handle);
            if (cursor is null) { return StatusCodes.BadInvalidArgument; }
            position = (ulong)cursor.Position;
            return ServiceResult.Good;
        }
    }

    private ServiceResult SetPosition(ISystemContext context, MethodState method, NodeId owner, uint handle, ulong position)
    {
        lock (_handles)
        {
            var cursor = Find(context, owner, handle);
            if (cursor is null) { return StatusCodes.BadInvalidArgument; }
            cursor.Position = (int)Math.Min(position, (ulong)(cursor.Staged?.Length ?? _bytes.Length));
            return ServiceResult.Good;
        }
    }
}
