// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Collections;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using TUnit.Assertions;
using TUnit.Core;
using XRegistry.Validation;
using static XRegistry.Server.Tests.BuiltInValidationAdapterTests;
using static XRegistry.Server.Tests.EngineTests;
using static XRegistry.Server.Tests.LifecycleTests;

namespace XRegistry.Server.Tests;

public class BuiltInValidationCapabilityIsolationTests
{
    private const string ImportedIdl = """
        protocol Root { import idl "https://schemas.example/types.avdl"; string Get(); }
        """;
    private const string ImportedGrpc = """
        syntax='proto3'; import 'types.proto'; service S { rpc Get(p.Row) returns(p.Row); }
        """;

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task UnadvertisedFormatCannotResolveDependenciesDuringPublication(bool strict, bool resolverThrows)
    {
        var calls = 0;
        var engine = ValidatingEngine(strict: strict, validateCompatibility: false, validationOptions: new()
        {
            ResolveReference = (_, _) =>
            {
                calls++;
                if (resolverThrows)
                {
                    throw new InvalidOperationException("The unadvertised format must not acquire dependencies.");
                }

                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(null);
            }
        });
        var capabilities = (await Send(engine, RegistryAction.Read, "/capabilities")).Metadata!.RootElement;
        await Assert.That(capabilities.GetProperty("formats").EnumerateArray()
            .Any(value => string.Equals(value.GetString(), "AvroIDL/1.12.0", StringComparison.OrdinalIgnoreCase)))
            .IsFalse();
        var bytes = Encoding.UTF8.GetBytes(ImportedIdl);
        var metadata = "{\"versionid\":\"v1\",\"format\":\"AvroIDL/1.12.0\",\"schemabase64\":\"" +
            Convert.ToBase64String(bytes) + "\"}";
        if (strict)
        {
            await ExpectCode(() => Send(engine, RegistryAction.Replace, "/sets/g/schemas/s$details", metadata),
                "format_unknown");
            await Assert.That((await Send(engine, RegistryAction.Read, "/")).Metadata!.RootElement
                .GetProperty("setscount").GetInt32()).IsEqualTo(0);
            await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(0);
        }
        else
        {
            var created = await Send(engine, RegistryAction.Replace, "/sets/g/schemas/s$details", metadata);
            await Assert.That(created.Metadata!.RootElement.GetProperty("formatvalidated").GetBoolean()).IsFalse();
            await Assert.That(created.Metadata.RootElement.GetProperty("formatvalidatedreason").GetString()).IsNotNullOrEmpty();
            using var stored = (await Send(engine, RegistryAction.Read, "/sets/g/schemas/s/versions/v1")).Document!.OpenRead();
            using var copy = new MemoryStream();
            await stored.CopyToAsync(copy);
            await Assert.That(copy.ToArray().SequenceEqual(bytes)).IsTrue();
            await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(1);
        }

        await Assert.That(calls).IsEqualTo(0);
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task UnavailableFormatsDoNotInvokeCustomValidator(bool strict, bool disableOfferedFormat)
    {
        var validator = new UnexpectedValidator();
        var model = """
            {"groups":{"sets":{"singular":"set","resources":{"schemas":{"singular":"schema",
              "validateformat":true,"strictvalidation":false}}}}}
            """;
        if (strict)
        {
            model = model.Replace("\"strictvalidation\":false", "\"strictvalidation\":true", StringComparison.Ordinal);
        }
        var engine = new RegistryEngine(new()
        {
            RegistryId = "capability-isolation",
            PublicRoot = new Uri("https://registry.example"),
            Model = RegistryModel.Compile(RegistryJson.Parse(model)),
            ResourceValidator = validator,
            AllowCapabilityUpdates = true
        }, new InMemoryRegistryPersistence(), new PermitPolicy());
        if (disableOfferedFormat)
        {
            await Send(engine, RegistryAction.Patch, "/capabilities", """{"formats":[]}""");
        }
        var beforeEvents = (await engine.ReadEventBatchesAsync(Writer())).Count;
        var format = disableOfferedFormat ? "example/known" : "example/unadvertised";
        var metadata = "{\"versionid\":\"v1\",\"format\":\"" + format + "\",\"schemabase64\":\"AAH/\"}";
        if (strict)
        {
            await ExpectCode(() => Send(engine, RegistryAction.Replace, "/sets/g/schemas/s$details", metadata),
                "format_unknown");
            await Assert.That((await Send(engine, RegistryAction.Read, "/")).Metadata!.RootElement
                .GetProperty("setscount").GetInt32()).IsEqualTo(0);
            await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(beforeEvents);
        }
        else
        {
            var created = await Send(engine, RegistryAction.Replace, "/sets/g/schemas/s$details", metadata);
            await Assert.That(created.Metadata!.RootElement.GetProperty("formatvalidated").GetBoolean()).IsFalse();
            await Assert.That(created.Metadata.RootElement.GetProperty("formatvalidatedreason").GetString()).IsNotNullOrEmpty();
            using var stored = (await Send(engine, RegistryAction.Read, "/sets/g/schemas/s/versions/v1")).Document!.OpenRead();
            using var copy = new MemoryStream();
            await stored.CopyToAsync(copy);
            await Assert.That(copy.ToArray().SequenceEqual(new byte[] { 0, 1, 255 })).IsTrue();
            await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(beforeEvents + 1);
        }

        await Assert.That(validator.Calls).IsEqualTo(0);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ExternalOnlyResourcesDoNotInvokeCustomValidator(bool strict)
    {
        var validator = new UnexpectedValidator();
        var policy = new ValidationIntegrationTests.ReferencePolicy();
        var model = """
            {"groups":{"sets":{"singular":"set","resources":{"schemas":{"singular":"schema",
              "validateformat":true,"strictvalidation":false}}}}}
            """;
        if (strict)
        {
            model = model.Replace("\"strictvalidation\":false", "\"strictvalidation\":true", StringComparison.Ordinal);
        }

        var engine = new RegistryEngine(new()
        {
            RegistryId = "external-capability-isolation",
            PublicRoot = new Uri("https://registry.example"),
            Model = RegistryModel.Compile(RegistryJson.Parse(model)),
            ResourceValidator = validator,
            DocumentReferencePolicy = policy
        }, new InMemoryRegistryPersistence(), new PermitPolicy());
        const string metadata = """
            {"versionid":"v1","format":"example/known","schemaurl":"https://documents.example/schema"}
            """;
        if (strict)
        {
            await ExpectCode(() => Send(engine, RegistryAction.Replace, "/sets/g/schemas/s$details", metadata),
                "format_external");
            await Assert.That((await Send(engine, RegistryAction.Read, "/")).Metadata!.RootElement
                .GetProperty("setscount").GetInt32()).IsEqualTo(0);
            await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(0);
        }
        else
        {
            var created = await Send(engine, RegistryAction.Replace, "/sets/g/schemas/s$details", metadata);
            await Assert.That(created.Metadata!.RootElement.GetProperty("formatvalidated").GetBoolean()).IsFalse();
            await Assert.That(created.Metadata.RootElement.GetProperty("formatvalidatedreason").GetString()!)
                .Contains("reference.external");
            var redirect = await Send(engine, RegistryAction.Read, "/sets/g/schemas/s/versions/v1");
            await Assert.That(redirect.Kind).IsEqualTo(RegistryResultKind.SeeOther);
            await Assert.That(redirect.Location!.AbsoluteUri).IsEqualTo("https://documents.example/schema");
            await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(1);
        }

        await Assert.That(policy.Calls).IsEqualTo(strict ? 1 : 2);
        await Assert.That(validator.Calls).IsEqualTo(0);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task AdapterDoesNotSpendCapabilityBudgetOnExternalVersions(bool enabled)
    {
        var calls = 0;
        var validator = new BuiltInRegistryResourceValidator(new()
        {
            ResolveReference = (_, _) =>
            {
                calls++;
                throw new InvalidOperationException("The external Document must not be fetched.");
            }
        });
        var context = Context(enabled ? "Avro/1.11.0" : "AvroIDL/1.12.0", "\"int\"",
            new HashSet<string>(StringComparer.Ordinal) { "Avro/1.11.0", "Protobuf/3", "XSD/1.0" });
        context = context with
        {
            Versions =
            [
                context.Versions[0] with
                {
                    Document = new RegistryDocument(Array.Empty<byte>()),
                    ExternalDocument = new Uri("https://documents.example/schema")
                }
            ],
            Limits = new RegistryLimits { Json = new RegistryJsonLimits { MaxNodes = 2 } }
        };

        var result = (await validator.ValidateAsync(context))["v1"];

        await Assert.That(result.Format).IsEqualTo(RegistryValidationStatus.Unsupported);
        await Assert.That(result.FormatReason!).Contains("reference.external");
        await Assert.That(result.Compatibility).IsEqualTo(RegistryValidationStatus.NotRequested);
        await Assert.That(calls).IsEqualTo(0);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task AdapterDoesNotResolveUnadvertisedFormatOutsideEnabledChoices(bool enableAnotherFormat)
    {
        var calls = new List<string>();
        var validator = new BuiltInRegistryResourceValidator(new()
        {
            ResolveReference = (uri, _) =>
            {
                calls.Add(uri);
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>("record Imported { string value; }"u8.ToArray());
            }
        });
        var enabled = new HashSet<string>(StringComparer.Ordinal);
        if (enableAnotherFormat)
        {
            enabled.Add("Protobuf/3");
        }

        var result = (await validator.ValidateAsync(Context("AvroIDL/1.12.0", ImportedIdl, enabled)))["v1"];

        await Assert.That(result.Format).IsEqualTo(RegistryValidationStatus.Unsupported);
        await Assert.That(result.FormatReason).IsNotNullOrEmpty();
        await Assert.That(result.Compatibility).IsEqualTo(RegistryValidationStatus.NotRequested);
        await Assert.That(calls).IsEmpty();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task AdapterUsesExplicitProtobufSourceTreesOnlyForEligibleExactVersions(bool enabled)
    {
        var configured = new List<string>();
        var imports = new List<string>();
        var validator = new BuiltInRegistryResourceValidator(new()
        {
            ResolveReference = (_, _) => throw new InvalidOperationException("The URI resolver must not run.")
        }, version =>
        {
            configured.Add(version.VersionId);
            return version.VersionId == "unmapped" ? null :
                new(version.VersionId == "cycle" ? "types.proto" : "app/service.proto", (name, _) =>
                {
                    imports.Add(version.VersionId + ":" + name);
                    return ValueTask.FromResult<ReadOnlyMemory<byte>?>(
                        "syntax='proto3'; package p; message Row {}"u8.ToArray());
                });
        });
        var context = Context("gRPC/proto3", ImportedGrpc,
            enabled ? new HashSet<string>(StringComparer.Ordinal) { "gRPC/proto3" } : new HashSet<string>(StringComparer.Ordinal));
        var version = context.Versions[0];
        var results = await validator.ValidateAsync(context with
        {
            Versions =
            [
                version,
                version with { VersionId = "cycle" },
                version with { VersionId = "unmapped" },
                version with { VersionId = "external", ExternalDocument = new Uri("https://registry.example/external.proto") }
            ]
        });

        await Assert.That(results["external"].Format).IsEqualTo(RegistryValidationStatus.Unsupported);
        if (enabled)
        {
            await Assert.That(results["v1"].Format).IsEqualTo(RegistryValidationStatus.Valid);
            await Assert.That(results["cycle"].Format).IsEqualTo(RegistryValidationStatus.Invalid);
            await Assert.That(results["cycle"].FormatReason!).Contains("dependency.cycle");
            await Assert.That(results["unmapped"].Format).IsEqualTo(RegistryValidationStatus.Indeterminate);
            await Assert.That(results["unmapped"].FormatReason!).Contains("dependency.source_tree");
            await Assert.That(configured.SequenceEqual(["v1", "cycle", "unmapped"])).IsTrue();
            await Assert.That(imports.SequenceEqual(["v1:types.proto"])).IsTrue();
        }
        else
        {
            await Assert.That(results.Values.All(value => value.Format == RegistryValidationStatus.Unsupported)).IsTrue();
            await Assert.That(configured).IsEmpty();
            await Assert.That(imports).IsEmpty();
        }
    }

    [Test]
    [Arguments(false, true, "application/yaml", RegistryValidationStatus.Unsupported, 0)]
    [Arguments(true, false, "application/yaml", RegistryValidationStatus.Unsupported, 0)]
    [Arguments(true, true, "application/yaml", RegistryValidationStatus.Valid, 1)]
    [Arguments(true, true, "application/json", RegistryValidationStatus.Invalid, 0)]
    public async Task AdapterHttpApiValidationUsesVersionMediaTypeAndExplicitDependencyPolicy(
        bool optedIn, bool enabled, string contentType, RegistryValidationStatus expected, int expectedCalls)
    {
        const string format = "OpenAPI/3.1";
        const string source = """
            openapi: 3.1.1
            info: { title: Receipts, version: '1' }
            paths:
              /receipts:
                $ref: ./path.json
            """;
        var calls = new List<string>();
        var adapter = new BuiltInRegistryResourceValidator(new()
        {
            DocumentUri = new Uri("https://registry.example/apis/root.yaml"),
            DocumentContentType = "application/json",
            ResolveApiDocumentReference = (uri, _) =>
            {
                calls.Add(uri);
                return ValueTask.FromResult<ApiOperationDependencyDocument?>(new(
                    """{"get":{"responses":{"200":{"description":"OK"}}}}"""u8.ToArray(), "application/json"));
            },
            ResolveReference = (_, _) => throw new InvalidOperationException("The byte-only resolver must not run.")
        })
        { EnableHttpApi = optedIn };
        var context = CompatibilityContext(format, source, null);
        var candidate = context.Versions[0] with
        {
            Metadata = RegistryJson.Parse($"{{\"format\":\"{format}\",\"ancestorid\":\"v1\",\"contenttype\":\"{contentType}\"}}")
        };
        var outcomes = await adapter.ValidateAsync(context with
        {
            EnabledFormats = enabled ? new HashSet<string>(StringComparer.Ordinal) { format } : new HashSet<string>(StringComparer.Ordinal),
            Versions = [candidate]
        });

        await Assert.That(adapter.Formats.Where(item => item == format || item is "OpenAPI/3.0" or "Swagger/2.0").Count())
            .IsEqualTo(optedIn ? 3 : 0);
        await Assert.That(adapter.Compatibilities.ContainsKey(format)).IsFalse();
        await Assert.That(outcomes["v1"].Format).IsEqualTo(expected);
        await Assert.That(outcomes["v1"].Compatibility).IsEqualTo(RegistryValidationStatus.Unsupported);
        await Assert.That(calls.SequenceEqual(expectedCalls == 1 ? ["https://registry.example/apis/path.json"] : [])).IsTrue();
    }

    [Test]
    [Arguments("WSDL/1.1", false, true, "text/xml", RegistryValidationStatus.Unsupported, 0)]
    [Arguments("WSDL/2.0", true, false, "application/wsdl+xml", RegistryValidationStatus.Unsupported, 0)]
    [Arguments("WSDL/1.1", true, true, "text/xml", RegistryValidationStatus.Valid, 1)]
    [Arguments("WSDL/2.0", true, true, "application/wsdl+xml", RegistryValidationStatus.Valid, 1)]
    [Arguments("WSDL/1.1", true, true, "application/wsdl+xml", RegistryValidationStatus.Unsupported, 0)]
    public async Task AdapterWsdlUsesCallerImportsOnlyWhenBothFormatGatesAllowIt(
        string format, bool optedIn, bool enabled, string contentType, RegistryValidationStatus expected, int expectedCalls)
    {
        var (ns, root) = format == "WSDL/1.1"
            ? ("http://schemas.xmlsoap.org/wsdl/", "definitions")
            : ("http://www.w3.org/ns/wsdl", "description");
        var source = $"""
            <{root} xmlns="{ns}" targetNamespace="urn:root">
              <import namespace="urn:imported" location="part.wsdl"/>
            </{root}>
            """;
        var imported = Encoding.UTF8.GetBytes($"""<{root} xmlns="{ns}" targetNamespace="urn:imported"/>""");
        var calls = new List<string>();
        var adapter = new BuiltInRegistryResourceValidator(new()
        {
            DocumentUri = new Uri("https://registry.example/apis/root.wsdl"),
            DocumentContentType = "application/json",
            ResolveReference = (uri, _) =>
            {
                calls.Add(uri);
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(imported);
            }
        })
        { EnableWsdl = optedIn };
        var context = CompatibilityContext(format, source, null) with
        {
            EnabledFormats = enabled ? new HashSet<string>(StringComparer.Ordinal) { format } : new HashSet<string>(StringComparer.Ordinal)
        };
        var candidate = context.Versions[0] with
        {
            Metadata = RegistryJson.Parse($"{{\"format\":\"{format}\",\"ancestorid\":\"v1\",\"contenttype\":\"{contentType}\"}}")
        };
        var outcomes = await adapter.ValidateAsync(context with { Versions = [candidate] });

        await Assert.That(adapter.Formats.Contains(format)).IsEqualTo(optedIn);
        await Assert.That(adapter.Compatibilities.ContainsKey(format)).IsFalse();
        await Assert.That(outcomes["v1"].Format).IsEqualTo(expected);
        await Assert.That(outcomes["v1"].Compatibility).IsEqualTo(RegistryValidationStatus.Unsupported);
        await Assert.That(calls.SequenceEqual(expectedCalls == 1 ? ["https://registry.example/apis/part.wsdl"] : [])).IsTrue();
    }

    [Test]
    [Arguments(false, true, false, RegistryValidationStatus.Unsupported, 0)]
    [Arguments(true, false, false, RegistryValidationStatus.Unsupported, 0)]
    [Arguments(true, true, false, RegistryValidationStatus.Valid, 1)]
    [Arguments(true, true, true, RegistryValidationStatus.Indeterminate, 1)]
    public async Task AdapterThriftUsesNativeIncludePolicyOnlyForEnabledFormats(
        bool optedIn, bool enabled, bool denied, RegistryValidationStatus expected, int expectedCalls)
    {
        const string format = "Thrift";
        const string source = "include 'common.thrift' service Receipts { common.Id get() }";
        var origin = new Uri("file:///idl/app/entry.thrift");
        var imports = new List<(Uri, string)>();
        var adapter = new BuiltInRegistryResourceValidator(new()
        {
            DocumentUri = origin,
            ResolveReference = (_, _) => throw new InvalidOperationException("The URI resolver must not run."),
            ResolveThriftInclude = (containing, path, _) =>
            {
                imports.Add((containing, path));
                if (denied) { throw new UnauthorizedAccessException("Internal policy detail."); }
                return ValueTask.FromResult<ApiOperationDependencyDocument?>(new(
                    "typedef i32 Id"u8.ToArray(), "text/plain")
                { EffectiveUri = "file:///idl/search/common.thrift" });
            }
        })
        { EnableThrift = optedIn };
        var context = CompatibilityContext(format, source, null) with
        {
            EnabledFormats = enabled ? new HashSet<string>(StringComparer.Ordinal) { format } : new HashSet<string>(StringComparer.Ordinal)
        };
        var outcomes = await adapter.ValidateAsync(context);

        await Assert.That(adapter.Formats.Contains(format)).IsEqualTo(optedIn);
        await Assert.That(adapter.Compatibilities.ContainsKey(format)).IsFalse();
        await Assert.That(outcomes["v1"].Format).IsEqualTo(expected);
        await Assert.That(outcomes["v1"].Compatibility).IsEqualTo(RegistryValidationStatus.Unsupported);
        await Assert.That(imports.SequenceEqual(expectedCalls == 1 ? [(origin, "common.thrift")] : [])).IsTrue();
        if (denied)
        {
            await Assert.That(outcomes["v1"].FormatReason)
                .IsEqualTo("dependency.denied at $/include: Caller policy denied access to a Thrift include.");
        }
    }

    [Test]
    [Arguments(false, true, false, RegistryValidationStatus.Unsupported, 0)]
    [Arguments(true, false, false, RegistryValidationStatus.Unsupported, 0)]
    [Arguments(true, true, false, RegistryValidationStatus.Valid, 1)]
    [Arguments(true, true, true, RegistryValidationStatus.Indeterminate, 1)]
    public async Task AdapterOpenRpcImportsRequireExplicitFormatAndCapabilityOptIn(
        bool optedIn, bool enabled, bool denied, RegistryValidationStatus expected, int expectedCalls)
    {
        const string format = "OpenRPC/1.4";
        const string source = """
            {"openrpc":"1.4.0","info":{"title":"Receipts","version":"1"},"methods":[{"$ref":"./get.json"}]}
            """;
        var imports = new List<string>();
        var adapter = new BuiltInRegistryResourceValidator(new()
        {
            DocumentUri = new Uri("https://registry.example/apis/receipts.json"),
            ResolveReference = (uri, _) =>
            {
                imports.Add(uri);
                if (denied) { throw new UnauthorizedAccessException("Internal policy detail."); }
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>("""{"name":"Get","params":[]}"""u8.ToArray());
            }
        })
        { EnableOpenRpc = optedIn };
        var context = CompatibilityContext(format, source, null) with
        {
            EnabledFormats = enabled ? new HashSet<string>(StringComparer.Ordinal) { format } : new HashSet<string>(StringComparer.Ordinal)
        };
        var results = await adapter.ValidateAsync(context);

        await Assert.That(adapter.Formats.Contains(format)).IsEqualTo(optedIn);
        await Assert.That(adapter.Compatibilities.ContainsKey(format)).IsFalse();
        await Assert.That(results["v1"].Format).IsEqualTo(expected);
        await Assert.That(results["v1"].Compatibility).IsEqualTo(RegistryValidationStatus.Unsupported);
        await Assert.That(imports.SequenceEqual(expectedCalls == 1 ? ["https://registry.example/apis/get.json"] : [])).IsTrue();
        if (denied)
        {
            await Assert.That(results["v1"].FormatReason)
                .IsEqualTo("dependency.denied at $/methods/0/$ref: Caller policy denied the API document reference.");
        }
    }

    [Test]
    [Arguments("GraphQL/September2025", "application/graphql; charset=iso-8859-1", "\"Caf\u00e9\" type Query { f: String }", true)]
    [Arguments("Thrift", "text/plain; charset=iso-8859-1", "const string Greeting = 'Caf\u00e9'; service Catalog { void Read() }", true)]
    [Arguments("Thrift", "text/plain", "const string Greeting = 'Caf\u00e9'; service Catalog { void Read() }", false)]
    public async Task AdapterUsesVersionCharsetForGraphQlAndThrift(
        string format, string mediaType, string source, bool valid)
    {
        var adapter = new BuiltInRegistryResourceValidator() { EnableThrift = true };
        var context = CompatibilityContext(format, source, null);
        var candidate = context.Versions[0] with
        {
            Metadata = RegistryJson.Parse($"{{\"format\":\"{format}\",\"ancestorid\":\"v1\",\"contenttype\":\"{mediaType}\"}}"),
            Document = new RegistryDocument(Encoding.Latin1.GetBytes(source))
        };
        var result = await adapter.ValidateAsync(context with { Versions = [candidate] });

        await Assert.That(result["v1"].Format).IsEqualTo(valid ? RegistryValidationStatus.Valid : RegistryValidationStatus.Invalid);
    }

    [Test]
    [Arguments("GraphQL/September2025", "type Query { find: String }", RegistryValidationStatus.Valid)]
    [Arguments("GraphQL/September2025", "type Query { find: Missing }", RegistryValidationStatus.Invalid)]
    [Arguments("GraphQLIntrospection/September2025", """{"data":{"__schema":null}}""", RegistryValidationStatus.Invalid)]
    public async Task AdapterValidatesGraphQlFormatsWithoutAdvertisingCompatibility(
        string format, string source, RegistryValidationStatus expected)
    {
        var adapter = new BuiltInRegistryResourceValidator(new()
        {
            ResolveReference = (_, _) => throw new InvalidOperationException("GraphQL validation must not acquire dependencies.")
        });
        var context = CompatibilityContext(format, source, null);
        var outcomes = await adapter.ValidateAsync(context);

        await Assert.That(adapter.Formats.Contains(format)).IsTrue();
        await Assert.That(adapter.Compatibilities.ContainsKey(format)).IsFalse();
        await Assert.That(outcomes["v1"].Format).IsEqualTo(expected);
        await Assert.That(outcomes["v1"].Compatibility).IsEqualTo(RegistryValidationStatus.Unsupported);
    }

    [Test]
    [Arguments(false, false, RegistryValidationStatus.Unsupported)]
    [Arguments(true, false, RegistryValidationStatus.Valid)]
    [Arguments(true, true, RegistryValidationStatus.Indeterminate)]
    public async Task AdapterValidatesAvroIdlUsingOnlyCallerAuthorizedImports(
        bool enabled, bool denied, RegistryValidationStatus expected)
    {
        const string format = "AvroIDL/1.12.0";
        const string source = """protocol Receipts { import idl "shared.avdl"; Receipt get(); }""";
        var imports = new List<string>();
        var adapter = new BuiltInRegistryResourceValidator(new()
        {
            DocumentUri = new Uri("https://registry.example/apis/receipts.avdl"),
            ResolveReference = (uri, _) =>
            {
                imports.Add(uri);
                if (denied) { throw new UnauthorizedAccessException("Internal policy detail."); }
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(
                    "protocol Shared { record Receipt {} }"u8.ToArray());
            }
        }, getProtobufSourceTree: null, getDescriptorResolver: null, enableAvroIdl: true);
        var context = CompatibilityContext(format, source, null) with
        {
            EnabledFormats = enabled ? new HashSet<string>(StringComparer.Ordinal) { format } : new HashSet<string>(StringComparer.Ordinal)
        };
        var results = await adapter.ValidateAsync(context);

        await Assert.That(adapter.Formats.Contains(format)).IsTrue();
        await Assert.That(adapter.Compatibilities.ContainsKey(format)).IsFalse();
        await Assert.That(results["v1"].Compatibility).IsEqualTo(RegistryValidationStatus.Unsupported);
        await Assert.That(results["v1"].Format).IsEqualTo(expected);
        await Assert.That(imports.SequenceEqual(enabled ? ["https://registry.example/apis/shared.avdl"] : [])).IsTrue();
        if (denied)
        {
            await Assert.That(results["v1"].FormatReason)
                .IsEqualTo("dependency.denied at $/import: Caller policy denied access to an Avro IDL import.");
        }
    }

    [Test]
    [Arguments(false, "Receipt", "application/json", RegistryValidationStatus.Unsupported)]
    [Arguments(true, "Receipt", "application/json", RegistryValidationStatus.Valid)]
    [Arguments(true, "Missing", "application/json", RegistryValidationStatus.Invalid)]
    [Arguments(true, "Receipt", "text/plain", RegistryValidationStatus.Unsupported)]
    public async Task AdapterSupportsAvroProtocolFormatWithoutAdvertisingCompatibility(
        bool enabled, string response, string contentType, RegistryValidationStatus expected)
    {
        const string format = "AvroProtocol/1.12.0";
        var source = $$$$"""
            {"protocol":"Receipts","types":[{"type":"record","name":"Receipt","fields":[]}],
             "messages":{"Get":{"request":[],"response":"{{{{response}}}}"}}}
            """;
        var adapter = new BuiltInRegistryResourceValidator();
        var context = CompatibilityContext(format, source, null) with
        {
            EnabledFormats = enabled ? new HashSet<string>(StringComparer.Ordinal) { format } : new HashSet<string>(StringComparer.Ordinal)
        };
        var candidate = context.Versions[0] with
        {
            Metadata = RegistryJson.Parse($"{{\"format\":\"{format}\",\"ancestorid\":\"v1\",\"contenttype\":\"{contentType}\"}}")
        };
        var outcomes = await adapter.ValidateAsync(context with { Versions = [candidate] });

        await Assert.That(adapter.Formats.Contains(format)).IsTrue();
        await Assert.That(adapter.Compatibilities.ContainsKey(format)).IsFalse();
        await Assert.That(outcomes["v1"].Format).IsEqualTo(expected);
        await Assert.That(outcomes["v1"].Compatibility).IsEqualTo(RegistryValidationStatus.Unsupported);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task AdapterDescriptorResolutionIsOptInAndUsesTheExactCandidate(bool enabled)
    {
        const string format = "gRPC/descriptor-set";
        const string descriptorFile =
            "0A0C73616D706C652E70726F746F120673616D706C6522090A0752657175657374220A0A08526573706F6E7365" +
            "32300A044563686F12280A03476574120F2E73616D706C652E526571756573741A102E73616D706C652E526573706F6E7365620670726F746F33";
        var bundled = Convert.FromHexString("0A67" + descriptorFile);
        var needsImport = Convert.FromHexString("0A74" + descriptorFile + "1A0B74797065732E70726F746F");
        var dependency = Convert.FromHexString("0A150A0B74797065732E70726F746F620670726F746F33");
        var candidates = new List<string>();
        var names = new List<string>();
        var adapter = new BuiltInRegistryResourceValidator(new()
        {
            ResolveReference = (_, _) => throw new InvalidOperationException("Descriptor validation must not fall back to URI acquisition.")
        }, getProtobufSourceTree: null, version =>
        {
            candidates.Add(version.VersionId);
            return version.VersionId is not ("resolved" or "denied") ? null : (name, _) =>
            {
                names.Add(name);
                if (version.VersionId == "denied") { throw new UnauthorizedAccessException("Internal policy detail."); }
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(dependency);
            };
        });
        var context = CompatibilityContext(format, "", null);
        var seed = context.Versions[0];
        var result = await adapter.ValidateAsync(context with
        {
            EnabledFormats = enabled ? new HashSet<string>(StringComparer.Ordinal) { format } : new HashSet<string>(StringComparer.Ordinal),
            Versions =
            [
                seed with { Document = new RegistryDocument(bundled) },
                seed with { VersionId = "resolved", Document = new RegistryDocument(needsImport) },
                seed with { VersionId = "unmapped", Document = new RegistryDocument(needsImport) },
                seed with { VersionId = "denied", Document = new RegistryDocument(needsImport) },
                seed with { VersionId = "external", ExternalDocument = new Uri("https://registry.example/types.bin") }
            ]
        });

        await Assert.That(adapter.Formats.Contains(format)).IsTrue();
        await Assert.That(new BuiltInRegistryResourceValidator().Formats.Contains(format)).IsFalse();
        await Assert.That(adapter.Compatibilities.ContainsKey(format)).IsFalse();
        await Assert.That(result.Values.All(version => version.Compatibility == RegistryValidationStatus.Unsupported)).IsTrue();
        await Assert.That(result["external"].Format).IsEqualTo(RegistryValidationStatus.Unsupported);
        await Assert.That(result["v1"].Format).IsEqualTo(enabled ? RegistryValidationStatus.Valid : RegistryValidationStatus.Unsupported);
        await Assert.That(result["resolved"].Format).IsEqualTo(enabled ? RegistryValidationStatus.Valid : RegistryValidationStatus.Unsupported);
        await Assert.That(result["unmapped"].Format).IsEqualTo(enabled ? RegistryValidationStatus.Indeterminate : RegistryValidationStatus.Unsupported);
        await Assert.That(result["denied"].Format).IsEqualTo(enabled ? RegistryValidationStatus.Indeterminate : RegistryValidationStatus.Unsupported);
        if (enabled)
        {
            await Assert.That(result["denied"].FormatReason)
                .IsEqualTo("dependency.denied at $/file/dependency: Caller policy denied access to a Protobuf descriptor dependency.");
        }
        await Assert.That(candidates.SequenceEqual(enabled ? ["v1", "resolved", "unmapped", "denied"] : Array.Empty<string>())).IsTrue();
        await Assert.That(names.SequenceEqual(enabled ? ["types.proto", "types.proto"] : Array.Empty<string>())).IsTrue();
    }

    [Test]
    public async Task AdapterDoesNotTreatEqualProtobufSourcesWithImportsAsCompatible()
    {
        var configured = new List<string>();
        var validator = new BuiltInRegistryResourceValidator(new()
        {
            ResolveReference = (_, _) => throw new InvalidOperationException("Compatibility must not use the URI resolver.")
        }, version =>
        {
            configured.Add(version.VersionId);
            return new("app/" + version.VersionId + ".proto", (_, _) =>
                ValueTask.FromResult<ReadOnlyMemory<byte>?>("syntax='proto3'; package p; message Row {}"u8.ToArray()));
        });
        var context = CompatibilityContext("gRPC/proto3", ImportedGrpc, null);
        var root = context.Versions[0];
        var child = root with { VersionId = "v2" };
        var results = await validator.ValidateAsync(context with { Versions = [root, child] });

        await Assert.That(results["v1"].Format).IsEqualTo(RegistryValidationStatus.Valid);
        await Assert.That(results["v2"].Format).IsEqualTo(RegistryValidationStatus.Valid);
        await Assert.That(results["v2"].Compatibility).IsEqualTo(RegistryValidationStatus.Indeterminate);
        await Assert.That(results["v2"].CompatibilityReason!).Contains("compatibility.dependencies");
        await Assert.That(configured.SequenceEqual(["v1", "v2"])).IsTrue();
    }

    [Test]
    [Arguments("disabled")]
    [Arguments("enabled")]
    [Arguments("enabled-different-case")]
    [Arguments("unrestricted")]
    public async Task AdapterHonorsEnabledChoicesBeforeResolvingReferences(string choice)
    {
        var calls = new List<string>();
        var validator = new BuiltInRegistryResourceValidator(new()
        {
            DocumentUri = new Uri("https://schemas.example/root.proto"),
            ResolveReference = (uri, _) =>
            {
                calls.Add(uri);
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(
                    "syntax='proto3'; package p; message Row {}"u8.ToArray());
            }
        });
        IReadOnlySet<string>? enabled = choice switch
        {
            "disabled" => new HashSet<string>(StringComparer.Ordinal),
            "enabled" => new HashSet<string>(StringComparer.Ordinal) { "gRPC/proto3" },
            "enabled-different-case" => new HashSet<string>(StringComparer.Ordinal) { "grpc/PROTO3" },
            "unrestricted" => null,
            _ => throw new ArgumentOutOfRangeException(nameof(choice))
        };
        var context = Context("gRPC/proto3", ImportedGrpc, enabled);
        var result = (await validator.ValidateAsync(context))["v1"];

        await Assert.That(result.Compatibility).IsEqualTo(RegistryValidationStatus.NotRequested);
        if (choice == "disabled")
        {
            await Assert.That(result.Format).IsEqualTo(RegistryValidationStatus.Unsupported);
            await Assert.That(result.FormatReason).IsNotNullOrEmpty();
            await Assert.That(calls).IsEmpty();
        }
        else
        {
            await Assert.That(result.Format).IsEqualTo(RegistryValidationStatus.Valid);
            await Assert.That(result.FormatReason).IsNull();
            await Assert.That(calls.SequenceEqual(["https://schemas.example/types.proto"])).IsTrue();
        }
    }

    [Test]
    [Arguments("Protobuf/3", "Protobuf/3")]
    [Arguments("Protobuf/3", "protobuf/3")]
    [Arguments("prOTObuF/3", "PROTOBUF/3")]
    public async Task AdapterComparesEnabledFormatIdentifiersIgnoringCase(string format, string enabledFormat)
    {
        var context = Context(format, "syntax='proto3'; message Value { string name = 1; }",
            new HashSet<string>(StringComparer.Ordinal) { enabledFormat });
        var result = (await new BuiltInRegistryResourceValidator().ValidateAsync(context))["v1"];

        await Assert.That(result.Format).IsEqualTo(RegistryValidationStatus.Valid);
        await Assert.That(result.FormatReason).IsNull();
    }

    [Test]
    [Arguments(2, false)]
    [Arguments(3, true)]
    [Arguments(4, true)]
    public async Task AdapterBoundsCaseInsensitiveCapabilityChoiceWork(int maxNodes, bool expected)
    {
        var context = Context("Avro/1.11.0", "\"int\"",
            new HashSet<string>(StringComparer.Ordinal) { "Avro/1.11.0", "Protobuf/3", "XSD/1.0" }) with
        {
            Limits = new RegistryLimits { Json = new RegistryJsonLimits { MaxNodes = maxNodes } }
        };
        var validator = new BuiltInRegistryResourceValidator();
        if (!expected)
        {
            var failure = await Assert.That(async () => await validator.ValidateAsync(context))
                .Throws<RegistryException>() ?? throw new InvalidOperationException("Expected a capability work limit.");
            await Assert.That(failure.Diagnostic.Code).IsEqualTo("operation_limit");
            return;
        }

        var result = (await validator.ValidateAsync(context))["v1"];
        await Assert.That(result.Format).IsEqualTo(RegistryValidationStatus.Valid);
    }

    [Test]
    [Arguments(55, false)]
    [Arguments(56, true)]
    [Arguments(57, true)]
    public async Task AdapterBoundsCaseInsensitiveCapabilityChoiceBytes(int maxBytes, bool expected)
    {
        var context = Context("Avro/1.11.0", "\"int\"",
            new HashSet<string>(StringComparer.Ordinal) { "Avro/1.11.0", "Protobuf/3", "XSD/1.0" }) with
        {
            Limits = new RegistryLimits { MaxWorkingSetBytes = maxBytes }
        };
        var validator = new BuiltInRegistryResourceValidator();
        if (!expected)
        {
            var failure = await Assert.That(async () => await validator.ValidateAsync(context))
                .Throws<RegistryException>() ?? throw new InvalidOperationException("Expected a capability work limit.");
            await Assert.That(failure.Diagnostic.Code).IsEqualTo("operation_limit");
            return;
        }

        var result = (await validator.ValidateAsync(context))["v1"];
        await Assert.That(result.Format).IsEqualTo(RegistryValidationStatus.Valid);
    }

    [Test]
    [Arguments(2, false)]
    [Arguments(3, true)]
    [Arguments(4, true)]
    public async Task AdapterSharesCapabilityChoiceBudgetAcrossFormatsAndModes(int maxNodes, bool expected)
    {
        var model = RegistryModel.Compile(RegistryJson.Parse("""
            {"groups":{"sets":{"singular":"set","resources":{"schemas":{"singular":"schema",
              "validateformat":true,"validatecompatibility":true}}}}}
            """));
        var group = model.Groups["sets"];
        var version = new RegistryVersionCandidate("v1",
            RegistryJson.Parse("""{"format":"Avro/1.11.0","ancestorid":"v1"}"""),
            new RegistryDocument(Encoding.UTF8.GetBytes("\"int\"")), null);
        var context = new RegistryResourceValidationContext(group.Resources["schemas"], group,
            RegistryJson.Parse("{}"), RegistryJson.Parse("""{"compatibility":"backward"}"""),
            [version], new RegistryLimits { Json = new RegistryJsonLimits { MaxNodes = maxNodes } })
        {
            EnabledFormats = new HashSet<string>(StringComparer.Ordinal) { "avro/1.11.0", "XSD/1.0" },
            EnabledCompatibilities = new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal)
            {
                ["Avro/*"] = new HashSet<string>(StringComparer.Ordinal) { "BACKWARD" }
            }
        };
        var validator = new BuiltInRegistryResourceValidator();
        if (!expected)
        {
            var failure = await Assert.That(async () => await validator.ValidateAsync(context))
                .Throws<RegistryException>() ?? throw new InvalidOperationException("Expected a capability work limit.");
            await Assert.That(failure.Diagnostic.Code).IsEqualTo("operation_limit");
            return;
        }

        var result = (await validator.ValidateAsync(context))["v1"];
        await Assert.That(result.Format).IsEqualTo(RegistryValidationStatus.Valid);
        await Assert.That(result.Compatibility).IsEqualTo(RegistryValidationStatus.Valid);
    }

    [Test]
    public async Task AdapterObservesCancellationWhileNormalizingCapabilityChoices()
    {
        using var cancellation = new CancellationTokenSource();
        var enabled = new CancelingChoiceSet(cancellation);
        var context = Context("gRPC/proto3", ImportedGrpc, enabled);
        var calls = 0;
        var validator = new BuiltInRegistryResourceValidator(new()
        {
            DocumentUri = new Uri("https://schemas.example/root.proto"),
            ResolveReference = (_, _) =>
            {
                calls++;
                throw new InvalidOperationException("Cancellation must stop validation.");
            }
        });

        await Assert.That(async () => await validator.ValidateAsync(context, cancellation.Token))
            .Throws<OperationCanceledException>();

        await Assert.That(cancellation.IsCancellationRequested).IsTrue();
        await Assert.That(enabled.Yielded).IsEqualTo(2);
        await Assert.That(calls).IsEqualTo(0);
    }

    [Test]
    [Arguments("backward", "backward", true)]
    [Arguments("backward", "BACKWARD", true)]
    [Arguments("BaCkWaRd", "backward", true)]
    [Arguments("forward_transitive", "FORWARD_TRANSITIVE", true)]
    [Arguments("backward", "bacKward", false)]
    [Arguments("backward", "forward", false)]
    public async Task AdapterComparesEnabledCompatibilityModesIgnoringCase(string mode, string enabledMode, bool enabled)
    {
        var model = RegistryModel.Compile(RegistryJson.Parse("""
            {"groups":{"sets":{"singular":"set","resources":{"schemas":{"singular":"schema",
              "validateformat":true,"validatecompatibility":true}}}}}
            """));
        var group = model.Groups["sets"];
        var version = new RegistryVersionCandidate("v1",
            RegistryJson.Parse("""{"format":"Avro/1.11.0","ancestorid":"v1"}"""),
            new RegistryDocument(Encoding.UTF8.GetBytes("\"int\"")), null);
        var context = new RegistryResourceValidationContext(group.Resources["schemas"], group,
            RegistryJson.Parse("{}"), RegistryJson.Parse("{\"compatibility\":\"" + mode + "\"}"),
            [version], new RegistryLimits())
        {
            EnabledFormats = new HashSet<string>(StringComparer.Ordinal) { "Avro/1.11.0" },
            EnabledCompatibilities = new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal)
            {
                ["aVrO/*"] = new HashSet<string>(StringComparer.Ordinal) { enabledMode }
            }
        };
        var result = (await new BuiltInRegistryResourceValidator().ValidateAsync(context))["v1"];

        await Assert.That(result.Format).IsEqualTo(RegistryValidationStatus.Valid);
        await Assert.That(result.Compatibility).IsEqualTo(enabled
            ? RegistryValidationStatus.Valid : RegistryValidationStatus.Unsupported);
        if (enabled)
        {
            await Assert.That(result.CompatibilityReason).IsNull();
        }
        else
        {
            await Assert.That(result.CompatibilityReason!).Contains("compatibility.disabled");
        }
    }

    [Test]
    [Arguments("gRPC/*", 17, false, false)]
    [Arguments("gRPC/*", 18, true, false)]
    [Arguments("gRPC/*", 19, true, false)]
    [Arguments("gRPC/*to*3", 33, false, false)]
    [Arguments("gRPC/*to*3", 34, true, false)]
    [Arguments("gRPC/*to*3", 35, true, false)]
    [Arguments("gRPC/*", 17, false, true)]
    [Arguments("gRPC/*", 18, true, true)]
    [Arguments("gRPC/*", 19, true, true)]
    [Arguments("gRPC/*to*3", 33, false, true)]
    [Arguments("gRPC/*to*3", 34, true, true)]
    [Arguments("gRPC/*to*3", 35, true, true)]
    public async Task AdapterChargesCompatibilityPatternWorkBeforeSchemaChecks(
        string pattern, int budget, bool patternFits, bool boundByOptions)
    {
        var calls = 0;
        var choices = new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal)
        {
            [pattern] = new HashSet<string>(StringComparer.Ordinal) { "backward" }
        };
        var context = CompatibilityContext("gRPC/proto3", ImportedGrpc, choices) with
        {
            Limits = new RegistryLimits { MaxSchemaSteps = boundByOptions ? 100_000 : budget }
        };
        var validator = new BuiltInRegistryResourceValidator(new()
        {
            MaxWork = boundByOptions ? budget : 100_000,
            DocumentUri = new Uri("https://schemas.example/root.proto"),
            ResolveReference = (_, _) =>
            {
                calls++;
                throw new InvalidOperationException("The budget cannot fund dependency acquisition.");
            }
        });

        if (!patternFits)
        {
            var failure = await Assert.That(async () => await validator.ValidateAsync(context))
                .Throws<RegistryException>() ?? throw new InvalidOperationException("Expected a capability work limit.");
            await Assert.That(failure.Diagnostic.Code).IsEqualTo("operation_limit");
        }
        else
        {
            var result = (await validator.ValidateAsync(context))["v1"];
            await Assert.That(result.Format).IsEqualTo(RegistryValidationStatus.Indeterminate);
            await Assert.That(result.FormatReason!).Contains("limit.work");
            await Assert.That(result.Compatibility).IsEqualTo(RegistryValidationStatus.Unsupported);
        }

        await Assert.That(calls).IsEqualTo(0);
    }

    [Test]
    public async Task AdapterReusesCompatibilityDecisionsForCaseEquivalentFormats()
    {
        var choices = new TrackingCompatibilityChoices(new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal)
        {
            ["Avro/*"] = new HashSet<string>(StringComparer.Ordinal) { "backward" }
        });
        var context = CompatibilityContext("Avro/1.11.0", "\"int\"", choices);
        context = context with
        {
            Versions =
            [
                context.Versions[0],
                new RegistryVersionCandidate("v2",
                    RegistryJson.Parse("""{"format":"aVRO/1.11.0","ancestorid":"v2"}"""),
                    new RegistryDocument(Encoding.UTF8.GetBytes("\"int\"")), null)
            ]
        };

        var results = await new BuiltInRegistryResourceValidator().ValidateAsync(context);

        foreach (var id in new[] { "v1", "v2" })
        {
            await Assert.That(results[id].Format).IsEqualTo(RegistryValidationStatus.Valid);
            await Assert.That(results[id].Compatibility).IsEqualTo(RegistryValidationStatus.Valid);
        }
        await Assert.That(choices.Enumerations).IsEqualTo(1);
        await Assert.That(choices.Yielded).IsEqualTo(1);
    }

    [Test]
    [Arguments(25, false)]
    [Arguments(26, true)]
    [Arguments(27, true)]
    public async Task AdapterSharesCompatibilityPatternWorkAcrossDistinctFormats(int budget, bool patternsFit)
    {
        var choices = new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal)
        {
            ["*"] = new HashSet<string>(StringComparer.Ordinal) { "backward" }
        };
        var context = CompatibilityContext("gRPC/proto3", ImportedGrpc, choices);
        context = context with
        {
            Versions =
            [
                context.Versions[0],
                new RegistryVersionCandidate("v2",
                    RegistryJson.Parse("""{"format":"Avro/1.11.0","ancestorid":"v2"}"""),
                    new RegistryDocument(Encoding.UTF8.GetBytes("\"int\"")), null)
            ],
            Limits = new RegistryLimits { MaxSchemaSteps = budget }
        };
        var validator = new BuiltInRegistryResourceValidator();

        if (!patternsFit)
        {
            var failure = await Assert.That(async () => await validator.ValidateAsync(context))
                .Throws<RegistryException>() ?? throw new InvalidOperationException("Expected a capability work limit.");
            await Assert.That(failure.Diagnostic.Code).IsEqualTo("operation_limit");
            return;
        }

        var results = await validator.ValidateAsync(context);
        foreach (var id in new[] { "v1", "v2" })
        {
            await Assert.That(results[id].Format).IsEqualTo(RegistryValidationStatus.Indeterminate);
            await Assert.That(results[id].FormatReason!).Contains("limit.work");
            await Assert.That(results[id].Compatibility).IsEqualTo(RegistryValidationStatus.Unsupported);
        }
    }

    [Test]
    public async Task AdapterObservesCancellationWhileMatchingCompatibilityPatterns()
    {
        using var cancellation = new CancellationTokenSource();
        var choices = new TrackingCompatibilityChoices(new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal)
        {
            ["XSD/*"] = new HashSet<string>(StringComparer.Ordinal) { "backward" },
            ["JsonStructure/*"] = new HashSet<string>(StringComparer.Ordinal) { "backward" }
        }, cancellation);
        var calls = 0;
        var validator = new BuiltInRegistryResourceValidator(new()
        {
            DocumentUri = new Uri("https://schemas.example/root.proto"),
            ResolveReference = (_, _) =>
            {
                calls++;
                throw new InvalidOperationException("Cancellation must stop validation.");
            }
        });

        await Assert.That(async () => await validator.ValidateAsync(
            CompatibilityContext("gRPC/proto3", ImportedGrpc, choices), cancellation.Token))
            .Throws<OperationCanceledException>();

        await Assert.That(cancellation.IsCancellationRequested).IsTrue();
        await Assert.That(choices.Enumerations).IsEqualTo(1);
        await Assert.That(choices.Yielded).IsEqualTo(2);
        await Assert.That(calls).IsEqualTo(0);
    }

