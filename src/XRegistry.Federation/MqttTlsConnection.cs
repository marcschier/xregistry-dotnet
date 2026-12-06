// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using XRegistry.Models;

namespace XRegistry.Federation;

internal static class MqttTlsConnection
{
    // The host supplies the specifically authorized broker, not an endpoint taken directly from a request.
    // The returned stream owns its underlying socket.
    internal static async ValueTask<SslStream> ConnectAsync(Uri endpoint, TimeSpan timeout,
        X509Certificate2? trustRoot = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        if (!CatalogBindingSyntax.IsMqttTlsEndpoint(endpoint))
        {
            throw new ArgumentException("Expected an MQTT TLS broker URI with only a host and optional port.", nameof(endpoint));
        }
        if (timeout <= TimeSpan.Zero || timeout > TimeSpan.FromMinutes(10))
        {
            throw new ArgumentOutOfRangeException(nameof(timeout));
        }

        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        lifetime.CancelAfter(timeout);
        lifetime.Token.ThrowIfCancellationRequested();
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
        SslStream? tls = null;
        try
        {
            var host = endpoint.IdnHost;
            await socket.ConnectAsync(host, endpoint.Port < 0 ? 8883 : endpoint.Port, lifetime.Token).ConfigureAwait(false);
            tls = new SslStream(new NetworkStream(socket, ownsSocket: true));
            var options = new SslClientAuthenticationOptions
            {
                TargetHost = host,
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                CertificateRevocationCheckMode = X509RevocationMode.Online
            };
            if (trustRoot is not null)
            {
                var policy = new X509ChainPolicy { TrustMode = X509ChainTrustMode.CustomRootTrust };
                policy.CustomTrustStore.Add(trustRoot);
                options.CertificateChainPolicy = policy;
            }
            await tls.AuthenticateAsClientAsync(options, lifetime.Token).ConfigureAwait(false);
            return tls;
        }
        catch
        {
            if (tls is null) { socket.Dispose(); }
            else { await tls.DisposeAsync().ConfigureAwait(false); }
            throw;
        }
    }
}
