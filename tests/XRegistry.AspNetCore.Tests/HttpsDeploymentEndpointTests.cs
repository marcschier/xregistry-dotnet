// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TUnit.Assertions;
using TUnit.Core;
using XRegistry.Federation;
using XRegistry.Server;

namespace XRegistry.AspNetCore.Tests;

public sealed class HttpsDeploymentEndpointTests
{
    [Test]
    [Arguments("drop")]
    [Arguments("range")]
    [Arguments("duplicate-content-type")]
    public async Task ConfiguredEndpointUsesExplicitAuthenticationAndCommitsOnlyTheExactUploadedBytes(string commitReplyFault)
    {
        const string prefix = "/deployment/v1/plant";
        const string target = "/gs/g/rs/r/versions/v";
        var staging = Directory.CreateTempSubdirectory("xregistry-https-host-");
        try
        {
            var engineOptions = new RegistryEngineOptions
            {
                RegistryId = "registry",
                PublicRoot = new("https://registry.example.test"),
                AllowCapabilityUpdates = true,
                Model = RegistryModel.Compile(RegistryJson.Parse(
                    """{"groups":{"gs":{"singular":"g","resources":{"rs":{"singular":"r","hasdocument":true}}}}}"""))
            };
            var persistence = new InMemoryRegistryPersistence();
            var engine = new RegistryEngine(engineOptions, persistence, new AllowPolicy());
            await engine.ExecuteAsync(new(RegistryAction.Replace, RegistryPath.Parse("/gs/g"))
            {
                Metadata = RegistryJson.Parse("{}")
            }, new(Principal("administrator")));
            using var receiver = new HttpsDeploymentReceiver(engine, new()
            {
                Registry = "registry",
                Binding = "https-deploy/1:plant",
                StagingDirectory = staging.FullName,
                MaxDocumentBytes = 8,
                MaxChunkBytes = 2,
                MaxControlBytes = 4096
            });
            var grant = await receiver.ProvisionGrantAsync(
                new("alice", RegistryPath.Parse("/gs/g"), "rs", ["r", "recovery"], ["name"]) { AllowReplace = true });
            var boundedOptions = new HttpsDeploymentReceiverOptions
            {
                Registry = "registry",
                Binding = "https-deploy/1:bounded",
                StagingDirectory = staging.CreateSubdirectory("bounded").FullName,
                MaxControlBytes = 128
            };
            await Assert.That(() => new HttpsDeploymentReceiver(engine, boundedOptions with { MaxControlBytes = 127 }))
                .Throws<ArgumentOutOfRangeException>();
            using var bounded = new HttpsDeploymentReceiver(engine, boundedOptions);
            await bounded.ProvisionGrantAsync(new("alice", RegistryPath.Parse("/gs/g"), "rs", ["bounded"], ["name"]));
            var commitRequests = 0;
            var builder = WebApplication.CreateBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
            builder.Services.AddAuthentication("ambient")
                .AddScheme<AuthenticationSchemeOptions, SchemeHandler>("ambient", _ => { })
                .AddScheme<AuthenticationSchemeOptions, SchemeHandler>("deployment-test", _ => { });
            await using var application = builder.Build();
            application.Use(async (http, next) =>
            {
                // Simulate a trusted terminator on this private test listener.
                if (http.Request.Headers["X-Test-Tls"] == "1") { http.Request.Scheme = "https"; }
                if (HttpMethods.IsPost(http.Request.Method) && http.Request.Path.Value?.EndsWith("/commit", StringComparison.Ordinal) == true)
                {
                    Interlocked.Increment(ref commitRequests);
                }
                await next(http);
            });
            application.UseAuthentication();
            application.Use(async (http, next) =>
            {
                if (!http.Request.Path.StartsWithSegments(prefix) &&
                    (await http.AuthenticateAsync("deployment-test")).Principal is { } machineCaller)
                {
                    http.User = machineCaller;
                }
                await next(http);
            });
            application.MapXRegistry(engine, new()
            {
                DeploymentReceiver = receiver,
                DeploymentPrincipalMapper = caller => caller.FindFirst(ClaimTypes.NameIdentifier)?.Value
            });
            application.MapHttpsDeployment(prefix, receiver, "deployment-test", caller =>
                caller.FindFirst(ClaimTypes.NameIdentifier)?.Value);
            application.MapHttpsDeployment("/bounded", bounded, "deployment-test", caller =>
                caller.FindFirst(ClaimTypes.NameIdentifier)?.Value);
            await application.StartAsync();
            var addresses = application.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!;
            var backend = new Uri(addresses.Addresses.Single());
            using var key = RSA.Create(2048);
            var certificateRequest = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256,
                RSASignaturePadding.Pkcs1);
            var names = new SubjectAlternativeNameBuilder();
            names.AddDnsName("localhost");
            certificateRequest.CertificateExtensions.Add(names.Build());
            using var certificate = certificateRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1),
                DateTimeOffset.UtcNow.AddHours(1));
            await using var tlsProxy = await TlsProxy.StartAsync(staging.FullName, backend, certificate, key);
            var tlsRoot = tlsProxy.Address;
            using var cleartext = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(10) };
            using var untrusted = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(10) };
            _ = await Assert.That(async () => await untrusted.GetAsync(new Uri(tlsRoot, prefix + "/limits")))
                .Throws<HttpRequestException>();
            using var client = CreateClient();

            _ = await Assert.That(async () => await client.GetAsync(new UriBuilder(tlsRoot) { Host = "127.0.0.1", Path = prefix + "/limits" }.Uri))
                .Throws<HttpRequestException>();

            var insecure = await Send(HttpMethod.Get, "/limits", tls: false);
            await Assert.That(insecure.Status).IsEqualTo(HttpStatusCode.Forbidden);
            var noAuth = await Send(HttpMethod.Post, "/stages", Json("not JSON"), authenticate: false);
            await Assert.That(noAuth.Status).IsEqualTo(HttpStatusCode.Unauthorized);
            var limits = await Send(HttpMethod.Get, "/limits");
            await Assert.That(limits.Json.GetProperty("profile").GetString()).IsEqualTo("https-deploy/1");
            var boundedLimits = await Send(HttpMethod.Get, "/bounded/limits", core: true);
            await Assert.That(boundedLimits.Status).IsEqualTo(HttpStatusCode.RequestEntityTooLarge);
            await Assert.That(boundedLimits.Json.GetRawText()).IsEqualTo("""{"error":{"code":"limit_exceeded"}}""");
            var advertised = await Send(HttpMethod.Get, "/capabilities", core: true);
            await Assert.That(advertised.Json.GetProperty("federationdeployment").GetProperty("profiles")[0].GetString())
                .IsEqualTo("https-deploy/1");
            await Assert.That(advertised.Json.GetProperty("available").GetProperty("entities").GetProperty("mutable").GetBoolean())
                .IsTrue();
            var deniedDiscovery = await Send(HttpMethod.Get, "/capabilities", authenticate: false, core: true);
            await Assert.That(deniedDiscovery.Json.TryGetProperty("federationdeployment", out _)).IsFalse();
            var offered = await Send(HttpMethod.Get, "/capabilitiesoffered", core: true);
            await Assert.That(offered.Json.TryGetProperty("federationdeployment", out _)).IsFalse();
            var inline = await Send(HttpMethod.Get, "/?inline=capabilities", core: true);
            await Assert.That(inline.Json.GetProperty("capabilities").GetProperty("federationdeployment").GetRawText())
                .IsEqualTo(advertised.Json.GetProperty("federationdeployment").GetRawText());
            await engine.ExecuteAsync(new(RegistryAction.Patch, RegistryPath.Parse("/capabilities"))
            {
                Metadata = RegistryJson.Parse("""
                    {"available":{"capabilities":{"mutable":true},"entities":{"mutable":false},"model":{"mutable":false}}}
                    """)
            }, new(Principal("administrator")));
            var readOnly = await Send(HttpMethod.Get, "/capabilities", core: true);
            await Assert.That(readOnly.Json.GetProperty("available").GetProperty("entities").GetProperty("mutable").GetBoolean())
                .IsFalse();
            await Assert.That(readOnly.Json.TryGetProperty("federationdeployment", out _)).IsFalse();
            await engine.ExecuteAsync(new(RegistryAction.Patch, RegistryPath.Parse("/capabilities"))
            {
                Metadata = RegistryJson.Parse("""{"available":null}""")
            }, new(Principal("administrator")));
            var inspection = await Send(HttpMethod.Post, "/inspect-target", Json($$"""{"target":"{{target}}","fields":["name"]}"""));
            await Assert.That(inspection.Json.GetProperty("state").GetString()).IsEqualTo("resource_absent");
            var token = inspection.Json.GetProperty("token").GetString();
            byte[] expected = [0xff, 0x00, 0x0a];
            var digest = "sha256:" + Convert.ToHexString(SHA256.HashData(expected)).ToLowerInvariant();
            var started = await Send(HttpMethod.Post, "/stages", Json($$$"""
                {"target":"{{{target}}}","mode":"create","descriptor":{"size":"3","digest":"{{{digest}}}","contenttype":"application/octet-stream"} }
                """));
            await Assert.That(started.Status).IsEqualTo(HttpStatusCode.OK);
            var stage = started.Json.GetProperty("stage").GetString();
            var tooLarge = await Send(HttpMethod.Post, $"/stages/{stage}/chunks?offset=0", Chunk(expected));
            await Assert.That(tooLarge.Status).IsEqualTo(HttpStatusCode.RequestEntityTooLarge);
            var wrongSuffix = await Send(HttpMethod.Post, $"/stages/{stage}/chunks?offset=%2530", Chunk(expected[..2]));
            await Assert.That(wrongSuffix.Status).IsEqualTo(HttpStatusCode.BadRequest);
            await Assert.That((await Send(HttpMethod.Post, $"/stages/{stage}/chunks?offset=%30", Chunk(expected[..2])))
                .Json.GetProperty("nextOffset").GetString()).IsEqualTo("2");
            await Assert.That((await Send(HttpMethod.Post, $"/stages/{stage}/chunks?offset=2", Chunk(expected[2..])))
                .Json.GetProperty("nextOffset").GetString()).IsEqualTo("3");
            var commit = await Send(HttpMethod.Post, $"/stages/{stage}/commit",
                Json($$"""{"token":"{{token}}","metadata":{"name":"over HTTPS"} }"""));
            await Assert.That(commit.Status).IsEqualTo(HttpStatusCode.Created);
            await Assert.That(commit.Json.GetProperty("descriptor").GetProperty("digest").GetString()).IsEqualTo(digest);
            var read = await engine.ExecuteAsync(new(RegistryAction.Read, RegistryPath.Parse(target)), new(Principal("alice")));
            await using var stream = read.Document!.OpenRead();
            var bytes = new byte[3];
            await stream.ReadExactlyAsync(bytes);
            await Assert.That(Convert.ToHexString(bytes)).IsEqualTo(Convert.ToHexString(expected));

            var recoveryPath = RegistryPath.Parse("/gs/g/rs/recovery/versions/v");
            var journal = staging.CreateSubdirectory("journal").FullName;
            var entry = new Uri(tlsRoot, prefix);
            var projection = new RegistryEngine(engineOptions, new HttpTests.ReadOnlyProjectionPersistence(persistence),
                new AllowPolicy());
            var exported = await projection.ExecuteAsync(new(RegistryAction.Read, RegistryPath.Parse("/export")),
                new(Principal("administrator")));
            var snapshot = await HttpTests.CreateOpenedSnapshot(exported.Metadata!.RootElement.GetRawText(), target, expected);
            var authorizationChecks = 0;
            var mapping = await HttpsDeploymentMapping.FromPublicationAsync(snapshot, RegistryPath.Parse(target), recoveryPath,
                "recovery", ["name"], (record, source, destination, _) =>
                {
                    Interlocked.Increment(ref authorizationChecks);
                    return ValueTask.FromResult(record.Snapshot.Digest == snapshot.OpenRecord.Snapshot.Digest &&
                        source.ToXid() == target && destination.ToXid() == recoveryPath.ToXid());
                }, continuityVerified: true, independentlyNew: true);
            var beforeLostReply = Volatile.Read(ref commitRequests);
            using (var sender = CreateSender(commitReplyFault))
            {
                var unresolved = (await sender.RunAsync([mapping])).Items.Single();
                await Assert.That(unresolved.Status).IsEqualTo(HttpsDeploymentSyncStatus.Unresolved);
                await Assert.That(unresolved.Write).IsNull();
                if (commitReplyFault != "drop")
                {
                    var invalid = unresolved.Failure?.InnerException as RegistryException;
                    await Assert.That(invalid?.Diagnostic.Code).IsEqualTo("invalid_deployment_exchange");
                    await Assert.That(invalid?.Diagnostic.Message)
                        .Contains(commitReplyFault == "range" ? "byte-range" : "Content-Type");
                }
                else
                {
                    await Assert.That(unresolved.Failure?.InnerException is HttpRequestException or IOException).IsTrue();
                }
            }
            await Assert.That(Volatile.Read(ref commitRequests)).IsEqualTo(beforeLostReply + 1);
            await Assert.That(Volatile.Read(ref authorizationChecks)).IsGreaterThan(1);
            var published = await engine.ExecuteAsync(new(RegistryAction.Read, recoveryPath), new(Principal("alice")));
            await Assert.That(published.Metadata!.RootElement.GetProperty("name").GetString()).IsEqualTo("over HTTPS");
            await using var publishedStream = published.Document!.OpenRead();
            using var publishedBytes = new MemoryStream();
            await publishedStream.CopyToAsync(publishedBytes);
            await Assert.That(publishedBytes.ToArray().SequenceEqual(expected)).IsTrue();

            using (var recoveredSender = CreateSender(null))
            {
                var recovered = (await recoveredSender.RunAsync([mapping])).Items.Single();
                await Assert.That(recovered.Status).IsEqualTo(HttpsDeploymentSyncStatus.Converged);
                await Assert.That(recovered.Write).IsNull();
            }
            await Assert.That(Volatile.Read(ref commitRequests)).IsEqualTo(beforeLostReply + 1);

            await Assert.That(await receiver.RevokeGrantAsync(grant)).IsTrue();
            await Assert.That((await Send(HttpMethod.Get, "/limits")).Status).IsEqualTo(HttpStatusCode.Forbidden);
            var revokedDiscovery = await Send(HttpMethod.Get, "/capabilities", core: true);
            await Assert.That(revokedDiscovery.Json.TryGetProperty("federationdeployment", out _)).IsFalse();

            HttpClient CreateClient() => new(new HttpClientHandler
            {
                AllowAutoRedirect = false,
                ServerCertificateCustomValidationCallback = (_, peer, _, errors) =>
                    peer is not null && peer.RawData.AsSpan().SequenceEqual(certificate.RawData) &&
                    (errors & ~SslPolicyErrors.RemoteCertificateChainErrors) == SslPolicyErrors.None
            })
            { Timeout = TimeSpan.FromSeconds(10) };

            HttpsDeploymentSender CreateSender(string? replyFault) => new(() =>
            {
                var transport = CreateClient();
                if (replyFault is not null) { transport.DefaultRequestHeaders.Add("X-Test-Commit-Reply-Fault", replyFault); }
                return new(entry, new AuthenticationHeaderValue("Bearer", "test-token"),
                    new RegistryJsonLimits { MaxBytes = 4096 }, 2, TimeSpan.FromSeconds(10), transport);
            }, journal, grant.Generation, static (_, left, right) => left.GetRawText() == right.GetRawText());

            async Task<(HttpStatusCode Status, JsonElement Json)> Send(HttpMethod method, string path, HttpContent? body = null,
                bool authenticate = true, bool tls = true, bool core = false)
            {
                var address = new Uri((tls ? tlsRoot : backend).AbsoluteUri.TrimEnd('/') + (core ? "" : prefix) + path,
                    new UriCreationOptions { DangerousDisablePathAndQueryCanonicalization = true });
                using var request = new HttpRequestMessage(method, address) { Content = body };
                if (authenticate) { request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "test-token"); }
                using var response = await (tls ? client : cleartext).SendAsync(request);
                await Assert.That(response.Headers.CacheControl?.NoStore).IsTrue();
                return (response.StatusCode, RegistryJson.Parse(await response.Content.ReadAsByteArrayAsync()).RootElement);
            }
        }
        finally
        {
            staging.Delete(recursive: true);
        }
    }

    // On Windows Schannel cannot serve the ephemeral key; use the repository's Python prerequisite.
    internal sealed class TlsProxy(Process process) : IAsyncDisposable
    {
        internal Uri Address { get; private set; } = null!;

        internal static async Task<TlsProxy> StartAsync(string directory, Uri backend, X509Certificate2 certificate, RSA key)
        {
            var certificatePath = Path.Combine(directory, "certificate.pem");
            var keyPath = Path.Combine(directory, "key.pem");
            await File.WriteAllTextAsync(certificatePath, certificate.ExportCertificatePem());
            await File.WriteAllTextAsync(keyPath, key.ExportPkcs8PrivateKeyPem());
            var start = new ProcessStartInfo("python")
            {
                RedirectStandardOutput = true,
                RedirectStandardInput = true,
                UseShellExecute = false
            };
            foreach (var argument in new[] { "-u", "-c", ProxySource, certificatePath, keyPath, backend.Port.ToString(CultureInfo.InvariantCulture) })
            {
                start.ArgumentList.Add(argument);
            }
            var proxy = new TlsProxy(Process.Start(start) ?? throw new InvalidOperationException("The private TLS proxy did not start."));
            try
            {
                var port = await proxy.ReadPortAsync();
                proxy.Address = new Uri($"https://localhost:{port}");
                return proxy;
            }
            catch
            {
                await proxy.DisposeAsync();
                throw;
            }
        }

        private async Task<int> ReadPortAsync() => int.Parse(
            await process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10)) ??
                throw new InvalidOperationException("The private TLS proxy exited before listening."), CultureInfo.InvariantCulture);

        public async ValueTask DisposeAsync()
        {
            using (process)
            {
                if (process.HasExited) { return; }
                process.StandardInput.Close();
                try
                {
                    await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
                }
                catch (TimeoutException)
                {
                    process.Kill();
                    await process.WaitForExitAsync();
                    throw;
                }
            }
        }

        private const string ProxySource = """
            import http.client
            import http.server
            import ssl
            import sys
            import threading

            class Handler(http.server.BaseHTTPRequestHandler):
                def log_message(self, format, *args):
                    pass

                def handle(self):
                    try:
                        super().handle()
                    except ssl.SSLError as error:
                        if error.reason not in ("TLSV1_ALERT_UNKNOWN_CA", "SSLV3_ALERT_CERTIFICATE_UNKNOWN"):
                            raise

                def forward(self):
                    headers = {k: v for k, v in self.headers.items()
                               if k.lower() not in ("connection", "transfer-encoding", "x-test-tls", "x-test-commit-reply-fault")}
                    headers["X-Test-Tls"] = "1"
                    headers["Connection"] = "close"
                    length = int(self.headers.get("Content-Length", "0"))
                    upstream = http.client.HTTPConnection("127.0.0.1", int(sys.argv[3]), timeout=10)
                    try:
                        upstream.request(self.command, self.path, self.rfile.read(length) if length else None, headers)
                        response = upstream.getresponse()
                        data = response.read()
                        fault = (self.headers.get("X-Test-Commit-Reply-Fault")
                                 if self.command == "POST" and self.path.endswith("/commit")
                                 and response.status == 201 else None)
                        if fault == "drop":
                            self.close_connection = True
                            return
                        self.send_response_only(response.status)
                        for k, v in response.getheaders():
                            if k.lower() not in ("connection", "transfer-encoding", "content-length"):
                                self.send_header(k, v)
                        if fault == "range":
                            self.send_header("Content-Range", f"bytes 0-{len(data) - 1}/{len(data) + 1}")
                        if fault == "duplicate-content-type":
                            self.send_header("Content-Type", "application/json")
                        self.send_header("Content-Length", str(len(data)))
                        self.send_header("Connection", "close")
                        self.end_headers()
                        self.wfile.write(data)
                    finally:
                        upstream.close()

                do_GET = forward
                do_POST = forward
                do_PATCH = forward
                do_DELETE = forward

            server = http.server.ThreadingHTTPServer(("127.0.0.1", 0), Handler)
            context = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
            context.minimum_version = ssl.TLSVersion.TLSv1_2
            context.load_cert_chain(sys.argv[1], sys.argv[2])
            server.socket = context.wrap_socket(server.socket, server_side=True)
            def stop():
                sys.stdin.read()
                server.shutdown()
            threading.Thread(target=stop, daemon=True).start()
            print(server.server_port, flush=True)
            server.serve_forever()
            server.server_close()
            """;
    }

    private static StringContent Json(string text) => new(text, Encoding.UTF8, "application/json");
    private static ByteArrayContent Chunk(byte[] bytes)
    {
        var content = new ByteArrayContent(bytes);
        content.Headers.ContentType = new("application/octet-stream");
        return content;
    }

    private static ClaimsPrincipal Principal(string name) =>
        new(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, name)], "test"));

    private sealed class SchemeHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var identity = Scheme.Name == "ambient" ? "ambient-user" :
                Request.Headers.Authorization == "Bearer test-token" ? "alice" : null;
            return Task.FromResult(identity is null ? AuthenticateResult.NoResult() :
                AuthenticateResult.Success(new AuthenticationTicket(Principal(identity), Scheme.Name)));
        }
    }

    private sealed class AllowPolicy : IRegistryAuthorizationPolicy
    {
        public ValueTask<bool> AuthorizeAsync(ClaimsPrincipal caller, RegistryAccess access, RegistryPath path,
            CancellationToken cancellationToken = default) => ValueTask.FromResult(true);
    }
}
