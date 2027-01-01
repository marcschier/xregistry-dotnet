// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using TUnit.Assertions;
using TUnit.Core;
using XRegistry.Models;
using XRegistry.Validation;

namespace XRegistry.Federation.Tests;

public class ApiRegistryDocumentAcquirerTests
{
    [Test]
    [Arguments("https://api.example/", "https://auth.example/authorize", true)]
    [Arguments("https://registry.example/", "https://auth.example/authorize", false)]
    [Arguments("https://api.example/", "https://api.example/authorize", false)]
    public async Task ApiAdmissionChecksServiceAndAuthorizationAddressesIndependently(
        string server, string authorization, bool accepted)
    {
        var source = new Source
        {
            InputBytes = Encoding.UTF8.GetBytes($$$$$"""
                {"openapi":"3.1.0","info":{"title":"Plant","version":"1"},"paths":{},
                 "servers":[{"url":"{{{{{server}}}}}"}],"components":{"securitySchemes":{"Auth":{
                   "type":"oauth2","flows":{"implicit":{"authorizationUrl":"{{{{{authorization}}}}}","scopes":{}}}
                 }}}}
                """)
        };
        var calls = 0;
        var budget = new FederationReadBudget
        {
            AcceptApiDocument = (candidate, token) =>
            {
                token.ThrowIfCancellationRequested();
                calls++;
                using var stream = candidate.Document.OpenRead();
                using var parsed = JsonDocument.Parse(stream);
                var root = parsed.RootElement;
                var flow = root.GetProperty("components").GetProperty("securitySchemes").GetProperty("Auth")
                    .GetProperty("flows").GetProperty("implicit");
                return candidate.VersionXid == Source.Path &&
                    root.GetProperty("servers")[0].GetProperty("url").ValueEquals("https://api.example/") &&
                    flow.GetProperty("authorizationUrl").ValueEquals("https://auth.example/authorize");
            }
        };
        ValueTask<ApiAcquiredDocument> Acquire() => ApiRegistryDocumentAcquirer.AcquireDefaultAsync(
            source, "/apigroups/g/apis/a", budget, (_, _) => throw new InvalidOperationException("Unexpected retrieval."));
        if (accepted)
        {
            await Assert.That((await Acquire()).VersionXid).IsEqualTo(Source.Path);
        }
        else
        {
            await Check.Error(async () => await Acquire(), FederationErrorCode.PolicyDenied);
        }
        await Assert.That(calls).IsEqualTo(1);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ExternalApiAcquisitionRequiresExplicitAuthorityAndPreservesTheEffectiveOrigin(bool relative)
    {
        var source = ExternalSource(relative);
        var budget = new FederationReadBudget();
        var calls = new List<Uri>();
        var bytes = Source.Bytes;
        var acquired = await ApiRegistryDocumentAcquirer.AcquireAsync(source, Source.Path, budget,
            resolveExternal: (uri, token) =>
            {
                token.ThrowIfCancellationRequested();
                calls.Add(uri);
                return ValueTask.FromResult<FederationDocument?>(new(bytes, "application/json",
                    "https://native.example/api/", "https://effective.example/contracts/api.json"));
            });
        await Assert.That(calls.Count).IsEqualTo(1);
        await Assert.That(calls[0].AbsoluteUri).IsEqualTo("https://external.example/contracts/api.json");
        await Assert.That(acquired.VersionXid).IsEqualTo(Source.Path);
        await Assert.That(acquired.Context).IsEqualTo(source.Context);
        await Assert.That(acquired.Document.Base).IsEqualTo("https://native.example/api/");
        await Assert.That(acquired.Document.Origin).IsEqualTo("https://effective.example/contracts/api.json");
        await Assert.That(acquired.ContentDigest).IsEqualTo(
            "sha256:" + Convert.ToHexString(SHA256.HashData(Source.Bytes)).ToLowerInvariant());
        await Assert.That(budget.Requests).IsEqualTo(4L);
        await Assert.That(budget.ObjectsRead).IsEqualTo(4L);
        Array.Fill(bytes, (byte)'!');
        using var retained = acquired.Document.OpenRead();
        using var memory = new MemoryStream();
        await retained.CopyToAsync(memory);
        await Assert.That(memory.ToArray().SequenceEqual(Source.Bytes)).IsTrue();
    }

    [Test]
    [Arguments("/root/api.json", "https://external.example/root/api.json")]
    [Arguments("//mirror.example/contracts/api.json", "https://mirror.example/contracts/api.json")]
    [Arguments("//mirror.example/contracts/../api.json", "https://mirror.example/api.json")]
    [Arguments("//[::1]:8080/contracts/api.json", "https://[::1]:8080/contracts/api.json")]
    [Arguments("../other.json", "https://external.example/other.json")]
    [Arguments("api.json?part=%25", "https://external.example/contracts/api.json?part=%25")]
    public async Task ExternalApiReferencesResolveAgainstTheCapturedBaseBeforeAuthorizedDispatch(
        string reference, string expectedUri)
    {
        var source = ExternalSource(relative: true);
        source.Metadata["apiurl"] = reference;
        source.External["uri"] = reference;
        var calls = new List<Uri>();

        var acquired = await ApiRegistryDocumentAcquirer.AcquireAsync(source, Source.Path,
            resolveExternal: (uri, token) =>
            {
                token.ThrowIfCancellationRequested();
                calls.Add(uri);
                return ValueTask.FromResult<FederationDocument?>(new(Source.Bytes, "application/json",
                    documentOrigin: "https://effective.example/api.json"));
            });

        await Assert.That(calls.Count).IsEqualTo(1);
        await Assert.That(calls[0].AbsoluteUri).IsEqualTo(expectedUri);
        await Assert.That(acquired.VersionXid).IsEqualTo(Source.Path);
    }

    [Test]
    [Arguments("https://127.1/api.json")]
    [Arguments("https://2130706433/api.json")]
    [Arguments("https://0x7f000001/api.json")]
    [Arguments("https://0177.0.0.1/api.json")]
    [Arguments("//127.1/api.json")]
    [Arguments("//0x7f000001/api.json")]
    public async Task ExternalApiNumericRegisteredNamesDoNotReachTheResolverAsDifferentIpv4Hosts(string reference)
    {
        var absolute = reference.StartsWith("//", StringComparison.Ordinal) ? "https:" + reference : reference;
        var parsed = new Uri(absolute);
        await Assert.That(parsed.HostNameType).IsEqualTo(UriHostNameType.IPv4);
        await Assert.That(parsed.Host).IsEqualTo("127.0.0.1");

        var source = ExternalSource(relative: true);
        source.Metadata["apiurl"] = reference;
        source.External["uri"] = reference;
        var calls = 0;
        var error = await Assert.That(async () =>
            await ApiRegistryDocumentAcquirer.AcquireAsync(source, Source.Path, resolveExternal: (_, _) =>
            {
                calls++;
                return ValueTask.FromResult<FederationDocument?>(null);
            })).Throws<FederationException>() ?? throw new InvalidOperationException("Expected host identity rejection.");

        await Assert.That(error.Code).IsEqualTo(FederationErrorCode.UnsupportedOperation);
        await Assert.That(calls).IsEqualTo(0);
    }

    [Test]
    [Arguments("https://127.1/contracts/entry.json")]
    [Arguments("https://0x7f000001/contracts/entry.json")]
    public async Task ExternalApiRelativeReferencesRejectReinterpretedCapturedBaseHosts(string documentBase)
    {
        var source = ExternalSource(relative: true);
        source.External["base"] = documentBase;
        var calls = 0;
        var error = await Assert.That(async () =>
            await ApiRegistryDocumentAcquirer.AcquireAsync(source, Source.Path, resolveExternal: (_, _) =>
            {
                calls++;
                return ValueTask.FromResult<FederationDocument?>(null);
            })).Throws<FederationException>() ?? throw new InvalidOperationException("Expected base host identity rejection.");

        await Assert.That(error.Code).IsEqualTo(FederationErrorCode.UnsupportedOperation);
        await Assert.That(calls).IsEqualTo(0);
    }

    [Test]
    [Arguments("https://127.0.0.1/api.json", "https://127.0.0.1/api.json")]
    [Arguments("//127.0.0.1/api.json", "https://127.0.0.1/api.json")]
    [Arguments("https://127.1.example/api.json", "https://127.1.example/api.json")]
    public async Task ExternalApiCanonicalIpv4AndOrdinaryRegisteredNamesRemainAvailable(
        string reference, string expected)
    {
        var source = ExternalSource(relative: true);
        source.Metadata["apiurl"] = reference;
        source.External["uri"] = reference;
        Uri? dispatched = null;
        await ApiRegistryDocumentAcquirer.AcquireAsync(source, Source.Path, resolveExternal: (uri, _) =>
        {
            dispatched = uri;
            return ValueTask.FromResult<FederationDocument?>(new(Source.Bytes, "application/json",
                documentOrigin: "https://effective.example/api.json"));
        });

        await Assert.That(dispatched).IsNotNull();
        await Assert.That(dispatched!.AbsoluteUri).IsEqualTo(expected);
    }

    [Test]
    [Arguments("https://mirror.example/api.json")]
    [Arguments("//mirror.example/api.json")]
    public async Task ExternalApiAbsoluteAndNetworkPathReferencesDoNotUseTheCapturedBaseHost(string reference)
    {
        var source = ExternalSource(relative: true);
        source.Metadata["apiurl"] = reference;
        source.External["uri"] = reference;
        source.External["base"] = "https://127.1/contracts/entry.json";
        Uri? dispatched = null;
        await ApiRegistryDocumentAcquirer.AcquireAsync(source, Source.Path, resolveExternal: (uri, _) =>
        {
            dispatched = uri;
            return ValueTask.FromResult<FederationDocument?>(new(Source.Bytes, "application/json",
                documentOrigin: "https://effective.example/api.json"));
        });

        await Assert.That(dispatched).IsNotNull();
        await Assert.That(dispatched!.AbsoluteUri).IsEqualTo("https://mirror.example/api.json");
    }

    [Test]
    [Arguments("https://127.1/api.json")]
    [Arguments("https://0x7f000001/api.json")]
    public async Task ExternalApiResolverCannotReportAnOriginWithAReinterpretedNumericHost(string origin)
    {
        var calls = 0;
        var error = await Assert.That(async () =>
            await ApiRegistryDocumentAcquirer.AcquireAsync(ExternalSource(), Source.Path,
                resolveExternal: (_, _) =>
                {
                    calls++;
                    return ValueTask.FromResult<FederationDocument?>(new(Source.Bytes, "application/json",
                        documentOrigin: origin));
                })).Throws<FederationException>() ?? throw new InvalidOperationException("Expected origin host identity rejection.");

        await Assert.That(error.Code).IsEqualTo(FederationErrorCode.UnsupportedOperation);
        await Assert.That(calls).IsEqualTo(1);
    }

    [Test]
    public async Task ExternalApiResolutionPreservesTheCapturedScopedBaseIdentity()
    {
        var source = ExternalSource(relative: true);
        source.Metadata["apiurl"] = "?revision=2";
        source.External["uri"] = "?revision=2";
        source.External["base"] = "http://[fe80::1%251]/api/model.json?revision=1";
        Uri? dispatched = null;

        await ApiRegistryDocumentAcquirer.AcquireAsync(source, Source.Path,
            resolveExternal: (uri, _) =>
            {
                dispatched = uri;
                return ValueTask.FromResult<FederationDocument?>(new(Source.Bytes, "application/json",
                    documentOrigin: "https://effective.example/api.json"));
            });

        await Assert.That(dispatched).IsNotNull();
        await Assert.That(dispatched!.GetComponents(UriComponents.SerializationInfoString, UriFormat.UriEscaped))
            .IsEqualTo("http://[fe80::1%251]/api/model.json?revision=2");
    }

    [Test]
    [Arguments("https://[v1.a:~]/contracts/")]
    [Arguments("https://external.example:65536/contracts/")]
    public async Task NetworkPathReferencesUseTheCapturedBaseSchemeWithoutRepresentingItsAuthority(string documentBase)
    {
        var source = ExternalSource(relative: true);
        source.Metadata["apiurl"] = "//mirror.example/api.json";
        source.External["uri"] = "//mirror.example/api.json";
        source.External["base"] = documentBase;
        Uri? dispatched = null;

        await ApiRegistryDocumentAcquirer.AcquireAsync(source, Source.Path,
            resolveExternal: (uri, _) =>
            {
                dispatched = uri;
                return ValueTask.FromResult<FederationDocument?>(new(Source.Bytes, "application/json",
                    documentOrigin: "https://effective.example/api.json"));
            });

        await Assert.That(dispatched).IsNotNull();
        await Assert.That(dispatched!.AbsoluteUri).IsEqualTo("https://mirror.example/api.json");
    }

    [Test]
    [Arguments("https://[v1.a:~]/contracts/", FederationErrorCode.UnsupportedOperation)]
    [Arguments("https://external.example:65536/contracts/", FederationErrorCode.UnsupportedOperation)]
    [Arguments("relative/contracts/", FederationErrorCode.InvalidPackage)]
    [Arguments("https://user@external.example/contracts/", FederationErrorCode.PolicyDenied)]
    [Arguments("https://external.example:port/contracts/", FederationErrorCode.InvalidPackage)]
    public async Task UnusableExternalApiBasesNeverReachTheResolver(string documentBase, FederationErrorCode expected)
    {
        var source = ExternalSource(relative: true);
        source.Metadata["apiurl"] = "api.json";
        source.External["uri"] = "api.json";
        source.External["base"] = documentBase;
        var calls = 0;

        var error = await Assert.That(async () =>
            await ApiRegistryDocumentAcquirer.AcquireAsync(source, Source.Path, resolveExternal: (_, _) =>
            {
                calls++;
                return ValueTask.FromResult<FederationDocument?>(null);
            })).Throws<FederationException>() ?? throw new InvalidOperationException("Expected base rejection.");

        await Assert.That(error.Code).IsEqualTo(expected);
        await Assert.That(calls).IsEqualTo(0);
    }

    [Test]
    [Arguments("relative/contracts/", FederationErrorCode.InvalidPackage)]
    [Arguments("https://user@external.example/contracts/", FederationErrorCode.PolicyDenied)]
    [Arguments("https://external.example:port/contracts/", FederationErrorCode.InvalidPackage)]
    public async Task InvalidOptionalBaseIsRejectedEvenForAbsoluteExternalApiUrls(
        string documentBase, FederationErrorCode expected)
    {
        var source = ExternalSource();
        source.External["base"] = documentBase;
        var calls = 0;

        var error = await Assert.That(async () =>
            await ApiRegistryDocumentAcquirer.AcquireAsync(source, Source.Path, resolveExternal: (_, _) =>
            {
                calls++;
                return ValueTask.FromResult<FederationDocument?>(null);
            })).Throws<FederationException>() ?? throw new InvalidOperationException("Expected base rejection.");

        await Assert.That(error.Code).IsEqualTo(expected);
        await Assert.That(calls).IsEqualTo(0);
    }

    [Test]
    public async Task AbsoluteExternalApiUrlDoesNotRequireItsOptionalBaseToBeRuntimeRepresentable()
    {
        var source = ExternalSource();
        source.External["base"] = "https://[v1.a:~]/contracts/";
        Uri? dispatched = null;

        await ApiRegistryDocumentAcquirer.AcquireAsync(source, Source.Path,
            resolveExternal: (uri, _) =>
            {
                dispatched = uri;
                return ValueTask.FromResult<FederationDocument?>(new(Source.Bytes, "application/json",
                    documentOrigin: "https://effective.example/api.json"));
            });

        await Assert.That(dispatched).IsNotNull();
        await Assert.That(dispatched!.AbsoluteUri).IsEqualTo("https://external.example/contracts/api.json");
    }

    [Test]
    [Arguments("//documents.example:port/api.json", FederationErrorCode.InvalidPackage)]
    [Arguments("//[v1.]/api.json", FederationErrorCode.InvalidPackage)]
    [Arguments("//user@documents.example/api.json", FederationErrorCode.PolicyDenied)]
    [Arguments("https://user@documents.example/api.json", FederationErrorCode.PolicyDenied)]
    [Arguments("https://documents.example:65536/api.json", FederationErrorCode.UnsupportedOperation)]
    [Arguments("//documents.example:65536/api.json", FederationErrorCode.UnsupportedOperation)]
    [Arguments("/contracts/api.json#section", FederationErrorCode.InvalidPackage)]
    public async Task InvalidOrUnrepresentableExternalApiUrlsNeverReachTheResolver(
        string reference, FederationErrorCode expected)
    {
        var source = ExternalSource(relative: true);
        source.Metadata["apiurl"] = reference;
        source.External["uri"] = reference;
        var calls = 0;

        var error = await Assert.That(async () =>
            await ApiRegistryDocumentAcquirer.AcquireAsync(source, Source.Path, resolveExternal: (_, _) =>
            {
                calls++;
                return ValueTask.FromResult<FederationDocument?>(null);
            })).Throws<FederationException>() ?? throw new InvalidOperationException("Expected URL rejection.");

        await Assert.That(error.Code).IsEqualTo(expected);
        await Assert.That(calls).IsEqualTo(0);
    }

    [Test]
    [Arguments("/contracts/api.json")]
    [Arguments("//documents.example/api.json")]
    public async Task ExternalApiRelativeReferencesRequireADeclaredBaseBeforeDispatch(string reference)
    {
        var source = ExternalSource(relative: true);
        source.Metadata["apiurl"] = reference;
        source.External["uri"] = reference;
        source.External.Remove("base");
        var calls = 0;

        var error = await Assert.That(async () =>
            await ApiRegistryDocumentAcquirer.AcquireAsync(source, Source.Path, resolveExternal: (_, _) =>
            {
                calls++;
                return ValueTask.FromResult<FederationDocument?>(null);
            })).Throws<FederationException>() ?? throw new InvalidOperationException("Expected a missing base rejection.");

        await Assert.That(error.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That(calls).IsEqualTo(0);
    }

    [Test]
    [Arguments(false, "exact")]
    [Arguments(false, "empty")]
    [Arguments(false, "wrong-size")]
    [Arguments(false, "wrong-hash")]
    [Arguments(false, "changed-bytes")]
    [Arguments(true, "exact")]
    [Arguments(true, "empty")]
    [Arguments(true, "wrong-size")]
    [Arguments(true, "wrong-hash")]
    [Arguments(true, "changed-bytes")]
    [Arguments(false, "oci-exact")]
    [Arguments(false, "oci-changed")]
    public async Task ExternalApiAcquisitionChecksTheCapturedSizeAndSha256(bool useDefault, string change)
    {
        var source = ExternalSource();
        var expected = change == "empty" ? Array.Empty<byte>() : Source.Bytes;
        source.External["size"] = expected.Length + (change == "wrong-size" ? 1 : 0);
        source.External["sha256"] = change == "wrong-hash"
            ? new string('0', 64) : Convert.ToHexString(SHA256.HashData(expected)).ToLowerInvariant();
        var supplied = (byte[])expected.Clone();
        if (change is "oci-exact" or "oci-changed")
        {
            source.External["digest"] = "sha256:" + source.External["sha256"]!.GetValue<string>();
            source.External.Remove("sha256");
        }
        if (change is "changed-bytes" or "oci-changed") { supplied[0] ^= 1; }
        var calls = 0;
        ValueTask<FederationDocument?> Resolve(Uri uri, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            calls++;
            return ValueTask.FromResult<FederationDocument?>(new(supplied, "application/json",
                documentOrigin: change == "wrong-size" ? null : uri.AbsoluteUri));
        }
        ValueTask<ApiAcquiredDocument> Acquire() => useDefault
            ? ApiRegistryDocumentAcquirer.AcquireDefaultAsync(source, "/apigroups/g/apis/a", resolveExternal: Resolve)
            : ApiRegistryDocumentAcquirer.AcquireAsync(source, Source.Path, resolveExternal: Resolve);

        if (change is "exact" or "empty" or "oci-exact")
        {
            var result = await Acquire();
            await Assert.That(result.VersionXid).IsEqualTo(Source.Path);
            await Assert.That(result.Document.Length).IsEqualTo((long)expected.Length);
            await Assert.That(result.ContentDigest).IsEqualTo(
                "sha256:" + Convert.ToHexString(SHA256.HashData(expected)).ToLowerInvariant());
            await using var stream = result.Document.OpenRead();
            using var bytes = new MemoryStream();
            await stream.CopyToAsync(bytes);
            await Assert.That(bytes.ToArray().SequenceEqual(expected)).IsTrue();
            await Assert.That(source.Reads.Count).IsEqualTo(useDefault ? 5 : 3);
        }
        else
        {
            var error = await Assert.That(async () => await Acquire()).Throws<FederationException>()
                ?? throw new InvalidOperationException("Expected external integrity rejection.");
            await Assert.That(error.Code).IsEqualTo(FederationErrorCode.IntegrityError);
            await Assert.That(source.Reads.Count).IsEqualTo(useDefault ? 3 : 2);
        }
        await Assert.That(calls).IsEqualTo(1);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ExternalApiAcquisitionRequiresAnObjectSlotBeforeCallingTheResolver(bool pinned)
    {
        var source = ExternalSource();
        if (pinned)
        {
            source.External["size"] = Source.Bytes.Length;
            source.External["sha256"] = Convert.ToHexString(SHA256.HashData(Source.Bytes)).ToLowerInvariant();
        }
        var budget = new FederationReadBudget(new(maxObjects: 2));
        var calls = 0;
        var failure = await Assert.That(async () => await ApiRegistryDocumentAcquirer.AcquireAsync(source, Source.Path,
            budget, (uri, _) =>
            {
                calls++;
                return ValueTask.FromResult<FederationDocument?>(new(Source.Bytes, "application/json", documentOrigin: uri.AbsoluteUri));
            })).Throws<FederationException>();
        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        await Assert.That(calls).IsEqualTo(0);
        await Assert.That(budget.ObjectsRead).IsEqualTo(2L);
        await Assert.That(budget.Requests).IsEqualTo(2L);
    }

    [Test]
    [Arguments("missing-size", FederationErrorCode.InvalidPackage)]
    [Arguments("missing-hash", FederationErrorCode.InvalidPackage)]
    [Arguments("negative-size", FederationErrorCode.InvalidPackage)]
    [Arguments("fractional-size", FederationErrorCode.InvalidPackage)]
    [Arguments("string-size", FederationErrorCode.InvalidPackage)]
    [Arguments("oversized", FederationErrorCode.LimitExceeded)]
    [Arguments("aggregate-budget", FederationErrorCode.LimitExceeded)]
    [Arguments("short-hash", FederationErrorCode.InvalidPackage)]
    [Arguments("uppercase-hash", FederationErrorCode.InvalidPackage)]
    [Arguments("mixed-digests", FederationErrorCode.InvalidPackage)]
    [Arguments("wrong-prefix", FederationErrorCode.InvalidPackage)]
    [Arguments("digest-only", FederationErrorCode.InvalidPackage)]
    public async Task ExternalApiIntegrityDescriptorsAreValidatedBeforeResolverDispatch(string change, FederationErrorCode code)
    {
        var source = ExternalSource();
        source.External["size"] = Source.Bytes.Length;
        source.External["sha256"] = Convert.ToHexString(SHA256.HashData(Source.Bytes)).ToLowerInvariant();
        switch (change)
        {
            case "missing-size": source.External.Remove("size"); break;
            case "missing-hash": source.External.Remove("sha256"); break;
            case "negative-size": source.External["size"] = -1; break;
            case "fractional-size": source.External["size"] = 1.5; break;
            case "string-size": source.External["size"] = "1"; break;
            case "oversized": source.External["size"] = long.MaxValue; break;
            case "aggregate-budget": source.External["size"] = 8192; break;
            case "short-hash": source.External["sha256"] = "1234"; break;
            case "uppercase-hash": source.External["sha256"] = new string('A', 64); break;
            case "mixed-digests": source.External["digest"] = "sha256:" + new string('0', 64); break;
            case "wrong-prefix":
            case "digest-only":
                source.External.Remove("sha256");
                if (change == "digest-only") { source.External.Remove("size"); }
                source.External["digest"] = (change == "wrong-prefix" ? "sha512:" : "sha256:") + new string('0', 64);
                break;
        }
        var budget = change == "aggregate-budget" ? new FederationReadBudget(new(maxTotalBytes: 4096)) : null;
        var calls = 0;
        var error = await Assert.That(async () =>
            await ApiRegistryDocumentAcquirer.AcquireAsync(source, Source.Path, budget, resolveExternal: (_, _) =>
            {
                calls++;
                return ValueTask.FromResult<FederationDocument?>(null);
            })).Throws<FederationException>() ?? throw new InvalidOperationException("Expected integrity descriptor rejection.");
        await Assert.That(error.Code).IsEqualTo(code);
        await Assert.That(calls).IsEqualTo(0);
        await Assert.That(source.Reads.Count).IsEqualTo(2);
    }

    [Test]
    [Arguments("kind", "unknown", FederationErrorCode.InvalidPackage)]
    [Arguments("uri", "https://other.example/api.json", FederationErrorCode.InconsistentSnapshot)]
    [Arguments("base", "relative/", FederationErrorCode.InvalidPackage)]
    [Arguments("base", "https://user:password@external.example/contracts/", FederationErrorCode.PolicyDenied)]
    public async Task ExternalApiDescriptorFailuresPreventResolverDispatch(
        string field, string value, FederationErrorCode code)
    {
        var source = ExternalSource(relative: true);
        source.External[field] = value;
        var calls = 0;
        var error = await Assert.That(async () =>
            await ApiRegistryDocumentAcquirer.AcquireAsync(source, Source.Path, resolveExternal: (_, _) =>
            {
                calls++;
                return ValueTask.FromResult<FederationDocument?>(null);
            })).Throws<FederationException>() ?? throw new InvalidOperationException("Expected descriptor rejection.");
        await Assert.That(error.Code).IsEqualTo(code);
        await Assert.That(calls).IsEqualTo(0);
    }

    [Test]
    [Arguments("missing", FederationErrorCode.Unavailable)]
    [Arguments("denied", FederationErrorCode.PolicyDenied)]
    [Arguments("origin", FederationErrorCode.InvalidPackage)]
    [Arguments("credentials", FederationErrorCode.PolicyDenied)]
    [Arguments("media", FederationErrorCode.IntegrityError)]
    public async Task ExternalApiResolverFailuresNeverReturnARegistryDescriptorAsAcquiredBytes(
        string failure, FederationErrorCode code)
    {
        var source = ExternalSource();
        var calls = 0;
        var error = await Assert.That(async () =>
            await ApiRegistryDocumentAcquirer.AcquireAsync(source, Source.Path, resolveExternal: (_, _) =>
            {
                calls++;
                if (failure == "denied") { throw new UnauthorizedAccessException("Denied."); }
                return ValueTask.FromResult<FederationDocument?>(failure == "missing" ? null :
                    new(Source.Bytes, failure == "media" ? "text/plain" : "application/json",
                        documentOrigin: failure == "origin" ? null : failure == "credentials" ?
                            "https://user:password@effective.example/api.json" : "https://effective.example/api.json"));
            })).Throws<FederationException>() ?? throw new InvalidOperationException("Expected external failure.");
        await Assert.That(error.Code).IsEqualTo(code);
        await Assert.That(calls).IsEqualTo(1);
        await Assert.That(source.Reads.Count).IsEqualTo(2);
    }

    [Test]
    public async Task ExternalApiAcquisitionSharesBudgetsAndChecksCaptureAfterTheCallback()
    {
        var calls = 0;
        var budget = new FederationReadBudget(new(maxRequests: 2));
        var error = await Assert.That(async () =>
            await ApiRegistryDocumentAcquirer.AcquireAsync(ExternalSource(), Source.Path, budget,
                resolveExternal: (_, _) =>
                {
                    calls++;
                    return ValueTask.FromResult<FederationDocument?>(null);
                })).Throws<FederationException>() ?? throw new InvalidOperationException("Expected external budget rejection.");
        await Assert.That(error.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        await Assert.That(calls).IsEqualTo(0);
        var source = ExternalSource();
        var changed = await Assert.That(async () =>
            await ApiRegistryDocumentAcquirer.AcquireAsync(source, Source.Path, resolveExternal: (_, _) =>
            {
                source.Model = BuiltInRegistryModels.Compile(RegistryModelKind.Api);
                return ValueTask.FromResult<FederationDocument?>(new(Source.Bytes, "application/json",
                    documentOrigin: "https://effective.example/api.json"));
            })).Throws<FederationException>() ?? throw new InvalidOperationException("Expected capture rejection.");
        await Assert.That(changed.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
    }

    [Test]
    [Arguments("https://effective.example/schema/", true)]
    [Arguments("./schema/", false)]
    public async Task ExternalApiAcquisitionUsesOnlyAnAbsoluteExplicitBase(string documentBase, bool valid)
    {
        const string origin = "https://effective.example/api.json";
        ValueTask<ApiAcquiredDocument> Acquire() => ApiRegistryDocumentAcquirer.AcquireAsync(ExternalSource(), Source.Path,
            resolveExternal: (_, _) => ValueTask.FromResult<FederationDocument?>(new(Source.Bytes, "application/json",
                documentBase: documentBase, documentOrigin: origin)));
        if (valid)
        {
            var acquired = await Acquire();
            await Assert.That(acquired.Document.Base).IsEqualTo(documentBase);
            await Assert.That(acquired.Document.Origin).IsEqualTo(origin);
        }
        else
        {
            var failure = await Assert.That(async () => await Acquire()).Throws<FederationException>();
            await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        }
    }

    [Test]
    public async Task ExternalApiEffectiveOriginParsingReservesCumulativeWorkBeforeValidation()
    {
        const string origin = "https://effective.example/api.json";
        var baseline = new FederationReadBudget();
        long beforeOrigin = 0;
        var acquired = await ApiRegistryDocumentAcquirer.AcquireAsync(ExternalSource(), Source.Path, baseline,
            resolveExternal: (_, _) =>
            {
                beforeOrigin = baseline.Work;
                return ValueTask.FromResult<FederationDocument?>(new(Source.Bytes, "application/json",
                    documentOrigin: origin));
            });
        var originWork = 1L + 6L * origin.Length;
        await Assert.That(acquired.Document.Origin).IsEqualTo(origin);
        await Assert.That(acquired.Document.Base).IsEqualTo(origin);

        var insufficient = new FederationReadBudget(new(maxWork: beforeOrigin + originWork - 1));
        var calls = 0;
        long beforeRejectedOrigin = 0;
        var error = await Assert.That(async () =>
            await ApiRegistryDocumentAcquirer.AcquireAsync(ExternalSource(), Source.Path, insufficient,
                resolveExternal: (_, _) =>
                {
                    calls++;
                    beforeRejectedOrigin = insufficient.Work;
                    return ValueTask.FromResult<FederationDocument?>(new(Source.Bytes, "application/json",
                        documentOrigin: origin));
                })).Throws<FederationException>() ?? throw new InvalidOperationException("Expected origin budget rejection.");
        await Assert.That(error.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        await Assert.That(calls).IsEqualTo(1);
        await Assert.That(beforeRejectedOrigin).IsEqualTo(beforeOrigin);
        await Assert.That(insufficient.Work).IsEqualTo(beforeRejectedOrigin);

        var invalidOrigin = "!" + origin[1..];
        var invalidBudget = new FederationReadBudget(new(maxWork: beforeOrigin + originWork - 1));
        var invalidError = await Assert.That(async () =>
            await ApiRegistryDocumentAcquirer.AcquireAsync(ExternalSource(), Source.Path, invalidBudget,
                resolveExternal: (_, _) => ValueTask.FromResult<FederationDocument?>(new(Source.Bytes,
                    "application/json", documentOrigin: invalidOrigin))))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected origin budget rejection.");
        await Assert.That(invalidError.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        await Assert.That(invalidBudget.Work).IsEqualTo(beforeOrigin);

        var exactOrigin = new FederationReadBudget(new(maxWork: beforeOrigin + originWork));
        var documentError = await Assert.That(async () =>
            await ApiRegistryDocumentAcquirer.AcquireAsync(ExternalSource(), Source.Path, exactOrigin,
                resolveExternal: (_, _) => ValueTask.FromResult<FederationDocument?>(new(Source.Bytes,
                    "application/json", documentOrigin: origin))))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected document budget rejection.");
        await Assert.That(documentError.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        await Assert.That(exactOrigin.Work).IsEqualTo(beforeOrigin + originWork);

        var exact = new FederationReadBudget(new(maxWork: baseline.Work));
        var exactResult = await ApiRegistryDocumentAcquirer.AcquireAsync(ExternalSource(), Source.Path, exact,
            resolveExternal: (_, _) => ValueTask.FromResult<FederationDocument?>(new(Source.Bytes,
                "application/json", documentOrigin: origin)));
        await Assert.That(exactResult.Document.Origin).IsEqualTo(origin);
        await Assert.That(exact.Work).IsEqualTo(baseline.Work);

        var longerOrigin = origin + new string('a', 64);
        var longer = new FederationReadBudget();
        await ApiRegistryDocumentAcquirer.AcquireAsync(ExternalSource(), Source.Path, longer,
            resolveExternal: (_, _) => ValueTask.FromResult<FederationDocument?>(new(Source.Bytes,
                "application/json", documentOrigin: longerOrigin)));
        await Assert.That(longer.Work).IsEqualTo(baseline.Work + 6L * 64);
    }

    [Test]
    public async Task ExternalApiAcquisitionHasInclusiveCumulativeByteObjectAndWorkLimits()
    {
        static ValueTask<FederationDocument?> Resolve(Uri uri, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            return ValueTask.FromResult<FederationDocument?>(new(Source.Bytes, "application/json",
                documentOrigin: "https://effective.example/api.json"));
        }
        var source = ExternalSource();
        var baseline = new FederationReadBudget();
        await ApiRegistryDocumentAcquirer.AcquireAsync(source, Source.Path, baseline, Resolve);
        var exact = new FederationReadBudget(new(maxRequests: 4, maxObjects: 4,
            maxTotalBytes: baseline.BytesRead, maxWork: baseline.Work, maxResultBytes: Source.Bytes.Length));
        var acquired = await ApiRegistryDocumentAcquirer.AcquireAsync(ExternalSource(), Source.Path, exact, Resolve);
        await Assert.That(acquired.Document.Length).IsEqualTo((long)Source.Bytes.Length);
        await Assert.That(exact.BytesRead).IsEqualTo(baseline.BytesRead);
        foreach (var limits in new[]
        {
            new FederationReadLimits(maxRequests: 3),
            new FederationReadLimits(maxObjects: 3),
            new FederationReadLimits(maxTotalBytes: baseline.BytesRead - 1),
            new FederationReadLimits(maxWork: baseline.Work - 1),
            new FederationReadLimits(maxResultBytes: Source.Bytes.Length - 1)
        })
        {
            var error = await Assert.That(async () =>
                await ApiRegistryDocumentAcquirer.AcquireAsync(ExternalSource(), Source.Path, new(limits), Resolve))
                .Throws<FederationException>() ?? throw new InvalidOperationException("Expected external bound rejection.");
            await Assert.That(error.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        }
    }

    [Test]
    public async Task ExternalApiDescriptorNestingIsBoundedBeforeResolverDispatch()
    {
        var source = ExternalSource();
        JsonNode extra = new JsonObject();
        for (var i = 0; i < 8; i++) { extra = new JsonObject { ["nested"] = extra }; }
        source.External["extra"] = extra;
        var calls = 0;
        var error = await Assert.That(async () =>
            await ApiRegistryDocumentAcquirer.AcquireAsync(source, Source.Path,
                new(new(maxJsonDepth: 4)), (_, _) =>
                {
                    calls++;
                    return ValueTask.FromResult<FederationDocument?>(null);
                })).Throws<FederationException>() ?? throw new InvalidOperationException("Expected descriptor depth rejection.");
        await Assert.That(error.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        await Assert.That(calls).IsEqualTo(0);
    }

    [Test]
    public async Task ExternalApiCallbackCancellationAndDefaultRacesPropagateWithoutReplacement()
    {
        using var cancellation = new CancellationTokenSource();
        var cancelled = ExternalSource();
        await Assert.That(async () =>
            await ApiRegistryDocumentAcquirer.AcquireAsync(cancelled, Source.Path,
                cancellationToken: cancellation.Token, resolveExternal: (_, _) =>
                {
                    cancellation.Cancel();
                    return ValueTask.FromResult<FederationDocument?>(null);
                })).Throws<OperationCanceledException>();
        var source = ExternalSource();
        var error = await Assert.That(async () =>
            await ApiRegistryDocumentAcquirer.AcquireDefaultAsync(source, "/apigroups/g/apis/a",
                resolveExternal: (_, _) =>
                {
                    source.Meta["defaultversionid"] = "2";
                    return ValueTask.FromResult<FederationDocument?>(new(Source.Bytes, "application/json",
                        documentOrigin: "https://effective.example/api.json"));
                })).Throws<FederationException>() ?? throw new InvalidOperationException("Expected external default race.");
        await Assert.That(error.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
        await Assert.That(source.Reads.Count).IsEqualTo(5);
    }

    private static Source ExternalSource(bool relative = false)
    {
        var source = new Source { Failure = "external" };
        var uri = relative ? "api.json" : "https://external.example/contracts/api.json";
        source.Metadata["apiurl"] = uri;
        source.External["kind"] = "external";
        source.External["uri"] = uri;
        if (relative) { source.External["base"] = "https://external.example/contracts/entry.json"; }
        return source;
    }

    [Test]
    [Arguments("1", false)]
    [Arguments("preview:@", true)]
    public async Task ApiDefaultAcquisitionUsesTheDeclaredCoreVersionWithoutSemverSelection(string id, bool sticky)
    {
        var source = new Source();
        var version = "/apigroups/g/apis/a/versions/" + Uri.EscapeDataString(id);
        source.SelectedPath = version;
        source.Metadata["xid"] = version;
        source.Metadata["versionid"] = id;
        source.Meta["defaultversionid"] = id;
        source.Meta["defaultversionsticky"] = sticky;
        var budget = new FederationReadBudget();
        var acquired = await ApiRegistryDocumentAcquirer.AcquireDefaultAsync(source, "/apigroups/g/apis/a", budget);
        await Assert.That(acquired.VersionXid).IsEqualTo(version);
        await Assert.That(acquired.Format).IsEqualTo("openapi/3.1");
        await Assert.That(budget.Requests).IsEqualTo(5L);
        await Assert.That(budget.ObjectsRead).IsEqualTo(5L);
        await Assert.That(source.Reads.Select(r => r.Target).SequenceEqual(
            ["/apigroups/g/apis/a/meta", version, version, version, "/apigroups/g/apis/a/meta"])).IsTrue();
    }

    [Test]
    public async Task ApiDefaultAcquisitionRejectsChangedSelectionWithoutRetry()
    {
        var source = new Source { ChangeDefault = true };
        var budget = new FederationReadBudget
        {
            AcceptApiDocument = (_, _) => throw new InvalidOperationException("A stale default reached admission.")
        };
        var error = await Assert.That(async () =>
            await ApiRegistryDocumentAcquirer.AcquireDefaultAsync(source, "/apigroups/g/apis/a", budget))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected default race rejection.");
        await Assert.That(error.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
        await Assert.That(source.Reads.Count).IsEqualTo(5);
        await Assert.That(source.Reads.Count(r => r.Operation == FederationOperation.Document)).IsEqualTo(1);
        await Assert.That(source.Reads.Any(r => r.Target.EndsWith("/versions/2", StringComparison.Ordinal))).IsFalse();
    }

    [Test]
    [Arguments("xid", "/apigroups/g/apis/other/meta", FederationErrorCode.InvalidPackage)]
    [Arguments("apiid", "other", FederationErrorCode.InvalidPackage)]
    [Arguments("defaultversionid", "", FederationErrorCode.InvalidPackage)]
    [Arguments("defaultversionid", "../1", FederationErrorCode.InvalidPackage)]
    [Arguments("defaultversionid", "1%2F2", FederationErrorCode.InvalidPackage)]
    public async Task ApiDefaultMetadataFailuresPreventVersionReads(string field, string value, FederationErrorCode code)
    {
        var source = new Source();
        source.Meta[field] = value;
        var error = await Assert.That(async () =>
            await ApiRegistryDocumentAcquirer.AcquireDefaultAsync(source, "/apigroups/g/apis/a"))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected Meta rejection.");
        await Assert.That(error.Code).IsEqualTo(code);
        await Assert.That(source.Reads.Count).IsEqualTo(1);
    }

    [Test]
    public async Task ApiDefaultAcquisitionSharesCumulativeBudgetsAndDoesNotReturnBeforeRecheck()
    {
        var baseline = new FederationReadBudget();
        await ApiRegistryDocumentAcquirer.AcquireDefaultAsync(new Source(), "/apigroups/g/apis/a", baseline);
        var exact = new FederationReadBudget(new(maxRequests: 5, maxObjects: 5,
            maxTotalBytes: baseline.BytesRead, maxWork: baseline.Work));
        var acquired = await ApiRegistryDocumentAcquirer.AcquireDefaultAsync(new Source(), "/apigroups/g/apis/a", exact);
        await Assert.That(acquired.VersionXid).IsEqualTo(Source.Path);
        await Assert.That(exact.BytesRead).IsEqualTo(baseline.BytesRead);
        var source = new Source();
        var budget = new FederationReadBudget(new(maxRequests: 4));
        var error = await Assert.That(async () =>
            await ApiRegistryDocumentAcquirer.AcquireDefaultAsync(source, "/apigroups/g/apis/a", budget))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected recheck budget rejection.");
        await Assert.That(error.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        await Assert.That(source.Reads.Count).IsEqualTo(4);
        var second = new Source();
        await Assert.That(async () =>
            await ApiRegistryDocumentAcquirer.AcquireDefaultAsync(second, "/apigroups/g/apis/a", budget))
            .Throws<FederationException>();
        await Assert.That(second.Reads).IsEmpty();
    }

    [Test]
    [Arguments("read", FederationErrorCode.NotFound)]
    [Arguments("denied", FederationErrorCode.PolicyDenied)]
    [Arguments("external", FederationErrorCode.Unavailable)]
    public async Task ApiDefaultAcquisitionDoesNotReplaceTheDeclaredUnavailableVersion(
        string failure, FederationErrorCode code)
    {
        var source = new Source { Failure = failure };
        if (failure == "external") { source.Metadata["apiurl"] = source.External["uri"]!.GetValue<string>(); }
        var error = await Assert.That(async () =>
            await ApiRegistryDocumentAcquirer.AcquireDefaultAsync(source, "/apigroups/g/apis/a"))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected selected Version failure.");
        await Assert.That(error.Code).IsEqualTo(code);
        await Assert.That(source.Reads.Count).IsEqualTo(failure == "read" ? 2 : 3);
        await Assert.That(source.Reads.Where(r => !r.Target.EndsWith("/meta", StringComparison.Ordinal))
            .All(r => r.Target == Source.Path)).IsTrue();
    }

    [Test]
    public async Task ApiDefaultAcquisitionRejectsVersionPathsAndPropagatesCancellation()
    {
        var source = new Source();
        await Assert.That(async () =>
            await ApiRegistryDocumentAcquirer.AcquireDefaultAsync(source, Source.Path)).Throws<ArgumentException>();
        await Assert.That(source.Reads).IsEmpty();
        using var cancellation = new CancellationTokenSource();
        var cancelled = new Source { Cancellation = cancellation };
        await Assert.That(async () =>
            await ApiRegistryDocumentAcquirer.AcquireDefaultAsync(cancelled, "/apigroups/g/apis/a",
                cancellationToken: cancellation.Token)).Throws<OperationCanceledException>();
        await Assert.That(cancelled.Reads.Count).IsEqualTo(1);
    }

    [Test]
    public async Task ApiDefaultAcquisitionFollowsOneLocalAliasAndRetainsItsActualVersionOrigin()
    {
        var source = AliasSource();
        var budget = new FederationReadBudget();
        var acquired = await ApiRegistryDocumentAcquirer.AcquireDefaultAsync(source, "/apigroups/g/apis/a", budget);
        await Assert.That(acquired.VersionXid).IsEqualTo("/apigroups/g/apis/b/versions/1");
        await Assert.That(acquired.Document.Origin).IsEqualTo(source.DocumentOrigin);
        await Assert.That(source.Reads.Select(r => r.Target).SequenceEqual([
            "/apigroups/g/apis/a/meta", "/apigroups/g/apis/b/meta",
            "/apigroups/g/apis/b/versions/1", "/apigroups/g/apis/b/versions/1", "/apigroups/g/apis/b/versions/1",
            "/apigroups/g/apis/b/meta", "/apigroups/g/apis/a/meta"])).IsTrue();
        await Assert.That(budget.Requests).IsEqualTo(7L);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ApiDefaultAcquisitionRejectsObservedAliasChangesWithoutReadingTheNewTarget(bool remove)
    {
        var source = AliasSource(changeAlias: true, removeAlias: remove);
        var error = await Assert.That(async () =>
            await ApiRegistryDocumentAcquirer.AcquireDefaultAsync(source, "/apigroups/g/apis/a"))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected alias race rejection.");
        await Assert.That(error.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
        await Assert.That(source.Reads.Count).IsEqualTo(7);
        await Assert.That(source.Reads.Any(r => r.Target.Contains("/other/", StringComparison.Ordinal))).IsFalse();
    }

    [Test]
    [Arguments(false, false, FederationErrorCode.NotFound, FederationErrorCode.InconsistentSnapshot)]
    [Arguments(true, false, FederationErrorCode.Unavailable, FederationErrorCode.InconsistentSnapshot)]
    [Arguments(true, true, FederationErrorCode.NotFound, FederationErrorCode.InconsistentSnapshot)]
    [Arguments(true, true, FederationErrorCode.PolicyDenied, FederationErrorCode.PolicyDenied)]
    public async Task ApiDefaultRecheckDistinguishesUnavailableMetadataFromPolicyDenial(
        bool alias, bool referringMeta, FederationErrorCode unavailable, FederationErrorCode expected)
    {
        var source = alias ? AliasSource() : new Source();
        var target = alias && !referringMeta ? "/apigroups/g/apis/b/meta" : "/apigroups/g/apis/a/meta";
        source.OnDocumentRead = () =>
        {
            source.MissingMeta = target;
            source.MissingMetaCode = unavailable;
        };
        var failure = await Assert.That(async () =>
            await ApiRegistryDocumentAcquirer.AcquireDefaultAsync(source, "/apigroups/g/apis/a"))
            .Throws<FederationException>();
        await Assert.That(failure!.Code).IsEqualTo(expected);
        if (expected == FederationErrorCode.InconsistentSnapshot)
        {
            await Assert.That((failure.InnerException as FederationException)?.Code).IsEqualTo(unavailable);
        }
        await Assert.That(source.Reads[^1].Target).IsEqualTo(target);
        await Assert.That(source.Reads.Count(request => request.Operation == FederationOperation.Document)).IsEqualTo(1);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ApiSelectedResourceCannotLoseItsDefaultOrBecomeAnAliasDuringAcquisition(bool becomesAlias)
    {
        var source = new Source();
        source.OnDocumentRead = () =>
        {
            if (becomesAlias) { source.Meta["xref"] = "/apigroups/g/apis/b"; }
            else { source.Meta.Remove("defaultversionid"); }
        };
        var failure = await Assert.That(async () =>
            await ApiRegistryDocumentAcquirer.AcquireDefaultAsync(source, "/apigroups/g/apis/a"))
            .Throws<FederationException>();
        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
        await Assert.That(source.Reads.Count).IsEqualTo(5);
        await Assert.That(source.Reads.Any(request => request.Target.Contains("/apis/b", StringComparison.Ordinal))).IsFalse();
    }

    [Test]
    public async Task ApiDefaultAcquisitionDoesNotReplaceAnUnavailableAliasTargetOrSkipItsFinalRecheck()
    {
        var source = AliasSource();
        source.MissingMeta = "/apigroups/g/apis/b/meta";
        var missing = await Assert.That(async () =>
            await ApiRegistryDocumentAcquirer.AcquireDefaultAsync(source, "/apigroups/g/apis/a"))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected target failure.");
        await Assert.That(missing.Code).IsEqualTo(FederationErrorCode.NotFound);
        await Assert.That(source.Reads.Count).IsEqualTo(2);
        var bounded = AliasSource();
        var limit = await Assert.That(async () =>
            await ApiRegistryDocumentAcquirer.AcquireDefaultAsync(bounded, "/apigroups/g/apis/a",
                new(new(maxRequests: 6))))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected alias recheck exhaustion.");
        await Assert.That(limit.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        await Assert.That(bounded.Reads.Count).IsEqualTo(6);
    }

    [Test]
    [Arguments("/schemagroups/g/schemas/b")]
    [Arguments("/apigroups/g/apis/b/versions/1")]
    [Arguments("https://must-not-fetch.invalid/apigroups/g/apis/b")]
    public async Task ApiDefaultAcquisitionRejectsWrongTypeAndNonlocalAliasTargetsBeforeReadingThem(string target)
    {
        var source = new Source();
        source.Meta["xref"] = target;
        var error = await Assert.That(async () =>
            await ApiRegistryDocumentAcquirer.AcquireDefaultAsync(source, "/apigroups/g/apis/a"))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected alias target rejection.");
        await Assert.That(error.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That(source.Reads.Count).IsEqualTo(1);
    }

    [Test]
    public async Task ApiDefaultAcquisitionRejectsAliasChainsBeforeAnyVersionRead()
    {
        var source = AliasSource();
        source.ExtraMeta["/apigroups/g/apis/b/meta"]["xref"] = "/apigroups/g/apis/a";
        var error = await Assert.That(async () =>
            await ApiRegistryDocumentAcquirer.AcquireDefaultAsync(source, "/apigroups/g/apis/a"))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected alias chain rejection.");
        await Assert.That(error.Code).IsEqualTo(FederationErrorCode.UnsupportedOperation);
        await Assert.That(source.Reads.Count).IsEqualTo(2);
    }

    private static Source AliasSource(bool changeAlias = false, bool removeAlias = false)
    {
        var source = new Source { ChangeAlias = changeAlias, RemoveAlias = removeAlias };
        source.Meta["xref"] = "/apigroups/g/apis/b";
        source.ExtraMeta.Add("/apigroups/g/apis/b/meta", new()
        {
            ["xid"] = "/apigroups/g/apis/b/meta",
            ["apiid"] = "b",
            ["defaultversionid"] = "1"
        });
        source.SelectedPath = "/apigroups/g/apis/b/versions/1";
        source.Metadata["xid"] = source.SelectedPath;
        source.Metadata["apiid"] = "b";
        return source;
    }

    [Test]
    [Arguments("application/json; profile=A; PROFILE=B")]
    [Arguments("application/*+json")]
    [Arguments("application/json; profile")]
    [Arguments("not a media type")]
    public async Task MatchingMalformedMediaTypeDeclarationsDoNotEstablishAgreement(string contentType)
    {
        var source = new Source { DocumentContentType = contentType };
        source.Metadata["contenttype"] = contentType;
        var failure = await Assert.That(async () => await ApiRegistryDocumentAcquirer.AcquireAsync(source, Source.Path))
            .Throws<FederationException>();
        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.IntegrityError);
        await Assert.That(failure.Message).Contains("declares an invalid Document media type");
        var read = source.Reads.Single();
        await Assert.That(read.Operation).IsEqualTo(FederationOperation.Entity);
        await Assert.That(read.Target).IsEqualTo(Source.Path);
    }

    [Test]
    [Arguments("Application/JSON; PROFILE=\"MixedCase\"; CHARSET=\"UTF-8\"", true)]
    [Arguments("application/json;charset=utf-8;profile=mixedcase", false)]
    [Arguments("application/json;charset=utf-8;profile=\"Mixed\\Case\"", true)]
    public async Task ApiAcquisitionComparesMediaTypeParametersWithoutFoldingOpaqueValues(string actual, bool valid)
    {
        var source = new Source { DocumentContentType = actual };
        source.Metadata["contenttype"] = "application/json; charset=utf-8; profile=MixedCase";
        if (valid)
        {
            var acquired = await ApiRegistryDocumentAcquirer.AcquireAsync(source, Source.Path);
            await Assert.That(acquired.Document.ContentType).IsEqualTo(actual);
        }
        else
        {
            var failure = await Assert.That(async () => await ApiRegistryDocumentAcquirer.AcquireAsync(source, Source.Path))
                .Throws<FederationException>();
            await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.IntegrityError);
        }
    }

    [Test]
    [Arguments("application/*+json", false)]
    [Arguments("application/json; profile=one; PROFILE=two", false)]
    [Arguments("Application/JSON; charset=\"UTF-8\"", true)]
    public async Task ApiAcquisitionValidatesSourceMediaTypeWithoutASelectedMetadataDeclaration(string mediaType, bool valid)
    {
        var source = new Source { DocumentContentType = mediaType };
        source.Metadata.Remove("contenttype");
        if (valid)
        {
            var result = await ApiRegistryDocumentAcquirer.AcquireAsync(source, Source.Path);
            await Assert.That(result.Document.ContentType).IsEqualTo(mediaType);
        }
        else
        {
            var failure = await Assert.That(async () => await ApiRegistryDocumentAcquirer.AcquireAsync(source, Source.Path))
                .Throws<FederationException>();
            await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.IntegrityError);
            await Assert.That(failure.Message).Contains("invalid media type");
        }
    }

    [Test]
    public async Task ApiAcquisitionDoesNotInventFormatValidationOrDocumentBasesForPresentEmptyBytes()
    {
        var source = new Source { InputBytes = [], DocumentBase = null, DocumentOrigin = null };
        source.Metadata["format"] = "Thrift";
        source.Metadata.Remove("contenttype");
        var acquired = await ApiRegistryDocumentAcquirer.AcquireAsync(source, Source.Path);
        await Assert.That(acquired.Format).IsEqualTo("Thrift");
        await Assert.That(acquired.Document.Length).IsEqualTo(0L);
        await Assert.That(acquired.Document.Base).IsNull();
        await Assert.That(acquired.Document.Origin).IsNull();
        await Assert.That(acquired.ContentDigest).IsEqualTo(
            "sha256:e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855");
        await Assert.That(source.Reads.Count).IsEqualTo(3);
    }

    [Test]
    [Arguments("../apis/")]
    [Arguments("not a URI")]
    public async Task LocalApiAcquisitionRejectsAnInvalidExplicitBaseInsteadOfUsingTheOrigin(string documentBase)
    {
        var source = new Source { DocumentBase = documentBase };
        var failure = await Assert.That(async () => await ApiRegistryDocumentAcquirer.AcquireAsync(source, Source.Path))
            .Throws<FederationException>();
        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That(source.Reads.Select(read => read.Operation)
            .SequenceEqual([FederationOperation.Entity, FederationOperation.Document])).IsTrue();
    }

    [Test]
    [Arguments("../apis/entry.json")]
    [Arguments("not a URI")]
    public async Task LocalApiAcquisitionRejectsAnInvalidOriginEvenWithAnExplicitBase(string origin)
    {
        var source = new Source { DocumentOrigin = origin };
        var failure = await Assert.That(async () => await ApiRegistryDocumentAcquirer.AcquireAsync(source, Source.Path))
            .Throws<FederationException>();
        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That(source.Reads.Select(read => read.Operation)
            .SequenceEqual([FederationOperation.Entity, FederationOperation.Document])).IsTrue();
    }

    [Test]
    public async Task ExactApiAcquisitionRetainsBytesFormatDigestAndDeclaredOriginAfterSourceDisposal()
    {
        var source = new Source();
        var result = await ApiRegistryDocumentAcquirer.AcquireAsync(source, Source.Path);
        await Assert.That(result.VersionXid).IsEqualTo(Source.Path);
        await Assert.That(result.Format).IsEqualTo("openapi/3.1");
        await Assert.That(result.ContentDigest).IsEqualTo(
            "sha256:" + Convert.ToHexString(SHA256.HashData(Source.Bytes)).ToLowerInvariant());
        await Assert.That(result.Context).IsEqualTo(source.Context);
        await Assert.That(result.Document.ContentType).IsEqualTo("application/json");
        await Assert.That(result.Document.Base).IsEqualTo("https://authored.example/apis/");
        await Assert.That(result.Document.Origin).IsEqualTo("https://authored.example/apis/entry.json");
        await Assert.That(source.Reads.Select(r => r.Operation)
            .SequenceEqual([FederationOperation.Entity, FederationOperation.Document, FederationOperation.Entity])).IsTrue();
        await Assert.That(source.Reads.All(r => r.Target == Source.Path)).IsTrue();
        source.Disposed = true;
        Array.Fill(source.InputBytes, (byte)'!');
        using var stream = result.Document.OpenRead();
        using var memory = new MemoryStream();
        await stream.CopyToAsync(memory);
        await Assert.That(memory.ToArray().SequenceEqual(Source.Bytes)).IsTrue();
    }

    [Test]
    public async Task AcquiredFormatSpellingSelectsAnOperationOnlyThroughAuthorizedDependencies()
    {
        var source = new Source
        {
            InputBytes = """{"openapi":"3.1.1","paths":{"/p":{"$ref":"./shared.json#/item"}}}"""u8.ToArray(),
            DocumentBase = null
        };
        source.Metadata["format"] = "oPeNaPi/3.1";
        var acquired = await ApiRegistryDocumentAcquirer.AcquireAsync(source, Source.Path);
        await Assert.That(acquired.Format).IsEqualTo("oPeNaPi/3.1");
        using var stream = acquired.Document.OpenRead();
        using var memory = new MemoryStream();
        await stream.CopyToAsync(memory);
        var reference = ApiOperationReference.Parse("/apigroups/g/apis/a#operations/Get");
        await Assert.That(acquired.Document.Base).IsEqualTo(source.DocumentOrigin);
        var origin = new Uri(acquired.Document.Base!);

        var unavailable = await ApiOperationDocumentResolver.ResolveAsync(acquired.Format,
            acquired.Document.ContentType!, memory.ToArray(), reference, origin);
        await Assert.That(unavailable.Status).IsEqualTo(ApiOperationResolutionStatus.Indeterminate);
        await Assert.That(unavailable.Diagnostic!.Code).IsEqualTo("dependency.unresolved");

        var denied = await ApiOperationDocumentResolver.ResolveAsync(acquired.Format,
            acquired.Document.ContentType!, memory.ToArray(), reference, origin,
            (_, _) => throw new UnauthorizedAccessException("not authorized"));
        await Assert.That(denied.Status).IsEqualTo(ApiOperationResolutionStatus.Denied);
        await Assert.That(denied.Diagnostic!.Code).IsEqualTo("dependency.denied");

        var calls = new List<string>();
        var selected = await ApiOperationDocumentResolver.ResolveAsync(acquired.Format,
            acquired.Document.ContentType!, memory.ToArray(), reference, origin, (uri, _) =>
            {
                calls.Add(uri);
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(
                    """{"item":{"get":{"operationId":"Get","responses":{"200":{"description":"ok"}}}}}"""u8.ToArray());
            });
        await Assert.That(calls.SequenceEqual(["https://authored.example/apis/shared.json"])).IsTrue();
        await Assert.That(selected.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(selected.Operation.GetProperty("operationId").GetString()).IsEqualTo("Get");

        var absent = await ApiOperationDocumentResolver.ResolveAsync(acquired.Format,
            acquired.Document.ContentType!, memory.ToArray(), reference, origin,
            (_, _) => ValueTask.FromResult<ReadOnlyMemory<byte>?>(
                """{"item":{"get":{"operationId":"Other","responses":{"200":{"description":"ok"}}}}}"""u8.ToArray()));
        await Assert.That(absent.Status).IsEqualTo(ApiOperationResolutionStatus.NotFound);
        await Assert.That(absent.Diagnostic!.Code).IsEqualTo("selection.not_found");

        var ambiguous = await ApiOperationDocumentResolver.ResolveAsync(acquired.Format,
            acquired.Document.ContentType!, memory.ToArray(), reference, origin,
            (_, _) => ValueTask.FromResult<ReadOnlyMemory<byte>?>("""
                {"item":{
                  "get":{"operationId":"Get","responses":{"200":{"description":"first"}}},
                  "post":{"operationId":"Get","responses":{"200":{"description":"second"}}}}}
                """u8.ToArray()));
        await Assert.That(ambiguous.Status).IsEqualTo(ApiOperationResolutionStatus.Ambiguous);
        await Assert.That(ambiguous.Diagnostic!.Code).IsEqualTo("selection.ambiguous");
        await Assert.That(source.Reads.All(read => read.Target == Source.Path)).IsTrue();
    }

    [Test]
    [Arguments("read", FederationErrorCode.NotFound)]
    [Arguments("denied", FederationErrorCode.PolicyDenied)]
    [Arguments("unavailable", FederationErrorCode.Unavailable)]
    [Arguments("external", FederationErrorCode.Unavailable)]
    public async Task MissingDeniedAndExternalApiDocumentsNeverSelectADefaultOrAnotherSource(
        string failure, FederationErrorCode expected)
    {
        var source = new Source { Failure = failure };
        if (failure == "external") { source.Metadata["apiurl"] = source.External["uri"]!.GetValue<string>(); }
        var error = await Assert.That(async () =>
            await ApiRegistryDocumentAcquirer.AcquireAsync(source, Source.Path))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected acquisition failure.");
        await Assert.That(error.Code).IsEqualTo(expected);
        await Assert.That(source.Reads.All(r => r.Target == Source.Path)).IsTrue();
        await Assert.That(source.Reads.Count).IsEqualTo(failure == "read" ? 1 : 2);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task LocalApiAcquisitionRejectsChangedOrMissingMutableVersionMetadata(bool missing)
    {
        var source = new Source { Change = missing ? "missing-version" : "version-format" };
        var failure = await Assert.That(async () => await ApiRegistryDocumentAcquirer.AcquireAsync(source, Source.Path))
            .Throws<FederationException>();
        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
        await Assert.That(source.Reads.Select(static request => request.Operation)
            .SequenceEqual([FederationOperation.Entity, FederationOperation.Document, FederationOperation.Entity])).IsTrue();
    }

    [Test]
    [Arguments("unchanged")]
    [Arguments("changed")]
    [Arguments("missing")]
    public async Task ExternalApiAcquisitionRechecksMutableVersionMetadataWithoutRefetchingTheDocument(string outcome)
    {
        var source = new Source { Failure = "external" };
        source.Metadata["apiurl"] = source.External["uri"]!.GetValue<string>();
        var calls = 0;
        ValueTask<ApiAcquiredDocument> Acquire() => ApiRegistryDocumentAcquirer.AcquireAsync(source, Source.Path,
            resolveExternal: (uri, _) =>
            {
                calls++;
                if (outcome == "changed") { source.Metadata["format"] = "OpenAPI/3.0"; }
                if (outcome == "missing") { source.MissingMeta = Source.Path; }
                return ValueTask.FromResult<FederationDocument?>(new("{}"u8, "application/json", documentOrigin: uri.AbsoluteUri));
            });
        if (outcome != "unchanged")
        {
            var failure = await Assert.That(async () => await Acquire()).Throws<FederationException>();
            await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
            if (outcome == "missing")
            {
                await Assert.That((failure.InnerException as FederationException)?.Code)
                    .IsEqualTo(FederationErrorCode.NotFound);
            }
        }
        else
        {
            var acquired = await Acquire();
            await Assert.That(acquired.Format).IsEqualTo("openapi/3.1");
        }
        await Assert.That(calls).IsEqualTo(1);
        await Assert.That(source.Reads.Select(static request => request.Operation)
            .SequenceEqual([FederationOperation.Entity, FederationOperation.Document, FederationOperation.Entity])).IsTrue();
        await Assert.That(source.Reads.All(request => request.Target == Source.Path)).IsTrue();
    }

    [Test]
    public async Task CanceledApiAcquisitionStopsWaitingForAnUnresponsiveExternalResolver()
    {
        var source = new Source { Failure = "external" };
        source.Metadata["apiurl"] = source.External["uri"]!.GetValue<string>();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = new TaskCompletionSource<FederationDocument?>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancellation = new CancellationTokenSource();
        var attempt = ApiRegistryDocumentAcquirer.AcquireDefaultAsync(source, "/apigroups/g/apis/a",
            resolveExternal: (_, _) =>
            {
                entered.SetResult();
                return new(pending.Task);
            }, cancellationToken: cancellation.Token).AsTask();
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            cancellation.Cancel();
            await Assert.That(async () => await attempt.WaitAsync(TimeSpan.FromSeconds(2))).Throws<OperationCanceledException>();
            await Assert.That(pending.Task.IsCompleted).IsFalse();
        }
        finally
        {
            pending.TrySetResult(new FederationDocument("{}"u8, "application/json",
                documentOrigin: "https://must-not-fetch.invalid/api.json"));
            if (!attempt.IsCompleted)
            {
                using var delayCancellation = new CancellationTokenSource();
                await Task.WhenAny(attempt, Task.Delay(2000, delayCancellation.Token));
                delayCancellation.Cancel();
            }
        }
        await Assert.That(source.Reads.Select(static request => request.Target)
            .SequenceEqual(["/apigroups/g/apis/a/meta", Source.Path, Source.Path])).IsTrue();
    }

    [Test]
    [Arguments("local-instead-of-external", FederationErrorCode.InconsistentSnapshot)]
    [Arguments("different-reference", FederationErrorCode.InconsistentSnapshot)]
    [Arguments("size-without-digest", FederationErrorCode.InvalidPackage)]
    public async Task ApiAcquisitionRejectsContradictoryDocumentFormsEvenWithoutAnExternalResolver(string scenario, FederationErrorCode expected)
    {
        var source = new Source { Failure = scenario == "local-instead-of-external" ? null : "external" };
        source.Metadata["apiurl"] = scenario == "different-reference"
            ? "https://external.example/selected.json" : source.External["uri"]!.GetValue<string>();
        if (scenario == "size-without-digest") { source.External["size"] = 20; }
        var error = await Assert.That(async () => await ApiRegistryDocumentAcquirer.AcquireAsync(source, Source.Path))
            .Throws<FederationException>();
        await Assert.That(error!.Code).IsEqualTo(expected);
        await Assert.That(source.Reads.Select(static request => request.Operation)
            .SequenceEqual([FederationOperation.Entity, FederationOperation.Document])).IsTrue();
        await Assert.That(source.Reads.All(request => request.Target == Source.Path)).IsTrue();
    }

    [Test]
    [Arguments("xid", "/apigroups/g/apis/a/versions/2")]
    [Arguments("versionid", "2")]
    [Arguments("apiid", "other")]
    [Arguments("format", "")]
    [Arguments("format", "OpenAPI/3.1/preview")]
    public async Task ApiMetadataIdentityAndFormatFailuresPreventDocumentReads(string field, string value)
    {
        var source = new Source();
        source.Metadata[field] = value;
        var error = await Assert.That(async () =>
            await ApiRegistryDocumentAcquirer.AcquireAsync(source, Source.Path))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected metadata rejection.");
        await Assert.That(error.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That(source.Reads.Count).IsEqualTo(1);
    }

    [Test]
    [Arguments("context")]
    [Arguments("model")]
    [Arguments("owner")]
    [Arguments("resultcontext")]
    [Arguments("resultpath")]
    [Arguments("media")]
    public async Task ApiAcquisitionRejectsChangedCaptureOrContradictoryDocumentEvidence(string change)
    {
        var source = new Source { Change = change };
        var error = await Assert.That(async () =>
            await ApiRegistryDocumentAcquirer.AcquireAsync(source, Source.Path))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected capture rejection.");
        await Assert.That(error.Code).IsEqualTo(change == "resultpath" ? FederationErrorCode.InvalidPackage
            : change == "media" ? FederationErrorCode.IntegrityError : FederationErrorCode.InconsistentSnapshot);
        await Assert.That(source.Reads.Count).IsEqualTo(2);
    }

    [Test]
    public async Task ApiAcquisitionRejectsResourceDefaultSelectorsAndNonApiModelsBeforeReading()
    {
        var source = new Source();
        await Assert.That(async () =>
            await ApiRegistryDocumentAcquirer.AcquireAsync(source, "/apigroups/g/apis/a"))
            .Throws<ArgumentException>();
        source.Model = BuiltInRegistryModels.Compile(RegistryModelKind.Schema);
        var error = await Assert.That(async () =>
            await ApiRegistryDocumentAcquirer.AcquireAsync(source, Source.Path))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected model rejection.");
        await Assert.That(error.Code).IsEqualTo(FederationErrorCode.UnsupportedOperation);
        await Assert.That(source.Reads).IsEmpty();
    }

    [Test]
    [Arguments(1, 1)]
    [Arguments(2, 2)]
    public async Task ApiAcquisitionStopsBeforeReadingAnObjectThatCannotFit(int maxObjects, int expectedReads)
    {
        var source = new Source();
        var budget = new FederationReadBudget(new(maxObjects: maxObjects));
        var error = await Assert.That(async () =>
            await ApiRegistryDocumentAcquirer.AcquireAsync(source, Source.Path, budget))
            .Throws<FederationException>();
        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        await Assert.That(source.Reads.Count).IsEqualTo(expectedReads);
        await Assert.That(budget.ObjectsRead).IsEqualTo((long)maxObjects);
        await Assert.That(budget.BytesRead).IsEqualTo(source.MetadataLength +
            (maxObjects == 2 ? Source.Bytes.Length : 0));
    }

    [Test]
    public async Task ApiAcquisitionHasInclusiveCumulativeBudgetsAndCannotResetThemBetweenCalls()
    {
        var source = new Source();
        var baseline = new FederationReadBudget();
        await ApiRegistryDocumentAcquirer.AcquireAsync(source, Source.Path, baseline);
        await Assert.That(baseline.Requests).IsEqualTo(3L);
        await Assert.That(baseline.ObjectsRead).IsEqualTo(3L);
        await Assert.That(baseline.BytesRead).IsEqualTo(2 * source.MetadataLength + Source.Bytes.Length);
        var exact = new FederationReadBudget(new(maxRequests: 3, maxObjects: 3,
            maxTotalBytes: baseline.BytesRead, maxWork: baseline.Work,
            maxObjectBytes: (int)Math.Max(source.MetadataLength, Source.Bytes.Length),
            maxResultBytes: Source.Bytes.Length));
        var result = await ApiRegistryDocumentAcquirer.AcquireAsync(new Source(), Source.Path, exact);
        await Assert.That(result.Document.Length).IsEqualTo((long)Source.Bytes.Length);
        var repeated = new Source();
        var exhausted = await Assert.That(async () =>
            await ApiRegistryDocumentAcquirer.AcquireAsync(repeated, Source.Path, exact))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected cumulative exhaustion.");
        await Assert.That(exhausted.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        await Assert.That(repeated.Reads).IsEmpty();

        foreach (var limits in new[]
        {
            new FederationReadLimits(maxRequests: 1),
            new FederationReadLimits(maxObjects: 1),
            new FederationReadLimits(maxTotalBytes: baseline.BytesRead - 1),
            new FederationReadLimits(maxWork: baseline.Work - 1),
            new FederationReadLimits(maxObjectBytes: (int)source.MetadataLength - 1),
            new FederationReadLimits(maxResultBytes: Source.Bytes.Length - 1)
        })
        {
            var error = await Assert.That(async () =>
                await ApiRegistryDocumentAcquirer.AcquireAsync(new Source(), Source.Path, new(limits)))
                .Throws<FederationException>() ?? throw new InvalidOperationException("Expected boundary rejection.");
            await Assert.That(error.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ApiAcquisitionPropagatesCancellationBeforeAndDuringSourceReads(bool during)
    {
        using var cancellation = new CancellationTokenSource();
        var source = new Source { Cancellation = during ? cancellation : null };
        if (!during) { cancellation.Cancel(); }
        await Assert.That(async () =>
            await ApiRegistryDocumentAcquirer.AcquireAsync(source, Source.Path, cancellationToken: cancellation.Token))
            .Throws<OperationCanceledException>();
        await Assert.That(source.Reads.Count).IsEqualTo(during ? 1 : 0);
    }

    private sealed class Source : IFederationReadSource
    {
        internal const string Path = "/apigroups/g/apis/a/versions/1";
        internal static byte[] Bytes => """{"openapi":"3.1.1","paths":{}}"""u8.ToArray();
        internal byte[] InputBytes { get; init; } = Bytes;
        internal string? DocumentBase { get; init; } = "https://authored.example/apis/";
        internal string? DocumentOrigin { get; init; } = "https://authored.example/apis/entry.json";
        internal string DocumentContentType { get; init; } = "application/json";
        internal JsonObject Metadata { get; } = new()
        {
            ["xid"] = Path,
            ["apiid"] = "a",
            ["versionid"] = "1",
            ["format"] = "openapi/3.1",
            ["contenttype"] = "application/json"
        };
        internal JsonObject External { get; } = new()
        {
            ["kind"] = "external",
            ["uri"] = "https://must-not-fetch.invalid/api.json"
        };
        internal long MetadataLength => Encoding.UTF8.GetByteCount(Metadata.ToJsonString());
        internal List<FederationReadRequest> Reads { get; } = [];
        internal string SelectedPath { get; set; } = Path;
        internal bool ChangeDefault { get; init; }
        internal bool ChangeAlias { get; init; }
        internal bool RemoveAlias { get; init; }
        internal string? MissingMeta { get; set; }
        internal FederationErrorCode MissingMetaCode { get; set; } = FederationErrorCode.NotFound;
        internal Action? OnDocumentRead { get; set; }
        internal Dictionary<string, JsonObject> ExtraMeta { get; } = new(StringComparer.Ordinal);
        internal JsonObject Meta { get; } = new()
        {
            ["xid"] = "/apigroups/g/apis/a/meta",
            ["apiid"] = "a",
            ["defaultversionid"] = "1"
        };
        internal string? Failure { get; init; }
        internal string? Change { get; init; }
        internal bool Disposed { get; set; }
        internal CancellationTokenSource? Cancellation { get; init; }
        public NativeRegistryContext Context { get; private set; } = new("test", "urn:test:api");
        public RegistryModel? Model { get; set; } = BuiltInRegistryModels.Compile(RegistryModelKind.Api);
        public JsonElement Capabilities { get; private set; } = RegistryJson.Parse("{}").RootElement;

        public ValueTask<FederationReadResult> ReadAsync(FederationReadRequest request,
            CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(Disposed, this);
            Reads.Add(request);
            Cancellation?.Cancel();
            if (request.Target == MissingMeta)
            {
                throw new FederationException(MissingMetaCode, "The selected metadata cannot be read.");
            }
            if (request.Target == "/apigroups/g/apis/a/meta")
            {
                if (ChangeDefault && Reads.Count > 1) { Meta["defaultversionid"] = "2"; }
                if (ChangeAlias && Reads.Count > 1)
                {
                    if (RemoveAlias) { Meta.Remove("xref"); }
                    else { Meta["xref"] = "/apigroups/g/apis/other"; }
                }
                return ValueTask.FromResult(FederationReadResult.FromMetadata(request.Target, Context,
                    RegistryJson.Parse(Meta.ToJsonString()).RootElement));
            }
            if (ExtraMeta.TryGetValue(request.Target, out var extra))
            {
                return ValueTask.FromResult(FederationReadResult.FromMetadata(request.Target, Context,
                    RegistryJson.Parse(extra.ToJsonString()).RootElement));
            }
            if (request.Operation == FederationOperation.Entity)
            {
                if (Failure == "read") { throw new FederationException(FederationErrorCode.NotFound, "Missing Version."); }
                return ValueTask.FromResult(FederationReadResult.FromMetadata(SelectedPath, Context,
                    RegistryJson.Parse(Metadata.ToJsonString()).RootElement));
            }
            if (Failure is "denied" or "unavailable")
            {
                throw new FederationException(Failure == "denied" ? FederationErrorCode.PolicyDenied
                    : FederationErrorCode.Unavailable, "Selected document cannot be read.");
            }
            if (Failure == "external")
            {
                return ValueTask.FromResult(FederationReadResult.FromExternalDocument(Path, Context,
                    RegistryJson.Parse(External.ToJsonString()).RootElement));
            }
            if (Change == "context") { Context = new("test", "urn:test:changed"); }
            if (Change == "version-format") { Metadata["format"] = "OpenAPI/3.0"; }
            if (Change == "missing-version") { MissingMeta = Path; }
            if (Change == "model") { Model = BuiltInRegistryModels.Compile(RegistryModelKind.Api); }
            if (Change == "owner")
            {
                Capabilities = RegistryJson.Parse("""{"federation":{"resolution":"producer"}}""").RootElement;
            }
            OnDocumentRead?.Invoke();
            return ValueTask.FromResult(FederationReadResult.FromDocument(
                Change == "resultpath" ? "/apigroups/g/apis/a/versions/2" : SelectedPath,
                Change == "resultcontext" ? new("test", "urn:test:other") : Context,
                new FederationDocument(InputBytes, Change == "media" ? "text/plain" : DocumentContentType,
                    DocumentBase, DocumentOrigin)));
        }
    }
}