    [Test]
    public async Task AdapterDoesNotMatchCompatibilityForExternalOrDisabledVersions()
    {
        var choices = new TrackingCompatibilityChoices(new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal)
        {
            ["gRPC/*"] = new HashSet<string>(StringComparer.Ordinal) { "backward" }
        });
        var calls = 0;
        var validator = new BuiltInRegistryResourceValidator(new()
        {
            DocumentUri = new Uri("https://schemas.example/root.proto"),
            ResolveReference = (_, _) =>
            {
                calls++;
                throw new InvalidOperationException("Unavailable Documents must not be validated.");
            }
        });
        var context = CompatibilityContext("gRPC/proto3", ImportedGrpc, choices);
        context = context with
        {
            Versions =
            [
                context.Versions[0] with
                {
                    Document = new RegistryDocument(Array.Empty<byte>()),
                    ExternalDocument = new Uri("https://documents.example/root.proto")
                },
                new RegistryVersionCandidate("v2",
                    RegistryJson.Parse("""{"format":"gRPC/proto3","ancestorid":"v2"}"""),
                    new RegistryDocument(Encoding.UTF8.GetBytes(ImportedGrpc)), null)
            ],
            EnabledFormats = new HashSet<string>(StringComparer.Ordinal),
            Limits = new RegistryLimits { MaxSchemaSteps = 1 }
        };

