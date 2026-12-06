// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using TUnit.Assertions;
using TUnit.Core;
using XRegistry.Validation;

namespace XRegistry.Federation.Tests;

public class ApiCapturedDocumentViewTests
{
    [Test]
    [Arguments(false, "1", "first")]
    [Arguments(true, "2", "caf\u00e9")]
    public async Task CapturedPointerResolvesWsdlFromTheSelectedExactVersion(
        bool explicitVersion, string version, string documentation)
    {
        const string start = "<description xmlns=\"http://www.w3.org/ns/wsdl\" targetNamespace=\"urn:api\">" +
            "<interface name=\"Port\"><operation name=\"Read\"><documentation>";
        const string end = "</documentation><input element=\"#none\"/><output element=\"#any\"/>" +
            "</operation></interface></description>";
        var first = Encoding.UTF8.GetBytes(start + "first" + end);
        var second = Encoding.Latin1.GetBytes("<?xml version=\"1.0\" encoding=\"iso-8859-1\"?>" +
            start + "caf\u00e9" + end);
        var fixture = new Fixture();
        fixture.SetDocument("1", first, "WSDL/2.0", "application/wsdl+xml");
        fixture.SetDocument("2", second, "WSDL/2.0", "application/wsdl+xml");
        var source = fixture.Open();
        var path = fixture.Resource + (explicitVersion ? "/versions/2" : "");
        var reference = ApiOperationReference.Parse(ApiOperationReference.FormatDocumentViewInterfaceOperationReference(
            RegistryPath.Parse(path), "{urn:api}Port", "{urn:api}Read"));

        var acquired = await ApiRegistryDocumentAcquirer.AcquireDocumentViewAsync(
            source, reference.RegistryEntityPointer!);
        using var stream = acquired.Document.OpenRead();
        using var copy = new MemoryStream();
        await stream.CopyToAsync(copy);
        var resolved = await ApiOperationDocumentResolver.ResolveAsync(acquired.Format,
            acquired.Document.ContentType!, copy.ToArray(), reference, new Uri(acquired.Document.Origin!));

        var bytes = explicitVersion ? second : first;
        await Assert.That(acquired.VersionXid).IsEqualTo(fixture.Resource + "/versions/" + version);
        await Assert.That(acquired.ContentDigest).IsEqualTo(
            "sha256:" + Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant());
        await Assert.That(copy.ToArray().SequenceEqual(bytes)).IsTrue();
        await Assert.That(resolved.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(XElement.Parse(resolved.Wsdl20Operation!.OperationXml)
            .Element(XName.Get("documentation", "http://www.w3.org/ns/wsdl"))!.Value).IsEqualTo(documentation);
    }

    [Test]
    [Arguments(false, "1", "$/paths/~1first/get")]
    [Arguments(true, "2", "$/paths/~1second/get")]
    public async Task CapturedPointerAcquiresTheSelectedApiVersionAndResolvesItsOperation(
        bool explicitVersion, string version, string operationPath)
    {
        var fixture = new Fixture();
        var source = fixture.Open();
        var reference = ApiOperationReference.Parse(fixture.Reference(explicitVersion ? "2" : null));
        var acquired = await ApiRegistryDocumentAcquirer.AcquireDocumentViewAsync(
            source, reference.RegistryEntityPointer!);

        await Assert.That(acquired.VersionXid).IsEqualTo(fixture.Resource + "/versions/" + version);
        await Assert.That(acquired.Context).IsEqualTo(source.Context);
        var bytes = version == "1" ? Fixture.First : Fixture.Second;
        await Assert.That(acquired.ContentDigest).IsEqualTo(
            "sha256:" + Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant());
        using var stream = acquired.Document.OpenRead();
        using var copy = new MemoryStream();
        await stream.CopyToAsync(copy);
        var resolved = await ApiOperationDocumentResolver.ResolveAsync(acquired.Format,
            acquired.Document.ContentType!, copy.ToArray(), reference, new Uri(acquired.Document.Origin!));
        await Assert.That(resolved.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(resolved.DocumentPath).IsEqualTo(operationPath);
        await Assert.That(resolved.Operation.GetProperty("operationId").GetString()).IsEqualTo("Get");
    }

    [Test]
    [Arguments("3.1.1", true)]
    [Arguments("3.0.4", false)]
    public async Task CapturedApiProfileIsIndependentOfRegistryAndServiceVersionIds(string languageVersion, bool matches)
    {
        var fixture = new Fixture();
        var document = Encoding.UTF8.GetBytes($$$"""
            {"openapi":"{{{languageVersion}}}","info":{"title":"Users","version":"service-preview"},
             "paths":{"/users":{"get":{"operationId":"Get"} } } }
            """);
        fixture.SetDocument("2", document, "OpenAPI/3.1", "application/json");
        var reference = ApiOperationReference.Parse(fixture.Reference("2"));
        var acquired = await ApiRegistryDocumentAcquirer.AcquireDocumentViewAsync(fixture.Open(),
            reference.RegistryEntityPointer!);
        await Assert.That(acquired.VersionXid).IsEqualTo(fixture.Resource + "/versions/2");
        await Assert.That(acquired.Format).IsEqualTo("OpenAPI/3.1");
        using var stream = acquired.Document.OpenRead();
        using var bytes = new MemoryStream();
        await stream.CopyToAsync(bytes);

        var result = ApiOperationDocumentResolver.Resolve(acquired.Format, acquired.Document.ContentType!, bytes.ToArray(), reference);
        if (matches)
        {
            await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
            await Assert.That(result.Operation.GetProperty("operationId").GetString()).IsEqualTo("Get");
        }
        else
        {
            await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
            await Assert.That(result.Diagnostic!.Code).IsEqualTo("document.openapi_version");
        }
    }

    [Test]
    public async Task CapturedOpenApiPointerSelectsTheRegisteredDocumentWithoutFollowingReferenceObjects()
    {
        var entry = new Fixture();
        entry.SetDocument("1", """
            {"openapi":"3.1.1","paths":{"/remote":{"get":{"$ref":"https://api.example/2#/paths/~1remote/get"}}}}
            """u8.ToArray(), "OpenAPI/3.1", "application/json");
        var library = new Fixture(apiId: "library");
        library.SetDocument("2", """
            {"openapi":"3.1.1","paths":{"/remote":{"get":{"responses":{"200":{"description":"library"}}}}}}
            """u8.ToArray(), "OpenAPI/3.1", "application/json");
        const string selector = ":/paths/~1remote/get";
        var (entryVersion, rejected) = await Resolve(entry, "#/apigroups/g/apis/a/versions/1" + selector);
        await Assert.That(entryVersion).IsEqualTo(entry.Resource + "/versions/1");
        await Assert.That(rejected.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(rejected.Diagnostic!.Code).IsEqualTo("selection.not_operation");

        var (libraryVersion, selected) = await Resolve(library, "#/apigroups/g/apis/library/versions/2" + selector);
        await Assert.That(libraryVersion).IsEqualTo(library.Resource + "/versions/2");
        await Assert.That(selected.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(selected.DocumentPath).IsEqualTo("$/paths/~1remote/get");
        await Assert.That(selected.Operation.TryGetProperty("operationId", out _)).IsFalse();
        await Assert.That(selected.Operation.GetProperty("responses").GetProperty("200")
            .GetProperty("description").GetString()).IsEqualTo("library");

        static async Task<(string Version, ApiOperationResolutionResult Result)> Resolve(Fixture fixture, string locator)
        {
            var reference = ApiOperationReference.Parse(locator);
            var acquired = await ApiRegistryDocumentAcquirer.AcquireDocumentViewAsync(fixture.Open(),
                reference.RegistryEntityPointer!);
            using var stream = acquired.Document.OpenRead();
            using var buffer = new MemoryStream();
            await stream.CopyToAsync(buffer);
            var result = await ApiOperationDocumentResolver.ResolveAsync(acquired.Format, acquired.Document.ContentType!,
                buffer.ToArray(), reference, new Uri(acquired.Document.Origin!),
                (_, _) => throw new InvalidOperationException("A pointer must not acquire a reference target."));
            return (acquired.VersionXid, result);
        }
    }

    [Test]
    [Arguments(false, "bytes")]
    [Arguments(true, "bytes")]
    [Arguments(false, "content")]
    [Arguments(true, "content")]
    [Arguments(false, "search")]
    [Arguments(true, "search")]
    public async Task CapturedThriftSelectionUsesTheExactVersionAndItsAuthorizedInclude(bool explicitVersion, string mode)
    {
        var fixture = new Fixture();
        fixture.SetDocument("1", "service Child { void Get(1: i32 local) }"u8.ToArray(), "Thrift", "text/plain");
        fixture.SetDocument("2", "include 'common.thrift' service Child extends common.Parent {}"u8.ToArray(),
            "thrift", "text/plain");
        var reference = ApiOperationReference.Parse("#/apigroups/g/apis/a" +
            (explicitVersion ? "/versions/2" : "") + ":services/Child/operations/Get");
        var acquired = await ApiRegistryDocumentAcquirer.AcquireDocumentViewAsync(fixture.Open(), reference.RegistryEntityPointer!);
        var requests = new List<string>();
        using var stream = acquired.Document.OpenRead();
        using var copy = new MemoryStream();
        await stream.CopyToAsync(copy);
        const string requested = "https://api.example/common.thrift";
        const string effective = "https://api.example/relocated/common.thrift";
        const string nested = "https://api.example/relocated/types.thrift";
        var origin = new Uri(acquired.Document.Origin!);
        var bytes = copy.ToArray();
        var contentAware = mode != "bytes";
        var result = mode switch
        {
            "search" => await ApiOperationDocumentResolver.ResolveThriftSourceAsync(acquired.Document.ContentType!,
                bytes, reference, origin, ResolveWithSearch),
            "content" => await ApiOperationDocumentResolver.ResolveWithContentTypesAsync(acquired.Format, acquired.Document.ContentType!,
                bytes, reference, origin, ResolveWithContent),
            _ => await ApiOperationDocumentResolver.ResolveAsync(acquired.Format, acquired.Document.ContentType!,
                bytes, reference, origin, ResolveBytes)
        };

        ValueTask<ReadOnlyMemory<byte>?> ResolveBytes(string uri, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            requests.Add(uri);
            return ValueTask.FromResult<ReadOnlyMemory<byte>?>(uri == requested
                ? "struct Request {} exception Fault {} service Parent { void Get(0xE: Request &input) throws (1: Fault failure) }"u8.ToArray()
                : null);
        }

        ValueTask<ApiOperationDependencyDocument?> ResolveWithContent(string uri, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            requests.Add(uri);
            return ValueTask.FromResult<ApiOperationDependencyDocument?>(uri switch
            {
                requested => new("include 'types.thrift' service Parent { void Get(0xE: types.Request &input) throws (1: types.Fault failure) }"u8.ToArray(),
                    "text/plain")
                { EffectiveUri = effective },
                nested => new("struct Request {} exception Fault {}"u8.ToArray(), "text/plain") { EffectiveUri = nested },
                _ => null
            });
        }

        ValueTask<ApiOperationDependencyDocument?> ResolveWithSearch(Uri containing, string path, CancellationToken token) =>
            ResolveWithContent((containing.AbsoluteUri, path) switch
            {
                (var entry, "common.thrift") when entry == origin.AbsoluteUri => requested,
                (effective, "types.thrift") => nested,
                _ => throw new InvalidOperationException("Unexpected captured include origin or path.")
            }, token);

        await Assert.That(acquired.VersionXid).IsEqualTo(fixture.Resource + (explicitVersion ? "/versions/2" : "/versions/1"));
        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        var method = result.ThriftOperation!;
        await Assert.That(method.Service).IsEqualTo("Child");
        await Assert.That(method.DeclaringService).IsEqualTo(explicitVersion ? "Parent" : "Child");
        await Assert.That(method.Parameters.Single()).IsEqualTo(explicitVersion
            ? new ThriftParameter(14, "input", contentAware ? "types.Request" : "Request", null, null) { IsReference = true }
            : new ThriftParameter(1, "local", "i32", null, null));
        if (explicitVersion)
        {
            await Assert.That(requests.SequenceEqual(contentAware ? [requested, nested] : [requested])).IsTrue();
            await Assert.That(method.DeclaringDocumentUri!.AbsoluteUri).IsEqualTo(contentAware ? effective : requested);
            await Assert.That(method.Exceptions.Single().Type).IsEqualTo(contentAware ? "types.Fault" : "Fault");
        }
        else
        {
            await Assert.That(requests.Count).IsEqualTo(0);
            await Assert.That(method.Exceptions.Count).IsEqualTo(0);
        }
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task CapturedGrpcUsesExactVersionAndVirtualImportNames(bool explicitVersion, bool documentView)
    {
        var fixture = new Fixture();
        fixture.SetDocument("1", """
            syntax='proto3'; package app; message Local {} service S { rpc Get(Local) returns(Local); }
            """u8.ToArray(), "gRPC/proto3", "text/plain");
        fixture.SetDocument("2", """
            syntax='proto3'; package app; import 'shared/types.proto'; service S { rpc Get(p.External) returns(p.External); }
            """u8.ToArray(), "gRPC/proto3", "text/plain");
        var entity = fixture.Resource + (explicitVersion ? "/versions/2" : "");
        var formatted = documentView
            ? ApiOperationReference.FormatDocumentViewServiceOperationReference(RegistryPath.Parse(entity), "app.S", "Get")
            : ApiOperationReference.FormatServiceOperationReference(entity, "app.S", "Get");
        await Assert.That(formatted).IsEqualTo((documentView ? "#" + entity + ":" : entity + "#") + "services/app.S/operations/Get");
        var reference = ApiOperationReference.Parse(formatted);
        var source = fixture.Open();
        var captured = documentView
            ? await ApiRegistryDocumentAcquirer.AcquireDocumentViewAsync(source, reference.RegistryEntityPointer!)
            : explicitVersion
                ? await ApiRegistryDocumentAcquirer.AcquireAsync(source, entity)
                : await ApiRegistryDocumentAcquirer.AcquireDefaultAsync(source, entity);
        using var stream = captured.Document.OpenRead();
        using var copy = new MemoryStream();
        await stream.CopyToAsync(copy);
        var origin = new Uri(captured.Document.Origin!);
        var requests = new List<string>();
        var result = await ApiOperationDocumentResolver.ResolveGrpcSourceTreeAsync(captured.Document.ContentType!,
            copy.ToArray(), reference, "app/service.proto", (name, _) =>
            {
                requests.Add(name);
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(name == "shared/types.proto"
                    ? "syntax='proto3'; package p; message External {}"u8.ToArray() : null);
            }, origin);

        await Assert.That(captured.VersionXid).IsEqualTo(fixture.Resource + (explicitVersion ? "/versions/2" : "/versions/1"));
        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(result.DocumentUri).IsEqualTo(origin);
        await Assert.That(result.GrpcOperation!.RequestType).IsEqualTo(explicitVersion ? "p.External" : "app.Local");
        await Assert.That(requests.SequenceEqual(explicitVersion ? ["shared/types.proto"] : Array.Empty<string>())).IsTrue();
    }

    [Test]
    [Arguments(false, "1", "String", false, "text/plain")]
    [Arguments(true, "2", "[ID!]!", true, "text/plain")]
    [Arguments(false, "1", "String", false, "application/graphql")]
    [Arguments(true, "2", "[ID!]!", true, "application/graphql")]
    public async Task CapturedPointerResolvesGraphQlFieldsFromTheSelectedVersion(
        bool explicitVersion, string version, string returnType, bool hasArgument, string contentType)
    {
        var fixture = new Fixture();
        byte[] first = "type Query { status: String } type Subscription { changed: String }"u8.ToArray();
        const string secondSource =
            "type Query { status: String } type Subscription { changed(after: ID! # caf\u00e9\n): [ID!]! }";
        var encoding = Encoding.Unicode;
        var second = encoding.GetPreamble().Concat(encoding.GetBytes(secondSource)).ToArray();
        fixture.SetDocument("1", first, "GraphQL/September2025", contentType);
        fixture.SetDocument("2", second, "graphql/september2025", contentType + "; charset=utf-16");
        var source = fixture.Open();
        var path = fixture.Resource + (explicitVersion ? "/versions/2" : "");
        var reference = ApiOperationReference.Parse(ApiOperationReference.FormatDocumentViewGraphQlFieldReference(
            RegistryPath.Parse(path), "subscription", "changed"));

        var acquired = await ApiRegistryDocumentAcquirer.AcquireDocumentViewAsync(
            source, reference.RegistryEntityPointer!);

        var bytes = explicitVersion ? second : first;
        await Assert.That(acquired.VersionXid).IsEqualTo(fixture.Resource + "/versions/" + version);
        await Assert.That(acquired.Format).IsEqualTo(explicitVersion ? "graphql/september2025" : "GraphQL/September2025");
        await Assert.That(acquired.Document.ContentType)
            .IsEqualTo(explicitVersion ? contentType + "; charset=utf-16" : contentType);
        await Assert.That(acquired.ContentDigest).IsEqualTo(
            "sha256:" + Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant());
        await Assert.That(acquired.Context).IsEqualTo(source.Context);
        using var stream = acquired.Document.OpenRead();
        using var copy = new MemoryStream();
        await stream.CopyToAsync(copy);
        var resolved = await ApiOperationDocumentResolver.ResolveAsync(acquired.Format,
            acquired.Document.ContentType!, copy.ToArray(), reference, new Uri(acquired.Document.Origin!));

        await Assert.That(copy.ToArray().SequenceEqual(bytes)).IsTrue();
        await Assert.That(resolved.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(resolved.GraphQlOperation!.RootType).IsEqualTo("Subscription");
        await Assert.That(resolved.GraphQlOperation.Field).IsEqualTo("changed");
        await Assert.That(resolved.GraphQlOperation.ReturnType).IsEqualTo(returnType);
        await Assert.That(resolved.GraphQlOperation.IsStreaming).IsTrue();
        await Assert.That(resolved.GraphQlOperation.Arguments.Count).IsEqualTo(hasArgument ? 1 : 0);
        if (hasArgument)
        {
            await Assert.That(resolved.GraphQlOperation.Arguments[0].Name).IsEqualTo("after");
            await Assert.That(resolved.GraphQlOperation.Arguments[0].Type).IsEqualTo("ID!");
            await Assert.That(resolved.GraphQlOperation.FieldDefinition)
                .IsEqualTo("changed(after: ID! # caf\u00e9\n): [ID!]!");
        }
    }

    [Test]
    [Arguments(false, "1", "__typename")]
    [Arguments(true, "2", "__type")]
    public async Task CapturedPointerKeepsImplicitIntrospectionUnsupportedForSelectedGraphQlVersion(
        bool explicitVersion, string version, string field)
    {
        var first = "schema { query: FirstRoot } type FirstRoot { get: String }"u8.ToArray();
        const string secondSource = "schema { query: SecondRoot } type SecondRoot { get: ID }";
        var encoding = Encoding.Unicode;
        var second = encoding.GetPreamble().Concat(encoding.GetBytes(secondSource)).ToArray();
        var fixture = new Fixture();
        fixture.SetDocument("1", first, "GraphQL/September2025", "text/plain");
        fixture.SetDocument("2", second, "GraphQL/September2025", "text/plain; charset=utf-16");
        var source = fixture.Open();
        var reference = ApiOperationReference.Parse("#/apigroups/g/apis/a" +
            (explicitVersion ? "/versions/2" : "") + ":operations/query/" + field);

        var acquired = await ApiRegistryDocumentAcquirer.AcquireDocumentViewAsync(
            source, reference.RegistryEntityPointer!);
        using var stream = acquired.Document.OpenRead();
        using var copy = new MemoryStream();
        await stream.CopyToAsync(copy);
        var resolved = await ApiOperationDocumentResolver.ResolveAsync(acquired.Format,
            acquired.Document.ContentType!, copy.ToArray(), reference, new Uri(acquired.Document.Origin!));

        var bytes = explicitVersion ? second : first;
        await Assert.That(acquired.VersionXid).IsEqualTo(fixture.Resource + "/versions/" + version);
        await Assert.That(acquired.ContentDigest).IsEqualTo(
            "sha256:" + Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant());
        await Assert.That(copy.ToArray().SequenceEqual(bytes)).IsTrue();
        await Assert.That(resolved.Status).IsEqualTo(ApiOperationResolutionStatus.Unsupported);
        await Assert.That(resolved.Diagnostic!.Code).IsEqualTo("graphql.unsupported");
        await Assert.That(resolved.GraphQlOperation).IsNull();
    }

    [Test]
    public async Task CapturedPointerResolvesSchemaExtensionFromTheExactGraphQlVersion()
    {
        const string field = "set(id: ID!): Boolean";
        const string schema = "extend schema { mutation: Change } type Change { " + field +
            " } schema { query: Root } type Root { get: String }";
        var encoding = Encoding.Unicode;
        var bytes = encoding.GetPreamble().Concat(encoding.GetBytes(schema)).ToArray();
        var fixture = new Fixture();
        fixture.SetDocument("1", "type Query { get: String } type Mutation { set: ID }"u8.ToArray(),
            "GraphQL/September2025", "text/plain");
        fixture.SetDocument("2", bytes, "GraphQL/September2025", "text/plain; charset=utf-16");
        var source = fixture.Open();
        var reference = ApiOperationReference.Parse("#/apigroups/g/apis/a/versions/2:operations/mutation/set");

        var acquired = await ApiRegistryDocumentAcquirer.AcquireDocumentViewAsync(
            source, reference.RegistryEntityPointer!);
        using var stream = acquired.Document.OpenRead();
        using var copy = new MemoryStream();
        await stream.CopyToAsync(copy);
        var resolved = await ApiOperationDocumentResolver.ResolveAsync(acquired.Format,
            acquired.Document.ContentType!, copy.ToArray(), reference, new Uri(acquired.Document.Origin!));

        await Assert.That(acquired.VersionXid).IsEqualTo(fixture.Resource + "/versions/2");
        await Assert.That(acquired.ContentDigest).IsEqualTo(
            "sha256:" + Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant());
        await Assert.That(acquired.Context).IsEqualTo(source.Context);
        await Assert.That(copy.ToArray().SequenceEqual(bytes)).IsTrue();
        await Assert.That(resolved.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(resolved.GraphQlOperation!.RootType).IsEqualTo("Change");
        await Assert.That(resolved.GraphQlOperation.FieldDefinition).IsEqualTo(field);
        await Assert.That(resolved.GraphQlOperation.ReturnType).IsEqualTo("Boolean");
        await Assert.That(resolved.GraphQlOperation.Arguments.Count).IsEqualTo(1);
        await Assert.That(resolved.GraphQlOperation.Arguments[0].Type).IsEqualTo("ID!");
        await Assert.That(resolved.GraphQlOperation.IsStreaming).IsFalse();
    }

    [Test]
    [Arguments(false, "1", "Mutation", "set: ID", "ID", false)]
    [Arguments(true, "2", "Change", "set(id: ID!): Boolean", "Boolean", true)]
    public async Task CapturedPointerResolvesImplicitSchemaExtensionFromSelectedGraphQlVersion(
        bool explicitVersion, string version, string root, string field, string returnType, bool hasArgument)
    {
        const string secondSource =
            "extend schema { mutation: Change } type Change { set(id: ID!): Boolean } type Query { get: String }";
        var first = "type Query { get: String } type Mutation { set: ID }"u8.ToArray();
        var encoding = Encoding.Unicode;
        var second = encoding.GetPreamble().Concat(encoding.GetBytes(secondSource)).ToArray();
        var fixture = new Fixture();
        fixture.SetDocument("1", first, "GraphQL/September2025", "text/plain");
        fixture.SetDocument("2", second, "GraphQL/September2025", "text/plain; charset=utf-16");
        var source = fixture.Open();
        var reference = ApiOperationReference.Parse("#/apigroups/g/apis/a" +
            (explicitVersion ? "/versions/2" : "") + ":operations/mutation/set");

        var acquired = await ApiRegistryDocumentAcquirer.AcquireDocumentViewAsync(
            source, reference.RegistryEntityPointer!);
        using var stream = acquired.Document.OpenRead();
        using var copy = new MemoryStream();
        await stream.CopyToAsync(copy);
        var resolved = await ApiOperationDocumentResolver.ResolveAsync(acquired.Format,
            acquired.Document.ContentType!, copy.ToArray(), reference, new Uri(acquired.Document.Origin!));

        var bytes = explicitVersion ? second : first;
        await Assert.That(acquired.VersionXid).IsEqualTo(fixture.Resource + "/versions/" + version);
        await Assert.That(acquired.ContentDigest).IsEqualTo(
            "sha256:" + Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant());
        await Assert.That(acquired.Context).IsEqualTo(source.Context);
        await Assert.That(copy.ToArray().SequenceEqual(bytes)).IsTrue();
        await Assert.That(resolved.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(resolved.GraphQlOperation!.Kind).IsEqualTo("mutation");
        await Assert.That(resolved.GraphQlOperation.RootType).IsEqualTo(root);
        await Assert.That(resolved.GraphQlOperation.Field).IsEqualTo("set");
        await Assert.That(resolved.GraphQlOperation.FieldDefinition).IsEqualTo(field);
        await Assert.That(resolved.GraphQlOperation.ReturnType).IsEqualTo(returnType);
        await Assert.That(resolved.GraphQlOperation.Arguments.Count).IsEqualTo(hasArgument ? 1 : 0);
        if (hasArgument)
        {
            await Assert.That(resolved.GraphQlOperation.Arguments[0].Name).IsEqualTo("id");
            await Assert.That(resolved.GraphQlOperation.Arguments[0].Type).IsEqualTo("ID!");
        }
        await Assert.That(resolved.GraphQlOperation.IsStreaming).IsFalse();
    }

    [Test]
    public async Task CapturedPointerResolvesEnumTypesFromTheExactGraphQlVersion()
    {
        const string schema =
            "enum Shade { RED GREEN } type Query { status: String } " +
            "type Subscription { changed(after: Shade!): [Shade!]! }";
        var encoding = Encoding.Unicode;
        var bytes = encoding.GetPreamble().Concat(encoding.GetBytes(schema)).ToArray();
        var fixture = new Fixture();
        fixture.SetDocument("1", "type Query { status: String }"u8.ToArray(), "GraphQL/September2025", "text/plain");
        fixture.SetDocument("2", bytes, "GraphQL/September2025", "text/plain; charset=utf-16");
        var source = fixture.Open();
        var reference = ApiOperationReference.Parse(
            "#/apigroups/g/apis/a/versions/2:operations/subscription/changed");

        var acquired = await ApiRegistryDocumentAcquirer.AcquireDocumentViewAsync(
            source, reference.RegistryEntityPointer!);
        using var stream = acquired.Document.OpenRead();
        using var copy = new MemoryStream();
        await stream.CopyToAsync(copy);
        var resolved = await ApiOperationDocumentResolver.ResolveAsync(acquired.Format,
            acquired.Document.ContentType!, copy.ToArray(), reference, new Uri(acquired.Document.Origin!));

        await Assert.That(acquired.VersionXid).IsEqualTo(fixture.Resource + "/versions/2");
        await Assert.That(acquired.ContentDigest).IsEqualTo(
            "sha256:" + Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant());
        await Assert.That(copy.ToArray().SequenceEqual(bytes)).IsTrue();
        await Assert.That(resolved.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(resolved.GraphQlOperation!.RootType).IsEqualTo("Subscription");
        await Assert.That(resolved.GraphQlOperation.ReturnType).IsEqualTo("[Shade!]!");
        await Assert.That(resolved.GraphQlOperation.Arguments.Count).IsEqualTo(1);
        await Assert.That(resolved.GraphQlOperation.Arguments[0].Type).IsEqualTo("Shade!");
        await Assert.That(resolved.GraphQlOperation.FieldDefinition).IsEqualTo("changed(after: Shade!): [Shade!]!");
        await Assert.That(resolved.GraphQlOperation.IsStreaming).IsTrue();
    }

    [Test]
    public async Task CapturedPointerResolvesInputObjectArgumentsFromTheExactGraphQlVersion()
    {
        const string schema =
            "input Filters { next: Filters children: [Filters!]! } " +
            "type Query { find(filter: Filters!): String }";
        var bytes = Encoding.UTF8.GetBytes(schema);
        var fixture = new Fixture();
        fixture.SetDocument("1", "type Query { status: String }"u8.ToArray(), "GraphQL/September2025", "text/plain");
        fixture.SetDocument("2", bytes, "GraphQL/September2025", "text/plain");
        var source = fixture.Open();
        var reference = ApiOperationReference.Parse("#/apigroups/g/apis/a/versions/2:operations/query/find");

        var acquired = await ApiRegistryDocumentAcquirer.AcquireDocumentViewAsync(
            source, reference.RegistryEntityPointer!);
        using var stream = acquired.Document.OpenRead();
        using var copy = new MemoryStream();
        await stream.CopyToAsync(copy);
        var resolved = await ApiOperationDocumentResolver.ResolveAsync(acquired.Format,
            acquired.Document.ContentType!, copy.ToArray(), reference, new Uri(acquired.Document.Origin!));

        await Assert.That(acquired.VersionXid).IsEqualTo(fixture.Resource + "/versions/2");
        await Assert.That(acquired.ContentDigest).IsEqualTo(
            "sha256:" + Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant());
        await Assert.That(copy.ToArray().SequenceEqual(bytes)).IsTrue();
        await Assert.That(resolved.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(resolved.GraphQlOperation!.FieldDefinition).IsEqualTo("find(filter: Filters!): String");
        await Assert.That(resolved.GraphQlOperation.Arguments.Count).IsEqualTo(1);
        await Assert.That(resolved.GraphQlOperation.Arguments[0].Type).IsEqualTo("Filters!");
        await Assert.That(resolved.GraphQlOperation.ReturnType).IsEqualTo("String");
        await Assert.That(resolved.GraphQlOperation.IsStreaming).IsFalse();
    }

    [Test]
    public async Task CapturedPointerResolvesInputExtensionDefaultsFromTheExactGraphQlVersion()
    {
        const string field = "find(filter: Filter = { byName: \"sensor\" }): String";
        const string schema = "extend input Filter { byName: String } type Query { " +
            field + " } input Filter @oneOf { byId: ID }";
        var encoding = Encoding.Unicode;
        var bytes = encoding.GetPreamble().Concat(encoding.GetBytes(schema)).ToArray();
        var fixture = new Fixture();
        fixture.SetDocument("1", "type Query { find: ID }"u8.ToArray(), "GraphQL/September2025", "text/plain");
        fixture.SetDocument("2", bytes, "GraphQL/September2025", "text/plain; charset=utf-16");
        var source = fixture.Open();
        var reference = ApiOperationReference.Parse("#/apigroups/g/apis/a/versions/2:operations/query/find");

        var acquired = await ApiRegistryDocumentAcquirer.AcquireDocumentViewAsync(
            source, reference.RegistryEntityPointer!);
        using var stream = acquired.Document.OpenRead();
        using var copy = new MemoryStream();
        await stream.CopyToAsync(copy);
        var resolved = await ApiOperationDocumentResolver.ResolveAsync(acquired.Format,
            acquired.Document.ContentType!, copy.ToArray(), reference, new Uri(acquired.Document.Origin!));

        await Assert.That(acquired.VersionXid).IsEqualTo(fixture.Resource + "/versions/2");
        await Assert.That(acquired.ContentDigest).IsEqualTo(
            "sha256:" + Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant());
        await Assert.That(acquired.Context).IsEqualTo(source.Context);
        await Assert.That(copy.ToArray().SequenceEqual(bytes)).IsTrue();
        await Assert.That(resolved.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(resolved.GraphQlOperation!.RootType).IsEqualTo("Query");
        await Assert.That(resolved.GraphQlOperation.FieldDefinition).IsEqualTo(field);
        await Assert.That(resolved.GraphQlOperation.ReturnType).IsEqualTo("String");
        await Assert.That(resolved.GraphQlOperation.Arguments.Count).IsEqualTo(1);
        await Assert.That(resolved.GraphQlOperation.Arguments[0].Name).IsEqualTo("filter");
        await Assert.That(resolved.GraphQlOperation.Arguments[0].Type).IsEqualTo("Filter");
    }

    [Test]
    public async Task CapturedPointerPreservesDeprecationFromTheExactGraphQlVersion()
    {
        const string field =
            "find(old: Int! = 1 @deprecated(reason: \"Use new\")): String @deprecated";
        var bytes = Encoding.UTF8.GetBytes("type Query { " + field + " }");
        var fixture = new Fixture();
        fixture.SetDocument("1", "type Query { status: String }"u8.ToArray(), "GraphQL/September2025", "text/plain");
        fixture.SetDocument("2", bytes, "GraphQL/September2025", "text/plain");
        var source = fixture.Open();
        var reference = ApiOperationReference.Parse("#/apigroups/g/apis/a/versions/2:operations/query/find");

        var acquired = await ApiRegistryDocumentAcquirer.AcquireDocumentViewAsync(
            source, reference.RegistryEntityPointer!);
        using var stream = acquired.Document.OpenRead();
        using var copy = new MemoryStream();
        await stream.CopyToAsync(copy);
        var resolved = await ApiOperationDocumentResolver.ResolveAsync(acquired.Format,
            acquired.Document.ContentType!, copy.ToArray(), reference, new Uri(acquired.Document.Origin!));

        await Assert.That(acquired.VersionXid).IsEqualTo(fixture.Resource + "/versions/2");
        await Assert.That(acquired.ContentDigest).IsEqualTo(
            "sha256:" + Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant());
        await Assert.That(copy.ToArray().SequenceEqual(bytes)).IsTrue();
        await Assert.That(resolved.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(resolved.GraphQlOperation!.FieldDefinition).IsEqualTo(field);
        await Assert.That(resolved.GraphQlOperation.Arguments.Count).IsEqualTo(1);
        await Assert.That(resolved.GraphQlOperation.Arguments[0].Type).IsEqualTo("Int!");
    }

    [Test]
    public async Task CapturedPointerResolvesOneOfDefaultsFromTheExactGraphQlVersion()
    {
        const string field = "find(filter: Filter = { byId: \"123\" }): String";
        const string schema = "input Filter @oneOf { byId: ID byName: String @deprecated } type Query { " +
            field + " }";
        var bytes = Encoding.UTF8.GetBytes(schema);
        var fixture = new Fixture();
        fixture.SetDocument("1", "type Query { status: String }"u8.ToArray(), "GraphQL/September2025", "text/plain");
        fixture.SetDocument("2", bytes, "GraphQL/September2025", "text/plain");
        var source = fixture.Open();
        var reference = ApiOperationReference.Parse("#/apigroups/g/apis/a/versions/2:operations/query/find");

        var acquired = await ApiRegistryDocumentAcquirer.AcquireDocumentViewAsync(
            source, reference.RegistryEntityPointer!);
        using var stream = acquired.Document.OpenRead();
        using var copy = new MemoryStream();
        await stream.CopyToAsync(copy);
        var resolved = await ApiOperationDocumentResolver.ResolveAsync(acquired.Format,
            acquired.Document.ContentType!, copy.ToArray(), reference, new Uri(acquired.Document.Origin!));

        await Assert.That(acquired.VersionXid).IsEqualTo(fixture.Resource + "/versions/2");
        await Assert.That(acquired.ContentDigest).IsEqualTo(
            "sha256:" + Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant());
        await Assert.That(copy.ToArray().SequenceEqual(bytes)).IsTrue();
        await Assert.That(resolved.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(resolved.GraphQlOperation!.FieldDefinition).IsEqualTo(field);
        await Assert.That(resolved.GraphQlOperation.Arguments.Count).IsEqualTo(1);
        await Assert.That(resolved.GraphQlOperation.Arguments[0].Type).IsEqualTo("Filter");
    }

    [Test]
    public async Task CapturedPointerResolvesInterfaceFieldsFromTheExactGraphQlVersion()
    {
        const string field = "find(id: ID!): Node!";
        const string schema = "interface Node { id: ID! } " +
            "type Person implements Node { id: ID! } type Query { " + field + " }";
        var encoding = Encoding.Unicode;
        var bytes = encoding.GetPreamble().Concat(encoding.GetBytes(schema)).ToArray();
        var fixture = new Fixture();
        fixture.SetDocument("1", "type Query { find: String }"u8.ToArray(), "GraphQL/September2025", "text/plain");
        fixture.SetDocument("2", bytes, "GraphQL/September2025", "text/plain; charset=utf-16");
        var source = fixture.Open();
        var reference = ApiOperationReference.Parse("#/apigroups/g/apis/a/versions/2:operations/query/find");

        var acquired = await ApiRegistryDocumentAcquirer.AcquireDocumentViewAsync(
            source, reference.RegistryEntityPointer!);
        using var stream = acquired.Document.OpenRead();
        using var copy = new MemoryStream();
        await stream.CopyToAsync(copy);
        var resolved = await ApiOperationDocumentResolver.ResolveAsync(acquired.Format,
            acquired.Document.ContentType!, copy.ToArray(), reference, new Uri(acquired.Document.Origin!));

        await Assert.That(acquired.VersionXid).IsEqualTo(fixture.Resource + "/versions/2");
        await Assert.That(acquired.ContentDigest).IsEqualTo(
            "sha256:" + Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant());
        await Assert.That(copy.ToArray().SequenceEqual(bytes)).IsTrue();
        await Assert.That(resolved.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(resolved.GraphQlOperation!.FieldDefinition).IsEqualTo(field);
        await Assert.That(resolved.GraphQlOperation.ReturnType).IsEqualTo("Node!");
        await Assert.That(resolved.GraphQlOperation.Arguments.Count).IsEqualTo(1);
        await Assert.That(resolved.GraphQlOperation.Arguments[0].Type).IsEqualTo("ID!");
    }

    [Test]
    public async Task CapturedPointerResolvesObjectExtensionFromTheExactGraphQlVersion()
    {
        const string field = "\"Find\" find(id: ID!): [ID!]!";
        const string schema = "extend type Query { " + field + " } type Query { status: String }";
        var encoding = Encoding.Unicode;
        var bytes = encoding.GetPreamble().Concat(encoding.GetBytes(schema)).ToArray();
        var fixture = new Fixture();
        fixture.SetDocument("1", "type Query { find: String }"u8.ToArray(), "GraphQL/September2025", "text/plain");
        fixture.SetDocument("2", bytes, "GraphQL/September2025", "text/plain; charset=utf-16");
        var source = fixture.Open();
        var reference = ApiOperationReference.Parse("#/apigroups/g/apis/a/versions/2:operations/query/find");

        var acquired = await ApiRegistryDocumentAcquirer.AcquireDocumentViewAsync(
            source, reference.RegistryEntityPointer!);
        using var stream = acquired.Document.OpenRead();
        using var copy = new MemoryStream();
        await stream.CopyToAsync(copy);
        var resolved = await ApiOperationDocumentResolver.ResolveAsync(acquired.Format,
            acquired.Document.ContentType!, copy.ToArray(), reference, new Uri(acquired.Document.Origin!));

        await Assert.That(acquired.VersionXid).IsEqualTo(fixture.Resource + "/versions/2");
        await Assert.That(acquired.ContentDigest).IsEqualTo(
            "sha256:" + Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant());
        await Assert.That(acquired.Context).IsEqualTo(source.Context);
        await Assert.That(copy.ToArray().SequenceEqual(bytes)).IsTrue();
        await Assert.That(resolved.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(resolved.GraphQlOperation!.RootType).IsEqualTo("Query");
        await Assert.That(resolved.GraphQlOperation.FieldDefinition).IsEqualTo(field);
        await Assert.That(resolved.GraphQlOperation.ReturnType).IsEqualTo("[ID!]!");
        await Assert.That(resolved.GraphQlOperation.Arguments.Count).IsEqualTo(1);
        await Assert.That(resolved.GraphQlOperation.Arguments[0].Name).IsEqualTo("id");
        await Assert.That(resolved.GraphQlOperation.Arguments[0].Type).IsEqualTo("ID!");
        await Assert.That(resolved.GraphQlOperation.IsStreaming).IsFalse();
    }

    [Test]
    public async Task CapturedPointerResolvesInterfaceExtensionFromTheExactGraphQlVersion()
    {
        const string field = "find(id: ID!): String";
        const string schema = "extend interface Search { find(id: ID!): String } " +
            "type Query implements Search { status: String } interface Search { status: String } " +
            "extend type Query { " + field + " }";
        var encoding = Encoding.Unicode;
        var bytes = encoding.GetPreamble().Concat(encoding.GetBytes(schema)).ToArray();
        var fixture = new Fixture();
        fixture.SetDocument("1", "type Query { find: ID }"u8.ToArray(), "GraphQL/September2025", "text/plain");
        fixture.SetDocument("2", bytes, "GraphQL/September2025", "text/plain; charset=utf-16");
        var source = fixture.Open();
        var reference = ApiOperationReference.Parse("#/apigroups/g/apis/a/versions/2:operations/query/find");

        var acquired = await ApiRegistryDocumentAcquirer.AcquireDocumentViewAsync(
            source, reference.RegistryEntityPointer!);
        using var stream = acquired.Document.OpenRead();
        using var copy = new MemoryStream();
        await stream.CopyToAsync(copy);
        var resolved = await ApiOperationDocumentResolver.ResolveAsync(acquired.Format,
            acquired.Document.ContentType!, copy.ToArray(), reference, new Uri(acquired.Document.Origin!));

        await Assert.That(acquired.VersionXid).IsEqualTo(fixture.Resource + "/versions/2");
        await Assert.That(acquired.ContentDigest).IsEqualTo(
            "sha256:" + Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant());
        await Assert.That(acquired.Context).IsEqualTo(source.Context);
        await Assert.That(copy.ToArray().SequenceEqual(bytes)).IsTrue();
        await Assert.That(resolved.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(resolved.GraphQlOperation!.RootType).IsEqualTo("Query");
        await Assert.That(resolved.GraphQlOperation.FieldDefinition).IsEqualTo(field);
        await Assert.That(resolved.GraphQlOperation.ReturnType).IsEqualTo("String");
        await Assert.That(resolved.GraphQlOperation.Arguments.Count).IsEqualTo(1);
        await Assert.That(resolved.GraphQlOperation.Arguments[0].Name).IsEqualTo("id");
        await Assert.That(resolved.GraphQlOperation.Arguments[0].Type).IsEqualTo("ID!");
    }

    [Test]
    public async Task CapturedPointerResolvesEnumExtensionDefaultsFromTheExactGraphQlVersion()
    {
        const string field = "find(shade: Shade = EXTRA): Shade";
        const string schema = "extend enum Shade { EXTRA } type Query { " + field + " } enum Shade { BASE }";
        var encoding = Encoding.Unicode;
        var bytes = encoding.GetPreamble().Concat(encoding.GetBytes(schema)).ToArray();
        var fixture = new Fixture();
        fixture.SetDocument("1", "type Query { find: String }"u8.ToArray(), "GraphQL/September2025", "text/plain");
        fixture.SetDocument("2", bytes, "GraphQL/September2025", "text/plain; charset=utf-16");
        var source = fixture.Open();
        var reference = ApiOperationReference.Parse("#/apigroups/g/apis/a/versions/2:operations/query/find");

        var acquired = await ApiRegistryDocumentAcquirer.AcquireDocumentViewAsync(
            source, reference.RegistryEntityPointer!);
        using var stream = acquired.Document.OpenRead();
        using var copy = new MemoryStream();
        await stream.CopyToAsync(copy);
        var resolved = await ApiOperationDocumentResolver.ResolveAsync(acquired.Format,
            acquired.Document.ContentType!, copy.ToArray(), reference, new Uri(acquired.Document.Origin!));

        await Assert.That(acquired.VersionXid).IsEqualTo(fixture.Resource + "/versions/2");
        await Assert.That(acquired.ContentDigest).IsEqualTo(
            "sha256:" + Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant());
        await Assert.That(acquired.Context).IsEqualTo(source.Context);
        await Assert.That(copy.ToArray().SequenceEqual(bytes)).IsTrue();
        await Assert.That(resolved.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(resolved.GraphQlOperation!.RootType).IsEqualTo("Query");
        await Assert.That(resolved.GraphQlOperation.FieldDefinition).IsEqualTo(field);
        await Assert.That(resolved.GraphQlOperation.ReturnType).IsEqualTo("Shade");
        await Assert.That(resolved.GraphQlOperation.Arguments.Count).IsEqualTo(1);
        await Assert.That(resolved.GraphQlOperation.Arguments[0].Name).IsEqualTo("shade");
        await Assert.That(resolved.GraphQlOperation.Arguments[0].Type).IsEqualTo("Shade");
    }

    [Test]
    public async Task CapturedPointerResolvesUnionExtensionFromTheExactGraphQlVersion()
    {
        const string field = "find: Other";
        const string schema = "extend union Result = Other union Result = Base " +
            "interface Search { find: Result } type Query implements Search { " + field + " } " +
            "type Base { id: ID } type Other { id: ID }";
        var encoding = Encoding.Unicode;
        var bytes = encoding.GetPreamble().Concat(encoding.GetBytes(schema)).ToArray();
        var fixture = new Fixture();
        fixture.SetDocument("1", "type Query { find: String }"u8.ToArray(), "GraphQL/September2025", "text/plain");
        fixture.SetDocument("2", bytes, "GraphQL/September2025", "text/plain; charset=utf-16");
        var source = fixture.Open();
        var reference = ApiOperationReference.Parse("#/apigroups/g/apis/a/versions/2:operations/query/find");

        var acquired = await ApiRegistryDocumentAcquirer.AcquireDocumentViewAsync(
            source, reference.RegistryEntityPointer!);
        using var stream = acquired.Document.OpenRead();
        using var copy = new MemoryStream();
        await stream.CopyToAsync(copy);
        var resolved = await ApiOperationDocumentResolver.ResolveAsync(acquired.Format,
            acquired.Document.ContentType!, copy.ToArray(), reference, new Uri(acquired.Document.Origin!));

        await Assert.That(acquired.VersionXid).IsEqualTo(fixture.Resource + "/versions/2");
        await Assert.That(acquired.ContentDigest).IsEqualTo(
            "sha256:" + Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant());
        await Assert.That(acquired.Context).IsEqualTo(source.Context);
        await Assert.That(copy.ToArray().SequenceEqual(bytes)).IsTrue();
        await Assert.That(resolved.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(resolved.GraphQlOperation!.RootType).IsEqualTo("Query");
        await Assert.That(resolved.GraphQlOperation.FieldDefinition).IsEqualTo(field);
        await Assert.That(resolved.GraphQlOperation.ReturnType).IsEqualTo("Other");
        await Assert.That(resolved.GraphQlOperation.Arguments.Count).IsEqualTo(0);
    }

    [Test]
    [Arguments(false, "1")]
    [Arguments(true, "2")]
    public async Task FormattedDocumentViewPointerSelectsTheAnonymousOperationInTheCapturedVersion(
        bool explicitVersion, string expectedVersion)
    {
        var fixture = new Fixture("g:1", "api~one");
        fixture.SetDocument("1", """
            {"openapi":"3.1.1","webhooks":{"event:/~":{"post":{"summary":"1"}}}}
            """u8.ToArray(), "OpenAPI/3.1", "application/json");
        fixture.SetDocument("2", """
            {"openapi":"3.1.1","webhooks":{"event:/~":{"post":{"summary":"2"}}}}
            """u8.ToArray(), "OpenAPI/3.1", "application/json");
        var path = RegistryPath.Parse(fixture.Resource + (explicitVersion ? "/versions/2" : ""));
        var locator = ApiOperationReference.FormatDocumentViewJsonPointerReference(path, ["webhooks", "event:/~", "post"]);
        await Assert.That(locator).IsEqualTo("#/apigroups/g%3A1/apis/api~0one" +
            (explicitVersion ? "/versions/2" : "") + ":/webhooks/event%3A~1~0/post");

        var reference = ApiOperationReference.Parse(locator);
        var acquired = await ApiRegistryDocumentAcquirer.AcquireDocumentViewAsync(fixture.Open(),
            reference.RegistryEntityPointer!);
        await Assert.That(acquired.VersionXid).IsEqualTo(fixture.Resource + "/versions/" + expectedVersion);
        using var stream = acquired.Document.OpenRead();
        using var copy = new MemoryStream();
        await stream.CopyToAsync(copy);
        var resolved = ApiOperationDocumentResolver.Resolve(acquired.Format, acquired.Document.ContentType!, copy.ToArray(), reference);
        await Assert.That(resolved.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(resolved.Operation.TryGetProperty("operationId", out _)).IsFalse();
        await Assert.That(resolved.Operation.GetProperty("summary").GetString()).IsEqualTo(expectedVersion);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task FormattedNamedLocatorRetainsEscapedIdentifiersAndSelectsTheExactOperation(bool documentView)
    {
        const string operation = "Get #/caf\u00e9~%2F";
        const string selector = "operations/Get%20%23~1caf%C3%A9~0%252F";
        var fixture = new Fixture("g:1", "api~one");
        fixture.SetDocument("2", """
            {"openapi":"3.1.1","paths":{"/users":{"get":{"operationId":"Get #/caf\u00e9~%2F"}}}}
            """u8.ToArray(), "OpenAPI/3.1", "application/json");
        var xid = fixture.Resource + "/versions/2";
        var locator = documentView
            ? ApiOperationReference.FormatDocumentViewNamedOperationReference(RegistryPath.Parse(xid), operation)
            : ApiOperationReference.FormatNamedOperationReference(xid, operation);
        await Assert.That(locator).IsEqualTo(documentView
            ? "#/apigroups/g%3A1/apis/api~0one/versions/2:" + selector
            : xid + "#" + selector);
        var reference = ApiOperationReference.Parse(locator);
        var source = fixture.Open();
        var acquired = documentView
            ? await ApiRegistryDocumentAcquirer.AcquireDocumentViewAsync(source, reference.RegistryEntityPointer!)
            : await ApiRegistryDocumentAcquirer.AcquireAsync(source, reference.EntityReference!);
        await Assert.That(acquired.VersionXid).IsEqualTo(xid);
        using var stream = acquired.Document.OpenRead();
        using var bytes = new MemoryStream();
        await stream.CopyToAsync(bytes);
        var result = ApiOperationDocumentResolver.Resolve(acquired.Format, acquired.Document.ContentType!, bytes.ToArray(), reference);
        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(result.Operation.GetProperty("operationId").GetString()).IsEqualTo(operation);
    }

    [Test]
    public async Task CapturedPointerDecodesColonAndTildeInEntityIdentifiersOnce()
    {
        var fixture = new Fixture("g:1", "api~one");
        var reference = ApiOperationReference.Parse(fixture.Reference("2"));
        await Assert.That(reference.RegistryEntityPointer!.SequenceEqual(
            ["apigroups", "g:1", "apis", "api~one", "versions", "2"])).IsTrue();

        var acquired = await ApiRegistryDocumentAcquirer.AcquireDocumentViewAsync(
            fixture.Open(), reference.RegistryEntityPointer!);

        await Assert.That(acquired.VersionXid).IsEqualTo(fixture.Resource + "/versions/2");
    }

    [Test]
    public async Task MissingCapturedVersionDoesNotSelectTheDefaultOrReadDocuments()
    {
        var fixture = new Fixture();
        var reference = ApiOperationReference.Parse(fixture.Reference("missing"));
        var budget = new FederationReadBudget();

        var failure = await Assert.That(async () =>
            await ApiRegistryDocumentAcquirer.AcquireDocumentViewAsync(
                fixture.Open(), reference.RegistryEntityPointer!, budget)).Throws<FederationException>()
            ?? throw new InvalidOperationException("Expected a missing captured Version.");

        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.NotFound);
        await Assert.That(budget.Requests).IsEqualTo(0L);
    }

    [Test]
    public async Task MissingCapturedDocumentDoesNotSelectAnotherVersion()
    {
        var fixture = new Fixture();
        fixture.Documents.Remove(fixture.Resource + "/versions/2");
        fixture.SetDocumentUrl("2", "https://external.example/contracts/api.json");
        var reference = ApiOperationReference.Parse(fixture.Reference("2"));
        var budget = new FederationReadBudget();

        var failure = await Assert.That(async () =>
            await ApiRegistryDocumentAcquirer.AcquireDocumentViewAsync(
                fixture.Open(), reference.RegistryEntityPointer!, budget)).Throws<FederationException>()
            ?? throw new InvalidOperationException("Expected a missing captured Document.");

        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.NotFound);
        await Assert.That(budget.Requests).IsEqualTo(2L);
    }

    [Test]
    [Arguments("#/apigroups/G/apis/a:operations/Get", FederationErrorCode.NotFound)]
    [Arguments("#/apigroups/g/apis/A:operations/Get", FederationErrorCode.NotFound)]
    [Arguments("#/apigroups/g/apis/a/Versions/2:operations/Get", FederationErrorCode.UnsupportedOperation)]
    [Arguments("#/apigroups/g/apis/a/versions/2A:operations/Get", FederationErrorCode.NotFound)]
    [Arguments("#/apigroups/g/apis/a~1b:operations/Get", FederationErrorCode.InvalidPackage)]
    public async Task CapturedPointerUsesExactTokensAndRejectsInvalidIdentifiers(
        string text, FederationErrorCode expected)
    {
        var fixture = new Fixture();
        var reference = ApiOperationReference.Parse(text);
        var budget = new FederationReadBudget();

        var failure = await Assert.That(async () =>
            await ApiRegistryDocumentAcquirer.AcquireDocumentViewAsync(
                fixture.Open(), reference.RegistryEntityPointer!, budget)).Throws<FederationException>()
            ?? throw new InvalidOperationException("Expected a pointer rejection.");

        await Assert.That(failure.Code).IsEqualTo(expected);
        await Assert.That(budget.Requests).IsEqualTo(0L);
    }

    [Test]
    public async Task CapturedPointerFollowsOneLocalAliasOnlyForResourceSelection()
    {
        var fixture = new Fixture();
        var alias = fixture.AddAlias("alias");
        var source = fixture.Open();
        var resource = ApiOperationReference.Parse(alias + ":operations/Get");

        var acquired = await ApiRegistryDocumentAcquirer.AcquireDocumentViewAsync(
            source, resource.RegistryEntityPointer!);

        await Assert.That(acquired.VersionXid).IsEqualTo(fixture.Resource + "/versions/1");
        var version = ApiOperationReference.Parse(alias + "/versions/2:operations/Get");
        var failure = await Assert.That(async () =>
            await ApiRegistryDocumentAcquirer.AcquireDocumentViewAsync(source, version.RegistryEntityPointer!))
            .Throws<FederationException>()
            ?? throw new InvalidOperationException("Expected an absent alias Version.");
        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.NotFound);
    }

    [Test]
    public async Task CapturedPointerRejectsAGroupThatIsNotAnApiGroupBeforeReading()
    {
        var fixture = new Fixture(groupSingular: "othergroup");
        var reference = ApiOperationReference.Parse(fixture.Reference(null));
        var budget = new FederationReadBudget();

        var failure = await Assert.That(async () =>
            await ApiRegistryDocumentAcquirer.AcquireDocumentViewAsync(
                fixture.Open(), reference.RegistryEntityPointer!, budget)).Throws<FederationException>()
            ?? throw new InvalidOperationException("Expected a non-API model rejection.");

        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.UnsupportedOperation);
        await Assert.That(budget.Requests).IsEqualTo(0L);
    }

    [Test]
    public async Task CapturedPointerUsesOneSnapshotOfTheCallerSuppliedShape()
    {
        var fixture = new Fixture();
        var pointer = new ChangingCountPointer(["apigroups", "g", "apis", "a"]);

        var acquired = await ApiRegistryDocumentAcquirer.AcquireDocumentViewAsync(fixture.Open(), pointer);

        await Assert.That(acquired.VersionXid).IsEqualTo(fixture.Resource + "/versions/1");
        await Assert.That(pointer.CountReads).IsEqualTo(1);
    }

    [Test]
    [Arguments("#/apigroups/g:operations/Get")]
    [Arguments("#/apigroups/g/apis/a/meta:operations/Get")]
    [Arguments("#/apigroups/g/apis/a/format:operations/Get")]
    public async Task CapturedPointerRejectsNonApiEntitiesBeforeReading(string text)
    {
        var fixture = new Fixture();
        var reference = ApiOperationReference.Parse(text);
        var budget = new FederationReadBudget();

        var failure = await Assert.That(async () =>
            await ApiRegistryDocumentAcquirer.AcquireDocumentViewAsync(
                fixture.Open(), reference.RegistryEntityPointer!, budget)).Throws<FederationException>()
            ?? throw new InvalidOperationException("Expected a non-API pointer rejection.");

        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.UnsupportedOperation);
        await Assert.That(budget.Requests).IsEqualTo(0L);
    }

    [Test]
    public async Task CapturedPointerUsesSharedLimitsAndHonorsCancellationBeforeReads()
    {
        var fixture = new Fixture();
        var reference = ApiOperationReference.Parse(fixture.Reference(null));
        var source = fixture.Open();
        var observed = new FederationReadBudget();
        await ApiRegistryDocumentAcquirer.AcquireDocumentViewAsync(source, reference.RegistryEntityPointer!, observed);
        var exact = new FederationReadBudget(new(maxWork: observed.Work));
        var acquired = await ApiRegistryDocumentAcquirer.AcquireDocumentViewAsync(
            fixture.Open(), reference.RegistryEntityPointer!, exact);
        await Assert.That(acquired.VersionXid).IsEqualTo(fixture.Resource + "/versions/1");
        await Assert.That(exact.Work).IsEqualTo(observed.Work);

        var exhausted = new FederationReadBudget(new(maxWork: 1));
        var failure = await Assert.That(async () =>
            await ApiRegistryDocumentAcquirer.AcquireDocumentViewAsync(
                fixture.Open(), reference.RegistryEntityPointer!, exhausted)).Throws<FederationException>()
            ?? throw new InvalidOperationException("Expected a pointer work limit.");
        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        await Assert.That(exhausted.Requests).IsEqualTo(0L);

        var shallow = new FederationReadBudget(new(maxDepth: 3));
        var depthFailure = await Assert.That(async () =>
            await ApiRegistryDocumentAcquirer.AcquireDocumentViewAsync(
                fixture.Open(), reference.RegistryEntityPointer!, shallow)).Throws<FederationException>()
            ?? throw new InvalidOperationException("Expected a pointer depth limit.");
        await Assert.That(depthFailure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        await Assert.That(shallow.Requests).IsEqualTo(0L);

        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var cancelled = new FederationReadBudget();
        await Assert.That(async () =>
            await ApiRegistryDocumentAcquirer.AcquireDocumentViewAsync(
                fixture.Open(), reference.RegistryEntityPointer!, cancelled, cancellation.Token))
            .Throws<OperationCanceledException>();
        await Assert.That(cancelled.Requests).IsEqualTo(0L);
        await Assert.That(cancelled.Work).IsEqualTo(0L);
    }

    private sealed class ChangingCountPointer(string[] values) : IReadOnlyList<string>
    {
        internal int CountReads { get; private set; }
        public int Count => ++CountReads == 1 ? values.Length : values.Length + 2;
        public string this[int index] => values[index];
        public IEnumerator<string> GetEnumerator() => ((IEnumerable<string>)values).GetEnumerator();
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private sealed class Fixture
    {
        private const string Timestamp = "2025-01-02T03:04:05Z";
        internal static readonly byte[] First = Encoding.UTF8.GetBytes(
            """{"openapi":"3.1.1","paths":{"/first":{"get":{"operationId":"Get","responses":{"200":{"description":"ok"}}}}}}""");
        internal static readonly byte[] Second = Encoding.UTF8.GetBytes(
            """{"openapi":"3.1.1","paths":{"/second":{"get":{"operationId":"Get","responses":{"200":{"description":"ok"}}}}}}""");
        private readonly RegistryModel _model;
        private readonly string _groupId;
        private readonly string _apiId;
        private readonly JsonObject _root;
        internal string Resource { get; }
        internal Dictionary<string, FederationDocument> Documents { get; }

        internal Fixture(string groupId = "g", string apiId = "a", string groupSingular = "apigroup")
        {
            _groupId = groupId;
            _apiId = apiId;
            var model = JsonNode.Parse("""
                {"groups":{"apigroups":{"singular":"apigroup","resources":{"apis":{"singular":"api",
                "singleversionroot":true,"attributes":{"format":{"type":"string","required":true}}}}}}}
                """)!;
            model["groups"]!["apigroups"]!["singular"] = groupSingular;
            _model = RegistryModel.Compile(RegistryJson.Parse(model.ToJsonString()));
            var groupXid = "/apigroups/" + Uri.EscapeDataString(groupId);
            Resource = groupXid + "/apis/" + Uri.EscapeDataString(apiId);
            var groupPointer = "#/apigroups/" + PointerToken(groupId);
            var resourcePointer = groupPointer + "/apis/" + PointerToken(apiId);
            JsonObject Version(string id) => new()
            {
                ["apiid"] = apiId,
                ["versionid"] = id,
                ["xid"] = Resource + "/versions/" + id,
                ["self"] = resourcePointer + "/versions/" + id,
                ["isdefault"] = id == "1",
                ["ancestorid"] = "1",
                ["epoch"] = 1,
                ["createdat"] = Timestamp,
                ["modifiedat"] = Timestamp,
                ["format"] = "OpenAPI/3.1",
                ["contenttype"] = "application/json"
            };
            _root = new()
            {
                ["registryid"] = "captured",
                ["specversion"] = "1.0-rc4",
                ["xid"] = "/",
                ["self"] = "#",
                ["epoch"] = 1,
                ["createdat"] = Timestamp,
                ["modifiedat"] = Timestamp,
                ["modelsource"] = JsonNode.Parse(_model.Source.RootElement.GetRawText()),
                ["capabilities"] = JsonNode.Parse("""
                    {"available":{"entities":{"mutable":false},"model":{"mutable":false},
                    "capabilities":{"mutable":false}},"federation":{"resolution":"producer"}}
                    """),
                ["apigroups"] = new JsonObject
                {
                    [groupId] = new JsonObject
                    {
                        [groupSingular + "id"] = groupId,
                        ["xid"] = groupXid,
                        ["self"] = groupPointer,
                        ["epoch"] = 1,
                        ["createdat"] = Timestamp,
                        ["modifiedat"] = Timestamp,
                        ["apis"] = new JsonObject
                        {
                            [apiId] = new JsonObject
                            {
                                ["apiid"] = apiId,
                                ["xid"] = Resource,
                                ["self"] = resourcePointer,
                                ["metaurl"] = resourcePointer + "/meta",
                                ["meta"] = new JsonObject
                                {
                                    ["apiid"] = apiId,
                                    ["xid"] = Resource + "/meta",
                                    ["self"] = resourcePointer + "/meta",
                                    ["epoch"] = 1,
                                    ["createdat"] = Timestamp,
                                    ["modifiedat"] = Timestamp,
                                    ["readonly"] = false,
                                    ["defaultversionid"] = "1",
                                    ["defaultversionsticky"] = true,
                                    ["defaultversionurl"] = resourcePointer + "/versions/1"
                                },
                                ["versions"] = new JsonObject { ["1"] = Version("1"), ["2"] = Version("2") }
                            }
                        }
                    }
                }
            };
            Documents = new(StringComparer.Ordinal)
            {
                [Resource + "/versions/1"] = new(First, "application/json", documentOrigin: "https://api.example/1"),
                [Resource + "/versions/2"] = new(Second, "application/json", documentOrigin: "https://api.example/2")
            };
        }

        internal string Reference(string? version) =>
            "#/apigroups/" + PointerToken(_groupId) + "/apis/" + PointerToken(_apiId) +
            (version is null ? "" : "/versions/" + PointerToken(version)) + ":operations/Get";

        internal string AddAlias(string aliasId)
        {
            var groupXid = "/apigroups/" + Uri.EscapeDataString(_groupId);
            var xid = groupXid + "/apis/" + Uri.EscapeDataString(aliasId);
            var pointer = "#/apigroups/" + PointerToken(_groupId) + "/apis/" + PointerToken(aliasId);
            _root["apigroups"]![_groupId]!["apis"]![aliasId] = new JsonObject
            {
                ["apiid"] = aliasId,
                ["xid"] = xid,
                ["self"] = pointer,
                ["metaurl"] = pointer + "/meta",
                ["meta"] = new JsonObject
                {
                    ["apiid"] = aliasId,
                    ["xid"] = xid + "/meta",
                    ["self"] = pointer + "/meta",
                    ["xref"] = Resource
                }
            };
            return pointer;
        }

        internal void SetDocumentUrl(string version, string url) =>
            _root["apigroups"]![_groupId]!["apis"]![_apiId]!["versions"]![version]!["apiurl"] = url;

        internal void SetDocument(string version, byte[] bytes, string format, string contentType)
        {
            var metadata = _root["apigroups"]![_groupId]!["apis"]![_apiId]!["versions"]![version]!;
            metadata["format"] = format;
            metadata["contenttype"] = contentType;
            Documents[Resource + "/versions/" + version] =
                new(bytes, contentType, documentOrigin: "https://api.example/" + version);
        }

        internal CapturedRegistryReadSource Open() =>
            new(Encoding.UTF8.GetBytes(_root.ToJsonString()), _model,
                new("capture", "urn:test:api", "snapshot", true), Documents);

        private static string PointerToken(string value) =>
            Uri.EscapeDataString(value.Replace("~", "~0", StringComparison.Ordinal)
                .Replace("/", "~1", StringComparison.Ordinal));
    }
}
