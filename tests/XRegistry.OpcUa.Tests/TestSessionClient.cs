// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using Opc.Ua;

namespace XRegistry.OpcUa.Tests;

// Reimplement ISessionClient so the SDK's non-virtual SessionId follows session replacements.
internal abstract class TestSessionClient(NodeId sessionId)
    : SessionClient(new OfflineChannel(), s_telemetry), ISessionClient
{
    private static readonly ITelemetryContext s_telemetry = DefaultTelemetry.Create(static _ => { });

    public new NodeId SessionId { get; set; } = sessionId;
    public bool FailAsynchronously { get; set; }

    protected ValueTask<T> Fail<T>(Exception failure) =>
        FailAsynchronously ? ValueTask.FromException<T>(failure) : throw failure;

    // Only services explicitly overridden by a fixture are allowed to run.
    private sealed class OfflineChannel : ITransportChannel
    {
        public ValueTask<IServiceResponse> SendRequestAsync(IServiceRequest request, CancellationToken ct = default) =>
            throw new NotSupportedException($"Unexpected OPC UA service request: {request.GetType().Name}.");

        public TransportChannelFeatures SupportedFeatures => throw new NotSupportedException();
        public EndpointDescription EndpointDescription => throw new NotSupportedException();
        public EndpointConfiguration EndpointConfiguration => throw new NotSupportedException();
        public byte[] ChannelThumbprint => throw new NotSupportedException();
        public byte[] ClientChannelCertificate => throw new NotSupportedException();
        public byte[] ServerChannelCertificate => throw new NotSupportedException();
        public IServiceMessageContext MessageContext => throw new NotSupportedException();
        public int OperationTimeout
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public ValueTask ReconnectAsync(ITransportWaitingConnection? connection, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public ValueTask CloseAsync(CancellationToken ct = default) => ValueTask.CompletedTask;
        public void Dispose() { }
    }
}