        var results = await validator.ValidateAsync(context);

        await Assert.That(results["v1"].Format).IsEqualTo(RegistryValidationStatus.Unsupported);
        await Assert.That(results["v1"].FormatReason!).Contains("reference.external");
        await Assert.That(results["v2"].Format).IsEqualTo(RegistryValidationStatus.Unsupported);
        await Assert.That(results["v2"].FormatReason!).Contains("format.disabled");
        await Assert.That(choices.Enumerations).IsEqualTo(0);
        await Assert.That(calls).IsEqualTo(0);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task CompatibilityPatternBudgetExhaustionRejectsPublicationAtomically(bool strict)
    {
        var engine = ValidatingEngine(strict: strict, limits: new() { MaxSchemaSteps = 1 });
        var beforeEvents = (await engine.ReadEventBatchesAsync(Writer())).Count;

        await ExpectCode(() => Send(engine, RegistryAction.Replace, "/sets/g/schemas/s$details", """
            {"versionid":"v1","format":"Avro/1.11.0","schema":"int","meta":{"compatibility":"backward"}}
            """), "operation_limit");

        await Assert.That((await Send(engine, RegistryAction.Read, "/")).Metadata!.RootElement
            .GetProperty("setscount").GetInt32()).IsEqualTo(0);
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(beforeEvents);
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task UnsupportedResourcesDoNotExhaustTheSchemaValidationBudget(bool strict, bool disableOfferedFormat)
    {
        var engine = ValidatingEngine(strict: strict, limits: new() { MaxSchemaSteps = 1 },
            validateCompatibility: false, allowCapabilityUpdates: disableOfferedFormat);
        if (disableOfferedFormat)
        {
            await Send(engine, RegistryAction.Patch, "/capabilities", """{"formats":[],"compatibilities":{}}""");
        }
        var beforeEvents = (await engine.ReadEventBatchesAsync(Writer())).Count;
        var format = disableOfferedFormat ? "Avro/1.11.0" : "example/unknown";
        var input = """
            {"sets":{"g":{"schemas":{
              "a":{"format":"<format>","schema":"first"},
              "b":{"format":"<format>","schema":"second"}
            }}}}
            """.Replace("<format>", format, StringComparison.Ordinal);
        if (strict)
        {
            await ExpectCode(() => Send(engine, RegistryAction.Replace, "/", input), "format_unknown");
            await Assert.That((await Send(engine, RegistryAction.Read, "/")).Metadata!.RootElement
                .GetProperty("setscount").GetInt32()).IsEqualTo(0);
            await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(beforeEvents);
            return;
        }

        await Send(engine, RegistryAction.Replace, "/", input);
        foreach (var id in new[] { "a", "b" })
        {
            var metadata = (await Send(engine, RegistryAction.Read, "/sets/g/schemas/" + id + "$details"))
                .Metadata!.RootElement;
            await Assert.That(metadata.GetProperty("formatvalidated").GetBoolean()).IsFalse();
            await Assert.That(metadata.GetProperty("formatvalidatedreason").GetString()).IsNotNullOrEmpty();
        }
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(beforeEvents + 1);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task UnsupportedResourcesDoNotReduceEnabledSchemaValidationBudget(bool disableOfferedFormat)
    {
        var engine = ValidatingEngine(limits: new() { MaxSchemaSteps = 6 }, validateCompatibility: false,
            allowCapabilityUpdates: disableOfferedFormat);
        if (disableOfferedFormat)
        {
            await Send(engine, RegistryAction.Patch, "/capabilities",
                """{"formats":["Avro/1.11.0"],"compatibilities":{}}""");
        }
        var beforeEvents = (await engine.ReadEventBatchesAsync(Writer())).Count;
        var format = disableOfferedFormat ? "Protobuf/3" : "example/unknown";
        var input = """
            {"sets":{"g":{"schemas":{
              "enabled":{"format":"Avro/1.11.0","schema":"int"},
              "unsupported":{"format":"<format>","schema":"unknown"}
            }}}}
            """.Replace("<format>", format, StringComparison.Ordinal);
        await Send(engine, RegistryAction.Replace, "/", input);

        var enabled = (await Send(engine, RegistryAction.Read, "/sets/g/schemas/enabled$details"))
            .Metadata!.RootElement;
        var unsupported = (await Send(engine, RegistryAction.Read, "/sets/g/schemas/unsupported$details"))
            .Metadata!.RootElement;
        await Assert.That(enabled.GetProperty("formatvalidated").GetBoolean()).IsTrue();
        await Assert.That(unsupported.GetProperty("formatvalidated").GetBoolean()).IsFalse();
        await Assert.That(unsupported.GetProperty("formatvalidatedreason").GetString()).IsNotNullOrEmpty();
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(beforeEvents + 1);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ExternalOnlyResourcesDoNotReduceEnabledSchemaValidationBudget(bool externalFirst)
    {
        var policy = new ValidationIntegrationTests.ReferencePolicy();
        var engine = new RegistryEngine(new()
        {
            RegistryId = "external-validation-budget",
            PublicRoot = new Uri("https://registry.example"),
            Model = RegistryModel.Compile(RegistryJson.Parse("""
                {"groups":{"sets":{"singular":"set","resources":{"schemas":{"singular":"schema",
                  "validateformat":true,"validatecompatibility":false,"strictvalidation":false}}}}}
                """)),
            ResourceValidator = new BuiltInRegistryResourceValidator(),
            DocumentReferencePolicy = policy,
            Limits = new RegistryLimits { MaxSchemaSteps = 6 }
        }, new InMemoryRegistryPersistence(), new PermitPolicy());
        const string enabled = """
            "enabled":{"format":"Avro/1.11.0","schema":"int"}
            """;
        const string external = """
            "external":{"format":"Avro/1.11.0","schemaurl":"https://documents.example/schema"}
            """;
        var input = "{\"sets\":{\"g\":{\"schemas\":{" +
            (externalFirst ? external + "," + enabled : enabled + "," + external) + "}}}}";
        await Send(engine, RegistryAction.Replace, "/", input);

        var enabledMetadata = (await Send(engine, RegistryAction.Read, "/sets/g/schemas/enabled$details"))
            .Metadata!.RootElement;
        var externalMetadata = (await Send(engine, RegistryAction.Read, "/sets/g/schemas/external$details"))
            .Metadata!.RootElement;
        await Assert.That(enabledMetadata.GetProperty("formatvalidated").GetBoolean()).IsTrue();
        await Assert.That(externalMetadata.GetProperty("formatvalidated").GetBoolean()).IsFalse();
        await Assert.That(externalMetadata.GetProperty("formatvalidatedreason").GetString()!)
            .Contains("reference.external");
        await Assert.That(policy.Calls).IsEqualTo(1);
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(1);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task UnavailableVersionsDoNotReduceEnabledAdapterWorkBudget(bool enabledFirst)
    {
        var context = Context("example/unknown", "unknown",
            new HashSet<string>(StringComparer.Ordinal) { "Avro/1.11.0" });
        var unsupported = context.Versions[0];
        var enabled = new RegistryVersionCandidate("v2",
            RegistryJson.Parse("""{"format":"Avro/1.11.0"}"""),
            new RegistryDocument(Encoding.UTF8.GetBytes("\"int\"")), null);
        context = context with
        {
            Versions = enabledFirst ? [enabled, unsupported] : [unsupported, enabled],
            Limits = new RegistryLimits { MaxSchemaSteps = 6 }
        };

        var results = await new BuiltInRegistryResourceValidator().ValidateAsync(context);

        await Assert.That(results["v1"].Format).IsEqualTo(RegistryValidationStatus.Unsupported);
        await Assert.That(results["v1"].FormatReason).IsNotNullOrEmpty();
        await Assert.That(results["v2"].Format).IsEqualTo(RegistryValidationStatus.Valid);
        await Assert.That(results["v2"].FormatReason).IsNull();
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task UnavailableVersionsDoNotReduceEnabledEngineWorkBudget(bool enabledFirst, bool disableOfferedFormat)
    {
        var engine = ValidatingEngine(limits: new() { MaxSchemaSteps = 6 }, validateCompatibility: false,
            allowCapabilityUpdates: disableOfferedFormat);
        if (disableOfferedFormat)
        {
            await Send(engine, RegistryAction.Patch, "/capabilities",
                """{"formats":["Avro/1.11.0"],"compatibilities":{}}""");
        }

        var beforeEvents = (await engine.ReadEventBatchesAsync(Writer())).Count;
        var unavailableFormat = disableOfferedFormat ? "Protobuf/3" : "example/unknown";
        string Metadata(string version, bool enabled) => enabled
            ? "{\"versionid\":\"" + version + "\",\"format\":\"Avro/1.11.0\",\"schema\":\"int\"}"
            : "{\"versionid\":\"" + version + "\",\"format\":\"" + unavailableFormat + "\",\"schemabase64\":\"AAH/\"}";

        await Send(engine, RegistryAction.Replace, "/sets/g/schemas/s$details", Metadata("v1", enabledFirst));
        await Send(engine, RegistryAction.Post, "/sets/g/schemas/s$details", Metadata("v2", !enabledFirst));

        var enabledId = enabledFirst ? "v1" : "v2";
        var unavailableId = enabledFirst ? "v2" : "v1";
        var enabledMetadata = (await Send(engine, RegistryAction.Read,
            "/sets/g/schemas/s/versions/" + enabledId + "$details")).Metadata!.RootElement;
        var unavailableMetadata = (await Send(engine, RegistryAction.Read,
            "/sets/g/schemas/s/versions/" + unavailableId + "$details")).Metadata!.RootElement;
        await Assert.That(enabledMetadata.GetProperty("formatvalidated").GetBoolean()).IsTrue();
        await Assert.That(unavailableMetadata.GetProperty("formatvalidated").GetBoolean()).IsFalse();
        await Assert.That(unavailableMetadata.GetProperty("formatvalidatedreason").GetString()).IsNotNullOrEmpty();

        using var stored = (await Send(engine, RegistryAction.Read,
            "/sets/g/schemas/s/versions/" + unavailableId)).Document!.OpenRead();
        using var copy = new MemoryStream();
        await stored.CopyToAsync(copy);
        await Assert.That(copy.ToArray().SequenceEqual(new byte[] { 0, 1, 255 })).IsTrue();
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(beforeEvents + 2);
    }

    [Test]
    public async Task MixedVersionsResolveOnlyEnabledFormatDependencies()
    {
        var calls = new List<string>();
        var engine = ValidatingEngine(validateCompatibility: false, validationOptions: new()
        {
            DocumentUri = new Uri("https://schemas.example/root.proto"),
            ResolveReference = (uri, _) =>
            {
                calls.Add(uri);
                if (uri != "https://schemas.example/types.proto")
                {
                    throw new InvalidOperationException("The unadvertised format must not acquire dependencies.");
                }

                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(
                    "syntax='proto3'; package p; message Row {}"u8.ToArray());
            }
        });
        var firstBytes = Encoding.UTF8.GetBytes(ImportedIdl);
        var first = await Send(engine, RegistryAction.Replace, "/sets/g/schemas/s$details",
            "{\"versionid\":\"v1\",\"format\":\"AvroIDL/1.12.0\",\"schemabase64\":\"" +
            Convert.ToBase64String(firstBytes) + "\"}");
        await Assert.That(first.Metadata!.RootElement.GetProperty("formatvalidated").GetBoolean()).IsFalse();
        var firstReason = first.Metadata.RootElement.GetProperty("formatvalidatedreason").GetString();
        await Assert.That(firstReason!).Contains("format.unsupported");
        await Assert.That(calls).IsEmpty();

        var secondBytes = Encoding.UTF8.GetBytes(ImportedGrpc);
        var second = await Send(engine, RegistryAction.Post, "/sets/g/schemas/s$details",
            "{\"versionid\":\"v2\",\"ancestorid\":\"v1\",\"format\":\"gRPC/proto3\",\"contenttype\":\"text/plain\",\"schemabase64\":\"" +
            Convert.ToBase64String(secondBytes) + "\"}");
        await Assert.That(second.Metadata!.RootElement.GetProperty("formatvalidated").GetBoolean()).IsTrue();
        await Assert.That(calls.SequenceEqual(["https://schemas.example/types.proto"])).IsTrue();
        var firstDetails = (await Send(engine, RegistryAction.Read, "/sets/g/schemas/s/versions/v1$details"))
            .Metadata!.RootElement;
        await Assert.That(firstDetails.GetProperty("formatvalidated").GetBoolean()).IsFalse();
        await Assert.That(firstDetails.GetProperty("formatvalidatedreason").GetString()).IsEqualTo(firstReason);
        foreach (var (version, expected) in new[] { ("v1", firstBytes), ("v2", secondBytes) })
        {
            using var stored = (await Send(engine, RegistryAction.Read, "/sets/g/schemas/s/versions/" + version))
                .Document!.OpenRead();
            using var copy = new MemoryStream();
            await stored.CopyToAsync(copy);
            await Assert.That(copy.ToArray().SequenceEqual(expected)).IsTrue();
        }
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(2);
    }

    [Test]
    public async Task EnabledVersionValidationReceivesUnadvertisedAncestorMetadata()
    {
        var validator = new CapturingValidator();
        var engine = new RegistryEngine(new()
        {
            RegistryId = "mixed-capability-versions",
            PublicRoot = new Uri("https://registry.example"),
            Model = RegistryModel.Compile(RegistryJson.Parse("""
                {"groups":{"sets":{"singular":"set","resources":{"schemas":{"singular":"schema","validateformat":true}}}}}
                """)),
            ResourceValidator = validator
        }, new InMemoryRegistryPersistence(), new PermitPolicy());
        var first = await Send(engine, RegistryAction.Replace, "/sets/g/schemas/s$details",
            """{"versionid":"v1","format":"example/unadvertised","schemabase64":"AA=="}""");
        await Assert.That(first.Metadata!.RootElement.GetProperty("formatvalidated").GetBoolean()).IsFalse();
        await Assert.That(validator.Calls).IsEqualTo(0);

        var second = await Send(engine, RegistryAction.Post, "/sets/g/schemas/s$details",
            """{"versionid":"v2","ancestorid":"v1","format":"example/known","schemabase64":"Ag=="}""");
        await Assert.That(second.Metadata!.RootElement.GetProperty("formatvalidated").GetBoolean()).IsTrue();
        await Assert.That(validator.Calls).IsEqualTo(1);
        await Assert.That(validator.VersionsSeen.Keys.ToArray()).IsEquivalentTo(["v1", "v2"], StringComparer.Ordinal);
        await Assert.That(validator.VersionsSeen["v1"].Format).IsEqualTo("example/unadvertised");
        await Assert.That(validator.VersionsSeen["v1"].AncestorId).IsEqualTo("v1");
        await Assert.That(validator.VersionsSeen["v1"].Document.SequenceEqual(new byte[] { 0 })).IsTrue();
        await Assert.That(validator.VersionsSeen["v2"].Format).IsEqualTo("example/known");
        await Assert.That(validator.VersionsSeen["v2"].AncestorId).IsEqualTo("v1");
        await Assert.That(validator.VersionsSeen["v2"].Document.SequenceEqual(new byte[] { 2 })).IsTrue();
        var firstDetails = (await Send(engine, RegistryAction.Read, "/sets/g/schemas/s/versions/v1$details"))
            .Metadata!.RootElement;
        await Assert.That(firstDetails.GetProperty("formatvalidated").GetBoolean()).IsFalse();
    }

    [Test]
    [Arguments(RegistryValidationStatus.NotRequested)]
    [Arguments(RegistryValidationStatus.Valid)]
    [Arguments(RegistryValidationStatus.Invalid)]
    [Arguments(RegistryValidationStatus.Unsupported)]
    [Arguments(RegistryValidationStatus.Indeterminate)]
    public async Task EnabledVersionValidationReceivesExternalAncestorMetadata(RegistryValidationStatus externalStatus)
    {
        var validator = new CapturingValidator(externalStatus);
        var policy = new ValidationIntegrationTests.ReferencePolicy();
        var engine = new RegistryEngine(new()
        {
            RegistryId = "external-ancestor",
            PublicRoot = new Uri("https://registry.example"),
            Model = RegistryModel.Compile(RegistryJson.Parse("""
                {"groups":{"sets":{"singular":"set","resources":{"schemas":{"singular":"schema","validateformat":true}}}}}
                """)),
            ResourceValidator = validator,
            DocumentReferencePolicy = policy
        }, new InMemoryRegistryPersistence(), new PermitPolicy());
        var first = await Send(engine, RegistryAction.Replace, "/sets/g/schemas/s$details",
            """{"versionid":"v1","format":"example/known","schemaurl":"https://documents.example/schema"}""");
        await Assert.That(first.Metadata!.RootElement.GetProperty("formatvalidated").GetBoolean()).IsFalse();
        await Assert.That(validator.Calls).IsEqualTo(0);

        var second = await Send(engine, RegistryAction.Post, "/sets/g/schemas/s$details",
            """{"versionid":"v2","ancestorid":"v1","format":"example/known","schemabase64":"Ag=="}""");
        await Assert.That(second.Metadata!.RootElement.GetProperty("formatvalidated").GetBoolean()).IsTrue();
        await Assert.That(validator.Calls).IsEqualTo(1);
        await Assert.That(validator.VersionsSeen.Keys.ToArray()).IsEquivalentTo(["v1", "v2"], StringComparer.Ordinal);
        await Assert.That(validator.VersionsSeen["v1"].AncestorId).IsEqualTo("v1");
        await Assert.That(validator.VersionsSeen["v1"].Document).IsEmpty();
        await Assert.That(validator.VersionsSeen["v1"].ExternalDocument!.AbsoluteUri)
            .IsEqualTo("https://documents.example/schema");
        await Assert.That(validator.VersionsSeen["v2"].AncestorId).IsEqualTo("v1");
        await Assert.That(validator.VersionsSeen["v2"].Document.SequenceEqual(new byte[] { 2 })).IsTrue();
        await Assert.That(validator.VersionsSeen["v2"].ExternalDocument).IsNull();
        var firstDetails = (await Send(engine, RegistryAction.Read, "/sets/g/schemas/s/versions/v1$details"))
            .Metadata!.RootElement;
        await Assert.That(firstDetails.GetProperty("formatvalidated").GetBoolean()).IsFalse();
        await Assert.That(firstDetails.GetProperty("formatvalidatedreason").GetString()!)
            .Contains("reference.external");
        await Assert.That(policy.Calls).IsEqualTo(1);
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(2);
    }

    [Test]
    public async Task ExternalAncestorWithoutFormatRemainsUnvalidated()
    {
        var validator = new CapturingValidator();
        var engine = new RegistryEngine(new()
        {
            RegistryId = "external-ancestor-without-format",
            PublicRoot = new Uri("https://registry.example"),
            Model = RegistryModel.Compile(RegistryJson.Parse("""
                {"groups":{"sets":{"singular":"set","resources":{"schemas":{"singular":"schema",
                  "validateformat":true,"validatecompatibility":true}}}}}
                """)),
            ResourceValidator = validator,
            DocumentReferencePolicy = new ValidationIntegrationTests.ReferencePolicy()
        }, new InMemoryRegistryPersistence(), new PermitPolicy());
        await Send(engine, RegistryAction.Replace, "/sets/g/schemas/s$details",
            """{"versionid":"v1","schemaurl":"https://documents.example/schema","meta":{"compatibility":"backward"}}""");

        var second = await Send(engine, RegistryAction.Post, "/sets/g/schemas/s$details",
            """{"versionid":"v2","ancestorid":"v1","format":"example/known","schemabase64":"Ag=="}""");

        await Assert.That(second.Metadata!.RootElement.GetProperty("formatvalidated").GetBoolean()).IsTrue();
        await Assert.That(second.Metadata.RootElement.GetProperty("compatibilityvalidated").GetBoolean()).IsTrue();
        await Assert.That(validator.Calls).IsEqualTo(1);
        await Assert.That(validator.VersionsSeen["v1"].Format).IsNull();
        await Assert.That(validator.VersionsSeen["v1"].ExternalDocument!.AbsoluteUri)
            .IsEqualTo("https://documents.example/schema");
        var first = (await Send(engine, RegistryAction.Read, "/sets/g/schemas/s/versions/v1$details"))
            .Metadata!.RootElement;
        await Assert.That(first.TryGetProperty("formatvalidated", out _)).IsFalse();
        await Assert.That(first.TryGetProperty("formatvalidatedreason", out _)).IsFalse();
        await Assert.That(first.TryGetProperty("compatibilityvalidated", out _)).IsFalse();
        await Assert.That(first.TryGetProperty("compatibilityvalidatedreason", out _)).IsFalse();
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(2);
    }

    [Test]
    [Arguments("null-dictionary")]
    [Arguments("missing")]
    [Arguments("extra")]
    [Arguments("hidden-missing")]
    [Arguments("hidden-extra")]
    [Arguments("wrong-version")]
    [Arguments("wrong-case-external")]
    [Arguments("wrong-case-local")]
    [Arguments("null-external")]
    [Arguments("null-local")]
    public async Task MalformedValidatorResultsRejectMixedVersionsWithoutPublishing(string problem)
    {
        var validator = new MalformedResultValidator(problem);
        var policy = new ValidationIntegrationTests.ReferencePolicy();
        var engine = new RegistryEngine(new()
        {
            RegistryId = "malformed-validator-results",
            PublicRoot = new Uri("https://registry.example"),
            Model = RegistryModel.Compile(RegistryJson.Parse("""
                {"groups":{"sets":{"singular":"set","resources":{"schemas":{"singular":"schema","validateformat":true}}}}}
                """)),
            ResourceValidator = validator,
            DocumentReferencePolicy = policy
        }, new InMemoryRegistryPersistence(), new PermitPolicy());

        var failure = await Assert.That(async () => await Send(engine, RegistryAction.Replace, "/sets/g", """
            {"schemas":{"s":{"versions":{
              "v1":{"format":"example/known","schemaurl":"https://documents.example/schema"},
              "v2":{"format":"example/known","schemabase64":"Ag=="}
            }}}}
            """)).Throws<InvalidOperationException>() ?? throw new InvalidOperationException("Expected an invalid validator result.");

        await Assert.That(failure.Message).Contains("exactly one non-null result per candidate Version");
        await Assert.That(validator.Calls).IsEqualTo(1);
        await Assert.That(policy.Calls).IsEqualTo(1);
        await Assert.That((await Send(engine, RegistryAction.Read, "/")).Metadata!.RootElement
            .GetProperty("setscount").GetInt32()).IsEqualTo(0);
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(0);
    }

    [Test]
    public async Task ExactVersionIdsAreAcceptedFromCaseInsensitiveValidatorResults()
    {
        var validator = new MalformedResultValidator("valid-case-insensitive");
        var engine = new RegistryEngine(new()
        {
            RegistryId = "case-insensitive-validator-results",
            PublicRoot = new Uri("https://registry.example"),
            Model = RegistryModel.Compile(RegistryJson.Parse("""
                {"groups":{"sets":{"singular":"set","resources":{"schemas":{"singular":"schema","validateformat":true}}}}}
                """)),
            ResourceValidator = validator
        }, new InMemoryRegistryPersistence(), new PermitPolicy());

        var created = await Send(engine, RegistryAction.Replace, "/sets/g/schemas/s$details",
            """{"versionid":"v1","format":"example/known","schemabase64":"Ag=="}""");

        await Assert.That(created.Metadata!.RootElement.GetProperty("formatvalidated").GetBoolean()).IsTrue();
        await Assert.That(validator.Calls).IsEqualTo(1);
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(1);
    }

    [Test]
    public async Task StrictMixedVersionsReportExternalDocumentInsteadOfCustomInvalidResult()
    {
        var validator = new CapturingValidator(RegistryValidationStatus.Invalid);
        var policy = new ValidationIntegrationTests.ReferencePolicy();
        var engine = new RegistryEngine(new()
        {
            RegistryId = "strict-external-ancestor",
            PublicRoot = new Uri("https://registry.example"),
            Model = RegistryModel.Compile(RegistryJson.Parse("""
                {"groups":{"sets":{"singular":"set","resources":{"schemas":{"singular":"schema",
                  "validateformat":true,"strictvalidation":true}}}}}
                """)),
            ResourceValidator = validator,
            DocumentReferencePolicy = policy
        }, new InMemoryRegistryPersistence(), new PermitPolicy());

        var failure = await Assert.That(async () => await Send(engine, RegistryAction.Replace, "/sets/g", """
            {"schemas":{"s":{"versions":{
              "v1":{"format":"example/known","schemaurl":"https://documents.example/schema"},
              "v2":{"format":"example/known","schemabase64":"Ag=="}
            }}}}
            """)).Throws<RegistryException>() ?? throw new InvalidOperationException("Expected external validation to fail.");

        await Assert.That(failure.Diagnostic.Code).IsEqualTo("format_external");
        await Assert.That(failure.Diagnostic.Path).IsEqualTo("/sets/g/schemas/s/versions/v1");
        await Assert.That(validator.Calls).IsEqualTo(1);
        await Assert.That(validator.VersionsSeen.Keys.ToArray()).IsEquivalentTo(["v1", "v2"], StringComparer.Ordinal);
        await Assert.That(policy.Calls).IsEqualTo(1);
        await Assert.That((await Send(engine, RegistryAction.Read, "/")).Metadata!.RootElement
            .GetProperty("setscount").GetInt32()).IsEqualTo(0);
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(0);
    }

    [Test]
    public async Task MixedVersionsStillRejectAnInvalidLocalDocument()
    {
        var validator = new CapturingValidator(RegistryValidationStatus.Invalid, RegistryValidationStatus.Invalid);
        var engine = new RegistryEngine(new()
        {
            RegistryId = "invalid-local-with-external-ancestor",
            PublicRoot = new Uri("https://registry.example"),
            Model = RegistryModel.Compile(RegistryJson.Parse("""
                {"groups":{"sets":{"singular":"set","resources":{"schemas":{"singular":"schema","validateformat":true}}}}}
                """)),
            ResourceValidator = validator,
            DocumentReferencePolicy = new ValidationIntegrationTests.ReferencePolicy()
        }, new InMemoryRegistryPersistence(), new PermitPolicy());
        await Send(engine, RegistryAction.Replace, "/sets/g/schemas/s$details",
            """{"versionid":"v1","format":"example/known","schemaurl":"https://documents.example/schema"}""");
        var events = (await engine.ReadEventBatchesAsync(Writer())).Count;

        var failure = await Assert.That(async () => await Send(engine, RegistryAction.Post, "/sets/g/schemas/s$details",
            """{"versionid":"v2","ancestorid":"v1","format":"example/known","schemabase64":"Ag=="}"""))
            .Throws<RegistryException>() ?? throw new InvalidOperationException("Expected local validation to fail.");

        await Assert.That(failure.Diagnostic.Code).IsEqualTo("format_violation");
        await Assert.That(failure.Diagnostic.Path).IsEqualTo("/sets/g/schemas/s/versions/v2");
        await Assert.That(validator.Calls).IsEqualTo(1);
        var versions = (await Send(engine, RegistryAction.Read, "/sets/g/schemas/s/versions")).Metadata!.RootElement;
        await Assert.That(versions.EnumerateObject().Select(static version => version.Name).ToArray())
            .IsEquivalentTo(["v1"], StringComparer.Ordinal);
        await Assert.That(versions.GetProperty("v1").GetProperty("formatvalidated").GetBoolean()).IsFalse();
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(events);
    }

    [Test]
    public async Task ExternalAncestorRemainsUncheckedForFormatAndCompatibility()
    {
        var validator = new CapturingValidator(RegistryValidationStatus.Invalid);
        var engine = new RegistryEngine(new()
        {
            RegistryId = "external-format-and-compatibility",
            PublicRoot = new Uri("https://registry.example"),
            Model = RegistryModel.Compile(RegistryJson.Parse("""
                {"groups":{"sets":{"singular":"set","resources":{"schemas":{"singular":"schema",
                  "validateformat":true,"validatecompatibility":true}}}}}
                """)),
            ResourceValidator = validator,
            DocumentReferencePolicy = new ValidationIntegrationTests.ReferencePolicy()
        }, new InMemoryRegistryPersistence(), new PermitPolicy());
        await Send(engine, RegistryAction.Replace, "/sets/g/schemas/s$details",
            """
            {"versionid":"v1","format":"example/known","schemaurl":"https://documents.example/schema",
             "meta":{"compatibility":"backward"}}
            """);

        var second = await Send(engine, RegistryAction.Post, "/sets/g/schemas/s$details",
            """{"versionid":"v2","ancestorid":"v1","format":"example/known","schemabase64":"Ag=="}""");

        await Assert.That(second.Metadata!.RootElement.GetProperty("formatvalidated").GetBoolean()).IsTrue();
        await Assert.That(second.Metadata.RootElement.GetProperty("compatibilityvalidated").GetBoolean()).IsTrue();
        var first = (await Send(engine, RegistryAction.Read, "/sets/g/schemas/s/versions/v1$details"))
            .Metadata!.RootElement;
        await Assert.That(first.GetProperty("formatvalidated").GetBoolean()).IsFalse();
        await Assert.That(first.GetProperty("formatvalidatedreason").GetString()!).Contains("reference.external");
        await Assert.That(first.GetProperty("compatibilityvalidated").GetBoolean()).IsFalse();
        await Assert.That(first.GetProperty("compatibilityvalidatedreason").GetString()!)
            .Contains("format has not been validated");
        await Assert.That(validator.Calls).IsEqualTo(1);
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(2);
    }

    private static RegistryResourceValidationContext Context(string format, string document, IReadOnlySet<string>? enabled)
    {
        var model = RegistryModel.Compile(RegistryJson.Parse("""
            {"groups":{"sets":{"singular":"set","resources":{"schemas":{"singular":"schema","validateformat":true}}}}}
            """));
        var group = model.Groups["sets"];
        var version = new RegistryVersionCandidate("v1",
            RegistryJson.Parse("{\"format\":\"" + format + "\"}"),
            new RegistryDocument(Encoding.UTF8.GetBytes(document)), null);
        return new(group.Resources["schemas"], group, RegistryJson.Parse("{}"), RegistryJson.Parse("{}"),
            [version], new RegistryLimits())
        {
            EnabledFormats = enabled
        };
    }

    private static RegistryResourceValidationContext CompatibilityContext(string format, string document,
        IReadOnlyDictionary<string, IReadOnlySet<string>>? enabled)
    {
        var model = RegistryModel.Compile(RegistryJson.Parse("""
            {"groups":{"sets":{"singular":"set","resources":{"schemas":{"singular":"schema",
              "validateformat":true,"validatecompatibility":true}}}}}
            """));
        var group = model.Groups["sets"];
        var version = new RegistryVersionCandidate("v1",
            RegistryJson.Parse("{\"format\":\"" + format + "\",\"ancestorid\":\"v1\"}"),
            new RegistryDocument(Encoding.UTF8.GetBytes(document)), null);
        return new(group.Resources["schemas"], group, RegistryJson.Parse("{}"),
            RegistryJson.Parse("""{"compatibility":"backward"}"""), [version], new RegistryLimits())
        {
            EnabledCompatibilities = enabled
        };
    }

    private sealed class TrackingCompatibilityChoices(
        Dictionary<string, IReadOnlySet<string>> choices, CancellationTokenSource? cancellation = null)
        : IReadOnlyDictionary<string, IReadOnlySet<string>>
    {
        internal int Enumerations { get; private set; }
        internal int Yielded { get; private set; }
        public int Count => choices.Count;
        public IEnumerable<string> Keys => choices.Keys;
        public IEnumerable<IReadOnlySet<string>> Values => choices.Values;
        public IReadOnlySet<string> this[string key] => choices[key];
        public bool ContainsKey(string key) => choices.ContainsKey(key);
        public bool TryGetValue(string key, [MaybeNullWhen(false)] out IReadOnlySet<string> value) =>
            choices.TryGetValue(key, out value);
        public IEnumerator<KeyValuePair<string, IReadOnlySet<string>>> GetEnumerator()
        {
            Enumerations++;
            foreach (var choice in choices)
            {
                Yielded++;
                yield return choice;
                cancellation?.Cancel();
            }
        }
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private sealed class UnexpectedValidator : IRegistryResourceValidator
    {
        internal int Calls { get; private set; }
        public IReadOnlyList<string> Formats => ["example/known"];
        public IReadOnlyDictionary<string, IReadOnlyList<string>> Compatibilities { get; } =
            new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);

        public ValueTask<IReadOnlyDictionary<string, RegistryVersionValidation>> ValidateAsync(
            RegistryResourceValidationContext context, CancellationToken cancellationToken = default)
        {
            Calls++;
            throw new InvalidOperationException("The unavailable format must not invoke its validator.");
        }
    }

    private sealed class CancelingChoiceSet(CancellationTokenSource cancellation) : IReadOnlySet<string>
    {
        private readonly HashSet<string> _choices = new(StringComparer.Ordinal) { "gRPC/proto3", "Protobuf/3", "XSD/1.0" };
        internal int Yielded { get; private set; }
        public int Count => _choices.Count;
        public bool Contains(string item) => _choices.Contains(item);
        public bool IsProperSubsetOf(IEnumerable<string> other) => _choices.IsProperSubsetOf(other);
        public bool IsProperSupersetOf(IEnumerable<string> other) => _choices.IsProperSupersetOf(other);
        public bool IsSubsetOf(IEnumerable<string> other) => _choices.IsSubsetOf(other);
        public bool IsSupersetOf(IEnumerable<string> other) => _choices.IsSupersetOf(other);
        public bool Overlaps(IEnumerable<string> other) => _choices.Overlaps(other);
        public bool SetEquals(IEnumerable<string> other) => _choices.SetEquals(other);
        public IEnumerator<string> GetEnumerator()
        {
            foreach (var choice in _choices)
            {
                Yielded++;
                yield return choice;
                cancellation.Cancel();
            }
        }
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private sealed class CapturingValidator(RegistryValidationStatus externalStatus = RegistryValidationStatus.Valid,
        RegistryValidationStatus localStatus = RegistryValidationStatus.Valid)
        : IRegistryResourceValidator
    {
        internal int Calls { get; private set; }
        internal Dictionary<string, (string? Format, string? AncestorId, byte[] Document, Uri? ExternalDocument)> VersionsSeen { get; } =
            new(StringComparer.Ordinal);
        public IReadOnlyList<string> Formats => ["example/known"];
        public IReadOnlyDictionary<string, IReadOnlyList<string>> Compatibilities { get; } =
            new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase)
            {
                ["example/known"] = ["backward"]
            };

        public ValueTask<IReadOnlyDictionary<string, RegistryVersionValidation>> ValidateAsync(
            RegistryResourceValidationContext context, CancellationToken cancellationToken = default)
        {
            Calls++;
            VersionsSeen.Clear();
            var results = new Dictionary<string, RegistryVersionValidation>(StringComparer.Ordinal);
            foreach (var version in context.Versions)
            {
                var format = version.Metadata.RootElement.TryGetProperty("format", out var formatElement)
                    ? formatElement.GetString()
                    : null;
                var ancestorId = version.Metadata.RootElement.GetProperty("ancestorid").GetString();
                using var document = version.Document.OpenRead();
                using var copy = new MemoryStream();
                document.CopyTo(copy);
                VersionsSeen.Add(version.VersionId, (format, ancestorId, copy.ToArray(), version.ExternalDocument));
                var supported = string.Equals(format, "example/known", StringComparison.OrdinalIgnoreCase);
                var status = !supported ? RegistryValidationStatus.Unsupported :
                    version.ExternalDocument is not null ? externalStatus : localStatus;
                var compatibility = context.Resource.ValidateCompatibility && supported
                    ? version.ExternalDocument is not null ? externalStatus : RegistryValidationStatus.Valid
                    : RegistryValidationStatus.NotRequested;
                results.Add(version.VersionId, new(status, compatibility,
                    supported ? null : "format.unsupported: The format is not supported."));
            }

            return ValueTask.FromResult<IReadOnlyDictionary<string, RegistryVersionValidation>>(results);
        }
    }

    private sealed class MalformedResultValidator(string problem) : IRegistryResourceValidator
    {
        internal int Calls { get; private set; }
        public IReadOnlyList<string> Formats => ["example/known"];
        public IReadOnlyDictionary<string, IReadOnlyList<string>> Compatibilities { get; } =
            new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);

        public ValueTask<IReadOnlyDictionary<string, RegistryVersionValidation>> ValidateAsync(
            RegistryResourceValidationContext context, CancellationToken cancellationToken = default)
        {
            Calls++;
            if (problem == "null-dictionary")
            {
                return ValueTask.FromResult<IReadOnlyDictionary<string, RegistryVersionValidation>>(null!);
            }

            var results = context.Versions.ToDictionary(static version => version.VersionId,
                static _ => new RegistryVersionValidation(RegistryValidationStatus.Valid, RegistryValidationStatus.NotRequested),
                problem.Contains("case-", StringComparison.Ordinal) ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            switch (problem)
            {
                case "missing":
                case "hidden-missing":
                    results.Remove("v2");
                    break;
                case "extra":
                case "hidden-extra":
                    results.Add("other", new(RegistryValidationStatus.Valid, RegistryValidationStatus.NotRequested));
                    break;
                case "wrong-version":
                    results.Remove("v2");
                    results.Add("other", new(RegistryValidationStatus.Valid, RegistryValidationStatus.NotRequested));
                    break;
                case "wrong-case-external":
                    results.Remove("v1");
                    results.Add("V1", new(RegistryValidationStatus.Valid, RegistryValidationStatus.NotRequested));
                    break;
                case "wrong-case-local":
                    results.Remove("v2");
                    results.Add("V2", new(RegistryValidationStatus.Valid, RegistryValidationStatus.NotRequested));
                    break;
                case "valid-case-insensitive":
                    break;
                case "null-external":
                    results["v1"] = null!;
                    break;
                case "null-local":
                    results["v2"] = null!;
                    break;
                default:
                    throw new InvalidOperationException("Unknown malformed-result problem: " + problem);
            }

            IReadOnlyDictionary<string, RegistryVersionValidation> supplied =
                problem.StartsWith("hidden-", StringComparison.Ordinal)
                    ? new ReportedCountResults(results, context.Versions.Count)
                    : results;
            return ValueTask.FromResult(supplied);
        }
    }

    private sealed class ReportedCountResults(
        IReadOnlyDictionary<string, RegistryVersionValidation> values, int count)
        : IReadOnlyDictionary<string, RegistryVersionValidation>
    {
        public int Count => count;
        public IEnumerable<string> Keys => values.Keys;
        public IEnumerable<RegistryVersionValidation> Values => values.Values;
        public RegistryVersionValidation this[string key] => values[key];
        public bool ContainsKey(string key) => values.ContainsKey(key);
        public bool TryGetValue(string key, [MaybeNullWhen(false)] out RegistryVersionValidation value) =>
            values.TryGetValue(key, out value);
        public IEnumerator<KeyValuePair<string, RegistryVersionValidation>> GetEnumerator() => values.GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
