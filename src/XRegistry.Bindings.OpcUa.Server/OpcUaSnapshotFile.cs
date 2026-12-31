// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using Opc.Ua;
using Opc.Ua.Server;

namespace XRegistry.Bindings.OpcUa.Server;

/// <summary>Read-only FileType services over a single committed revision.</summary>
internal sealed class OpcUaSnapshotFile
{
    private sealed class Cursor(NodeId session, string view)
    {
        internal NodeId Session { get; } = session;
        internal string View { get; } = view;
        internal int Position { get; set; }
    }

    private readonly Dictionary<uint, Cursor> _handles = [];
    private readonly FileState _file;
    private readonly byte[] _bytes;
    private readonly Func<ISystemContext, string?> _authorize;
    private uint _lastHandle;

    /// <summary>Binds an unregistered file to the layout's immutable bytes.</summary>
    /// <param name="context">Node manager context for creating Method arguments.</param>
    /// <param name="file">An unbound FileState with a server-owned String NodeId.</param>
    /// <param name="contents">The whole authorized representation, never a per-read redaction.</param>
    /// <param name="authorize">Return a stable, nonempty authorization view identifier only if the current
    /// Session may read this entire revision. Return null to deny. Called at Open and on each Read.</param>
    /// <param name="contentType">Optional media hint from the admitted Version.</param>
    internal OpcUaSnapshotFile(ISystemContext context, FileState file, byte[] contents,
        Func<ISystemContext, string?> authorize, string? contentType = null)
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
        _authorize = authorize ?? throw new ArgumentNullException(nameof(authorize));
        _file = file;
        _bytes = contents;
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
        file.Size = PropertyState<ulong>.With<VariantBuilder>(file, (ulong)_bytes.Length);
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
        file.Open = new OpenMethodState(file) { OnCall = Open };
        file.Close = new CloseMethodState(file) { OnCall = Close };
        file.Read = new ReadMethodState(file) { OnCall = Read };
        file.Write = new WriteMethodState(file) { OnCall = static (_, _, _, _, _) => StatusCodes.BadNotWritable };
        file.GetPosition = new GetPositionMethodState(file) { OnCall = GetPosition };
        file.SetPosition = new SetPositionMethodState(file) { OnCall = SetPosition };
        Method(file.Open, BrowseNames.Open, MethodIds.FileType_Open);
        Method(file.Close, BrowseNames.Close, MethodIds.FileType_Close);
        Method(file.Read, BrowseNames.Read, MethodIds.FileType_Read);
        Method(file.Write, BrowseNames.Write, MethodIds.FileType_Write);
        Method(file.GetPosition, BrowseNames.GetPosition, MethodIds.FileType_GetPosition);
        Method(file.SetPosition, BrowseNames.SetPosition, MethodIds.FileType_SetPosition);
    }

    /// <summary>Release abandoned handles from the host's Session close notification.</summary>
    public void CloseSession(ISystemContext context, NodeId sessionId)
    {
        ArgumentNullException.ThrowIfNull(context);
        lock (_handles)
        {
            foreach (var pair in _handles)
            {
                if (pair.Value.Session == sessionId) { _handles.Remove(pair.Key); }
            }
            PublishCount(context);
        }
    }

    private void PublishCount(ISystemContext context)
    {
        _file.OpenCount!.Value = (ushort)_handles.Count;
        _file.OpenCount.ClearChangeMasks(context, false);
    }

    private ServiceResult Open(ISystemContext context, MethodState method, NodeId owner, byte mode, ref uint handle)
    {
        handle = 0;
        if (owner != _file.NodeId) { return StatusCodes.BadMethodInvalid; }
        if (mode != 1) { return StatusCodes.BadNotWritable; }
        if (context is not ServerSystemContext { OperationContext: { Session: not null } operation } ||
            operation.SessionId.IsNull) { return StatusCodes.BadSessionIdInvalid; }
        var view = _authorize(context);
        if (string.IsNullOrEmpty(view)) { return StatusCodes.BadUserAccessDenied; }
        lock (_handles)
        {
            if (_handles.Count == ushort.MaxValue || _lastHandle == uint.MaxValue)
            {
                return StatusCodes.BadTooManyOperations;
            }
            handle = ++_lastHandle;
            _handles.Add(handle, new Cursor(operation.SessionId, view));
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
            cursor.Position = (int)Math.Min(position, (ulong)_bytes.Length);
            return ServiceResult.Good;
        }
    }
}
