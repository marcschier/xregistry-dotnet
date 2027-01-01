// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Numerics;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TUnit.Assertions;
using TUnit.Core;
using XRegistry.Client;
using XRegistry.Federation;
using XRegistry.Http;
using XRegistry.Models;
using XRegistry.Publication;
using XRegistry.Server;
using XRegistry.Validation;

namespace XRegistry.AspNetCore.Tests;

public class HttpTests
{
    [Test]
    [Arguments("thingmodel", "model", "application/tm+json")]
    [Arguments("thingdescription", "instance", "application/td+json")]
    public async Task WotVersionDocumentAndShortUrlsServeTheExactInlineToken(string kind, string field, string mediaType)
    {
        await using var host = await TestHost.StartAsync(model: BuiltInRegistryModels.Compile(RegistryModelKind.Wot),
            useBoundPublicRoot: true, allowCapabilityUpdates: true);
        using var enabled = await host.Client.PatchAsync("/capabilities",
            new StringContent("""{"shortself":true}""", Encoding.UTF8, "application/json"));
        await Assert.That(enabled.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var resource = "/" + kind + "groups/group/" + kind + "s/pump";
        var path = resource + "/versions/1.0.0";
        var document = $$$"""
            {
              "@context":"https://www.w3.org/2022/wot/td/v1.1",
              "@type":"{{{(kind == "thingmodel" ? "tm:ThingModel" : "Thing")}}}",
              "id" : "urn:test:pump:v1", "version": { "{{{field}}}" : "1.0.0" }, "title":"\u0050ump"
            }
            """;
        var input = $$$"""{"wotid":"urn:test:pump:v1","{{{kind}}}":{{{document}}}}""";
        using var created = await host.Client.PutAsync(path + "$details", new StringContent(input, Encoding.UTF8, "application/json"));
        await Assert.That(created.StatusCode).IsEqualTo(HttpStatusCode.Created).Because(await created.Content.ReadAsStringAsync());
        using var details = await host.Client.GetAsync(path + "$details");
        var metadata = RegistryJson.Parse(await details.Content.ReadAsByteArrayAsync()).RootElement;
        var documentUrl = new Uri(host.Client.BaseAddress!, path).AbsoluteUri;
        await Assert.That(metadata.GetProperty("self").GetString()).IsEqualTo(documentUrl + "$details");
        await Assert.That(metadata.GetProperty("documenturl").GetString()).IsEqualTo(documentUrl);
        foreach (var fieldName in new[] { "documenturl", "shortself" })
        {
            var url = new Uri(metadata.GetProperty(fieldName).GetString()!);
            await Assert.That(url.Authority).IsEqualTo(host.Client.BaseAddress!.Authority);
            using var response = await host.Client.GetAsync(url);
            await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
            await Assert.That(response.Content.Headers.ContentType?.MediaType).IsEqualTo(mediaType);
            await Assert.That(await response.Content.ReadAsStringAsync()).IsEqualTo(document);
            await Assert.That(RegistryHeaderEncoding.Decode(response.Headers.GetValues("xRegistry-self").Single())).IsEqualTo(documentUrl);
            await Assert.That(RegistryHeaderEncoding.Decode(response.Headers.GetValues("xRegistry-detailsurl").Single()))
                .IsEqualTo(documentUrl + "$details");
        }
        using var projected = await host.Client.GetAsync(path + "$doc");
        var doc = RegistryJson.Parse(await projected.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(doc.GetProperty("self").GetString()).IsEqualTo("#");
        await Assert.That(doc.TryGetProperty("documenturl", out _) || doc.TryGetProperty("shortself", out _)).IsFalse();
    }

    [Test]
    [Arguments("""{"feature":"blocked"}""")]
    [Arguments("""{"future":"blocked"}""")]
    [Arguments("""{"settings":{"feature":"blocked"}}""")]
    public async Task DisabledExtensionsFailAtomicallyWhileUnknownValuesRoundTrip(string update)
    {
        var store = new InMemoryRegistryPersistence();
        var engine = new RegistryEngine(new()
        {
            RegistryId = "extensions",
            PublicRoot = new("https://registry.example"),
            Model = RegistryModel.Compile(RegistryJson.Parse("""
                {"groups":{"gs":{"singular":"g","attributes":{"feature":"string","opaque":"any",
                  "settings":{"type":"object","attributes":{"feature":"string"}},"*":"any"}}}}
                """)),
            IsExtensionDisabled = static (path, pointer) => path.ToXid() == "/gs/g" &&
                pointer is "/feature" or "/future" or "/settings/feature"
        }, store, new PermitPolicy());
        await using var host = await TestHost.StartAsync(hostBackend: engine);
        using var created = await host.Client.PutAsync("/gs/g",
            Json("""{"opaque":{"feature":"kept"},"unrecognized":[1,2]}"""));
        await Assert.That(created.StatusCode).IsEqualTo(HttpStatusCode.Created);
        using var before = await store.ReadSnapshotAsync();
        using var rejected = await host.Client.PatchAsync("/gs/g", Json(update));
        await Assert.That(rejected.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        var error = RegistryJson.Parse(await rejected.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(error.GetProperty("code").GetString()).IsEqualTo("invalid_attribute");
        using var after = await store.ReadSnapshotAsync();
        await Assert.That(after.Generation).IsEqualTo(before.Generation);
        using var read = await host.Client.GetAsync("/gs/g");
        var entity = RegistryJson.Parse(await read.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(entity.GetProperty("opaque").GetProperty("feature").GetString()).IsEqualTo("kept");
        await Assert.That(entity.GetProperty("unrecognized").GetRawText()).IsEqualTo("[1,2]");
        await Assert.That(entity.GetProperty("epoch").GetInt32()).IsZero();
        using var enabled = await host.Client.PutAsync("/gs/other", Json(update));
        await Assert.That(enabled.StatusCode).IsEqualTo(HttpStatusCode.Created);
    }

    [Test]
    public async Task PublisherRefusalDoesNotDiscloseOrCommitRejectedCatalogData()
    {
        var store = new InMemoryRegistryPersistence();
        var backend = new RegistryEngine(new()
        {
            RegistryId = "catalog",
            PublicRoot = new("https://catalog.example/registry"),
            Model = BuiltInRegistryModels.CompileForServer(RegistryModelKind.Registry),
            ApprovePublicMetadata = static (_, metadata, _) =>
                !metadata.TryGetProperty("extension", out _) && !metadata.TryGetProperty("weburl", out _)
        }, store, new PermitPolicy());
        await using var host = await TestHost.StartAsync(hostBackend: backend);
        using var before = await store.ReadSnapshotAsync();
        foreach (var data in new[]
        {
            """{"extension":{"opaque":"private-marker"}}""",
            """{"weburl":"https://web.example/?access=private-marker"}"""
        })
        {
            using var content = new StringContent(data, Encoding.UTF8, "application/json");
            using var response = await host.Client.PutAsync("/categories/c/registries/r", content);
            await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Forbidden);
            await Assert.That(response.Headers.Contains("xRegistry-xregcorrelationid")).IsFalse();
            await Assert.That(response.Headers.ToString()).DoesNotContain("private-marker");
            await Assert.That(await response.Content.ReadAsStringAsync()).DoesNotContain("private-marker");
        }
        using var after = await store.ReadSnapshotAsync();
        await Assert.That(after.Generation).IsEqualTo(before.Generation);
        using var accepted = await host.Client.PutAsync("/categories/c/registries/r", new StringContent("{}", Encoding.UTF8, "application/json"));
        await Assert.That(accepted.StatusCode).IsEqualTo(HttpStatusCode.Created);
    }

    [Test]
    [Arguments("GET")]
    [Arguments("PUT")]
    [Arguments("OPTIONS")]
    [Arguments("DELETE")]
    public async Task UnsupportedOptionalPathIsNotAMethodOrAvailabilityFailure(string method)
    {
        var backend = new TestRegistryHostBackend { OmittedPath = RegistryPathKind.ModelSource };
        await using var host = await TestHost.StartAsync(hostBackend: backend, httpOptions: new() { MountPath = "/registry" });
        using var request = new HttpRequestMessage(new HttpMethod(method), "/registry/modelsource?unused=1");
        using var response = await host.Client.SendAsync(request);
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        var problem = RegistryJson.Parse(await response.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(problem.GetProperty("code").GetString()).IsEqualTo("api_not_found");
        await Assert.That(problem.GetProperty("subject").GetString()).IsEqualTo("/registry/modelsource");
        await Assert.That(backend.AuthorizationCount).IsEqualTo(1);
        await Assert.That(backend.ExecutionCount).IsZero();
        using var unsupported = await host.Client.DeleteAsync("/registry/model");
        await Assert.That(unsupported.StatusCode).IsEqualTo(HttpStatusCode.MethodNotAllowed);
        await Assert.That(RegistryJson.Parse(await unsupported.Content.ReadAsByteArrayAsync()).RootElement
            .GetProperty("code").GetString()).IsEqualTo("action_not_supported");
        await Assert.That(backend.ExecutionCount).IsZero();
    }

    [Test]
    public async Task RawOpenUsdReplacementErasesThePreviousTypeWithoutReapplyingTheCreationDefault()
    {
        await using var host = await TestHost.StartAsync(model: BuiltInRegistryModels.Compile(RegistryModelKind.OpenUsd));
        using var seed = await host.Client.PutAsync("/usdassetgroups/g", Json("""
            {"name":"g","rootlayer":"scene.usda","usdassets":{"scene.usda":{
              "name":"scene.usda","assetidentifier":"scene.usda","assetkind":"RootLayer",
              "format":"OpenUSD/1.0","contenttype":"application/octet-stream","usdassetbase64":"I3VzZGEgMS4wCg=="}}}
            """));
        await Assert.That(seed.StatusCode).IsEqualTo(HttpStatusCode.Created).Because(await seed.Content.ReadAsStringAsync());
        const string path = "/usdassetgroups/g/usdassets/scene.usda/versions/1";
        var before = RegistryJson.Parse(await host.Client.GetByteArrayAsync(path + "$details")).RootElement;
        await Assert.That(before.GetProperty("contenttype").GetString()).IsEqualTo("application/octet-stream");
        var bytes = "#usda 1.0\n# revised\n"u8.ToArray();
        using var updated = await host.Client.PutAsync(path, new ByteArrayContent(bytes));
        await Assert.That(updated.StatusCode).IsEqualTo(HttpStatusCode.OK).Because(await updated.Content.ReadAsStringAsync());
        var after = RegistryJson.Parse(await host.Client.GetByteArrayAsync(path + "$details")).RootElement;
        await Assert.That(after.TryGetProperty("contenttype", out _)).IsFalse();
        await Assert.That(after.GetProperty("format").GetString()).IsEqualTo("OpenUSD/1.0");
        await Assert.That(after.GetProperty("assetidentifier").GetString()).IsEqualTo("scene.usda");
        await Assert.That((await host.Client.GetByteArrayAsync(path)).SequenceEqual(bytes)).IsTrue();
    }

    [Test]
    public async Task BareRetainsClientFieldsAndNamedAndWildcardExtensionsAcrossNestedVersions()
    {
        var model = RegistryModel.Compile(RegistryJson.Parse("""
            {"groups":{"teams":{"singular":"team","resources":{"files":{"singular":"file",
              "attributes":{"color":{"type":"string"},"*":{"type":"any"}}}}}}}
            """));
        await using var host = await TestHost.StartAsync(model: model);
        const string path = "/teams/g/files/f";
        const string fields = """
            {"color":"teal","vendor":{"nested":[1,false]},"format":"unknown/v1","name":"report",
             "documentation":"https://docs.example/report","icon":"https://docs.example/icon.png",
             "contenttype":"text/plain","description":"draft","labels":{"status":"new"}}
            """;
        var input = JsonNode.Parse(fields)!;
        input["file"] = "body";
        input["meta"] = new JsonObject { ["compatibility"] = "backward" };
        using var write = await host.Client.PutAsync(path + "$details", Json(input.ToJsonString()));
        await Assert.That(write.StatusCode).IsEqualTo(HttpStatusCode.Created);
        var bare = JsonNode.Parse(await host.Client.GetStringAsync(path + "$bare?inline=meta,versions"))!;
        var expected = JsonNode.Parse(fields)!;
        expected["meta"] = new JsonObject { ["compatibility"] = "backward" };
        expected["versions"] = new JsonObject { ["1"] = JsonNode.Parse(fields) };
        await Assert.That(JsonNode.DeepEquals(bare, expected)).IsTrue().Because(bare.ToJsonString());
    }

    [Test]
    public async Task EventDescriptorDocumentationRequiresOneAuthorizedDocumentCoveringVersionAndEvents()
    {
        var reads = 0;
        var complete = false;
        await using var publisher = await TestHost.StartAsync(configureEndpoints: app =>
            app.MapGet("/about", () =>
            {
                reads++;
                return Results.Text(complete ? "Pump v1: pressure.changed" : "Pump v1");
            }));
        var approved = new Uri(publisher.Client.BaseAddress!, "/about");
        var model = BuiltInRegistryModels.CompileForServer(RegistryModelKind.Descriptor);
        var engine = new RegistryEngine(new()
        {
            PublicRoot = new("https://registry.example"),
            RegistryId = "descriptors",
            Model = model,
            ProtectPublishedDescriptors = true,
            DescriptorPublicationValidator = (check, token) => check.ValidateEventDocumentationAsync(
                async (uri, ct) => uri.OriginalString == approved.AbsoluteUri &&
                    await publisher.Client.GetStringAsync(uri, ct) == "Pump v1: pressure.changed", token)
        }, new InMemoryRegistryPersistence(), new PermitPolicy());
        var caller = new RegistryOperationContext(new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, "publisher")], "test")));
        const string path = "/descriptorgroups/g/descriptors/pump/versions/v1";
        ValueTask<RegistryResult> Publish(string url) => engine.ExecuteAsync(new(RegistryAction.Replace, RegistryPath.Parse(path))
        {
            Metadata = RegistryJson.Parse(new JsonObject { ["documentation"] = url }.ToJsonString())
        }, caller);
        foreach (var url in new[] { "/about", "ftp://example.test/about", "https://other.invalid/about", approved.AbsoluteUri })
        {
            var rejected = await Assert.That(async () => await Publish(url)).Throws<RegistryException>();
            await Assert.That(rejected!.Diagnostic.Code).IsEqualTo("invalid_attribute");
        }
        await Assert.That(reads).IsEqualTo(1);
        await Assert.That(await engine.ReadEventBatchesAsync(caller)).IsEmpty();
        complete = true;
        var published = await Publish(approved.AbsoluteUri);
        await Assert.That(published.Kind).IsEqualTo(RegistryResultKind.Created);
        await Assert.That(published.Metadata!.RootElement.GetProperty("documentation").GetString()).IsEqualTo(approved.AbsoluteUri);
        await Assert.That(reads).IsEqualTo(2);
        var absent = await engine.ExecuteAsync(new(RegistryAction.Replace, RegistryPath.Parse(path + "b"))
        {
            Metadata = RegistryJson.Parse("{}")
        }, caller);
        await Assert.That(absent.Metadata!.RootElement.TryGetProperty("documentation", out _)).IsFalse();
        await Assert.That(reads).IsEqualTo(2);
        await using var catalog = await TestHost.StartAsync(model: model);
        using var created = await catalog.Client.PutAsync(path, Json("""{"documentation":"/about"}"""));
        await Assert.That(created.StatusCode).IsEqualTo(HttpStatusCode.Created);
    }

    [Test]
    public async Task CoreEntityLookupKeepsExactCaseForGroupResourceAndVersion()
    {
        await using var host = await TestHost.StartAsync();
        const string version = "/teams/Group/notes/Note/versions/Revision";
        using var created = await host.Client.PutAsync(version, Json("""{"name":"retained"}"""));
        created.EnsureSuccessStatusCode();

        using var selected = await host.Client.GetAsync("/teams/%47roup/notes/%4Eote/versions/%52evision");
        await Assert.That(selected.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var metadata = RegistryJson.Parse(await selected.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(metadata.GetProperty("xid").GetString()).IsEqualTo(version);
        await Assert.That(metadata.GetProperty("versionid").GetString()).IsEqualTo("Revision");
        foreach (var (path, property, expected) in new[]
        {
            ("/", "registryid", "http-test"),
            ("/teams/Group", "teamid", "Group"),
            ("/teams/Group/notes/Note", "noteid", "Note")
        })
        {
            using var response = await host.Client.GetAsync(path);
            response.EnsureSuccessStatusCode();
            var entity = RegistryJson.Parse(await response.Content.ReadAsByteArrayAsync()).RootElement;
            await Assert.That(entity.GetProperty(property).GetString()).IsEqualTo(expected);
        }

        using var rejected = await host.Client.PutAsync(version, Json("""{"versionid":"Other","name":"not written"}"""));
        await Assert.That(rejected.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        var error = RegistryJson.Parse(await rejected.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(error.GetProperty("code").GetString()).IsEqualTo("mismatched_id");
        using var retained = await host.Client.GetAsync(version);
        retained.EnsureSuccessStatusCode();
        await Assert.That(RegistryJson.Parse(await retained.Content.ReadAsByteArrayAsync()).RootElement
            .GetProperty("name").GetString()).IsEqualTo("retained");

        foreach (var differentCase in new[]
        {
            "/teams/group/notes/Note/versions/Revision",
            "/teams/Group/notes/note/versions/Revision",
            "/teams/Group/notes/Note/versions/revision"
        })
        {
            using var missing = await host.Client.GetAsync(differentCase);
            await Assert.That(missing.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
            var problem = RegistryJson.Parse(await missing.Content.ReadAsByteArrayAsync()).RootElement;
            await Assert.That(problem.GetProperty("code").GetString()).IsEqualTo("not_found");
        }
    }

    [Test]
    public async Task ExactHttpWsdl20AcquisitionSelectsInheritedNativeOperationAfterDisposal()
    {
        const string first = """
            <description xmlns="http://www.w3.org/ns/wsdl" xmlns:t="urn:api" targetNamespace="urn:api">
              <include location="base.wsdl"/>
              <interface name="Port" extends="t:Base"/>
            </description>
            """;
        const string dependency = """
            <description xmlns="http://www.w3.org/ns/wsdl" xmlns:t="urn:api" xmlns:p="urn:payload" targetNamespace="urn:api">
              <types xmlns:xs="http://www.w3.org/2001/XMLSchema">
                <xs:import namespace="urn:payload" schemaLocation="payload.xsd#element(missing)element(schema)"/>
              </types>
              <interface name="Base" styleDefault="urn:style">
                <fault name="Failure" element="p:Failure"/>
                <operation name="Read" pattern="http://www.w3.org/ns/wsdl/out-in">
                  <output element="#any"/><input element="p:Payload"/><infault ref="t:Failure"/>
                </operation>
              </interface>
            </description>
            """;
        const string schema = """
            <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema" xmlns:p="urn:payload" id="schema" targetNamespace="urn:payload">
              <xs:redefine schemaLocation="age-base.xsd"><xs:complexType name="AgeBase">
                <xs:complexContent><xs:extension base="p:AgeBase"><xs:attribute name="source" type="xs:string"/></xs:extension></xs:complexContent>
              </xs:complexType></xs:redefine>
              <xs:attributeGroup name="AgeAttributes"><xs:attribute name="unit" type="xs:string"/></xs:attributeGroup>
              <xs:group name="AgeFields"><xs:choice>
                <xs:element name="Number"><xs:simpleType><xs:union memberTypes="xs:int xs:boolean"/></xs:simpleType></xs:element>
                <xs:element name="Unknown" type="xs:boolean"/>
              </xs:choice></xs:group>
              <xs:element name="Payload"><xs:complexType><xs:all>
                <xs:element name="Name"><xs:simpleType><xs:restriction base="xs:string">
                  <xs:pattern value="\i\c*"/>
                </xs:restriction></xs:simpleType></xs:element>
                <xs:element name="Age" minOccurs="0"><xs:complexType><xs:complexContent><xs:extension base="p:AgeBase">
                  <xs:group ref="p:AgeFields"/><xs:attributeGroup ref="p:AgeAttributes"/>
                </xs:extension></xs:complexContent></xs:complexType></xs:element>
              </xs:all></xs:complexType>
                <xs:unique name="Names"><xs:selector xpath="p:Name"/><xs:field xpath="."/></xs:unique>
              </xs:element>
              <xs:element name="Failure" type="xs:string"/>
            </xs:schema>
            """;
        var second = first.Replace("name=\"Port\"", "name=\"NewPort\"", StringComparison.Ordinal);
        const string version = "/apigroups/g/apis/a/versions/1";
        await using var host = await TestHost.StartAsync(model: BuiltInRegistryModels.Compile(RegistryModelKind.Api),
            useBoundPublicRoot: true);
        foreach (var entry in new[] { (Path: version, Bytes: first), (Path: "/apigroups/g/apis/a/versions/2", Bytes: second) })
        {
            using var request = new HttpRequestMessage(HttpMethod.Put, entry.Path)
            {
                Content = new StringContent(entry.Bytes, Encoding.UTF8, "application/xml")
            };
            request.Headers.TryAddWithoutValidation("xRegistry-format", "WSDL/2.0");
            using var response = await host.Client.SendAsync(request);
            await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Created)
                .Because(await response.Content.ReadAsStringAsync());
        }
        using var source = await HttpFederationReadSource.OpenAsync(host.Client.BaseAddress!,
            new() { AllowLoopbackHttp = true });
        var acquired = await ApiRegistryDocumentAcquirer.AcquireAsync(source, version);
        source.Dispose();
        await host.DisposeAsync();
        using var stream = acquired.Document.OpenRead();
        using var memory = new MemoryStream();
        await stream.CopyToAsync(memory);
        await Assert.That(Encoding.UTF8.GetString(memory.ToArray())).IsEqualTo(first);
        var dependencyUri = new Uri(new Uri(acquired.Document.Origin!), "base.wsdl");
        var schemaUri = new Uri(dependencyUri, "payload.xsd");
        var ageBaseUri = new Uri(schemaUri, "age-base.xsd");
        var calls = new List<string>();
        ValueTask<ReadOnlyMemory<byte>?> ResolveDependency(string uri, CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            calls.Add(uri);
            return ValueTask.FromResult<ReadOnlyMemory<byte>?>(uri == dependencyUri.AbsoluteUri ?
                Encoding.UTF8.GetBytes(dependency) : uri == schemaUri.AbsoluteUri ?
                Encoding.UTF8.GetBytes(schema) : uri == ageBaseUri.AbsoluteUri ?
                Encoding.UTF8.GetBytes("""
                    <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema" targetNamespace="urn:payload">
                      <xs:complexType name="AgeBase"/>
                    </xs:schema>
                    """) : (ReadOnlyMemory<byte>?)null);
        }
        var unresolved = await ApiOperationDocumentResolver.ResolveAsync(acquired.Format, acquired.Document.ContentType!,
            memory.ToArray(), ApiOperationReference.Parse(version +
                "#interfaces/%7Burn:api%7DPort/operations/%7Burn:api%7DRead"), new Uri(acquired.Document.Origin!));
        await Assert.That(unresolved.Status).IsEqualTo(ApiOperationResolutionStatus.Indeterminate);
        await Assert.That(calls.Count).IsEqualTo(0);
        var selected = await ApiOperationDocumentResolver.ResolveAsync(acquired.Format, acquired.Document.ContentType!,
            memory.ToArray(), ApiOperationReference.Parse(version +
                "#interfaces/%7Burn:api%7DPort/operations/%7Burn:api%7DRead"), new Uri(acquired.Document.Origin!), ResolveDependency);
        await Assert.That(selected.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(calls.SequenceEqual([dependencyUri.AbsoluteUri, schemaUri.AbsoluteUri, ageBaseUri.AbsoluteUri])).IsTrue();
        await Assert.That(selected.DocumentUri).IsEqualTo(dependencyUri);
        await Assert.That(selected.Wsdl20Operation!.OperationName).IsEqualTo("{urn:api}Read");
        await Assert.That(selected.Wsdl20Operation.DeclaringInterfaceName).IsEqualTo("{urn:api}Base");
        await Assert.That(selected.Wsdl20Operation.MessageExchangePattern).IsEqualTo("http://www.w3.org/ns/wsdl/out-in");
        await Assert.That(selected.Wsdl20Operation.Styles.SequenceEqual(["urn:style"])).IsTrue();
        await Assert.That(selected.Wsdl20Operation.Faults.Count).IsEqualTo(1);
        var fault = selected.Wsdl20Operation.Faults[0];
        await Assert.That(fault.DeclaringInterfaceName).IsEqualTo("{urn:api}Base");
        await Assert.That(fault.FaultName).IsEqualTo("{urn:api}Failure");
        await Assert.That(fault.ContentModel).IsEqualTo("{urn:payload}Failure");
        await Assert.That(fault.Direction).IsEqualTo("in");
        await Assert.That(fault.MessageLabel).IsEqualTo("In");
        await Assert.That(fault.FaultXml.Contains("name=\"Failure\"", StringComparison.Ordinal)).IsTrue();
        await Assert.That(fault.SchemaElement!.ElementName).IsEqualTo("{urn:payload}Failure");
        await Assert.That(fault.SchemaElement.DocumentUri).IsEqualTo(schemaUri);
        await Assert.That(fault.SchemaElement.SchemaDocumentUris[0]).IsEqualTo(schemaUri);
        await Assert.That(fault.SchemaElement.SchemaDocuments[0].Contains("name=\"Payload\"", StringComparison.Ordinal)).IsTrue();
        await Assert.That(selected.Wsdl20Operation.SchemaElements.Count).IsEqualTo(2);
        var payload = selected.Wsdl20Operation.SchemaElements.Single(element => element.ElementName == "{urn:payload}Payload");
        await Assert.That(payload.ElementXml.Contains("<xs:all>", StringComparison.Ordinal)).IsTrue();
        await Assert.That(payload.SchemaDocuments[0].Contains("memberTypes=\"xs:int xs:boolean\"", StringComparison.Ordinal)).IsTrue();
        await Assert.That(payload.SchemaDocuments[0].Contains("<xs:choice>", StringComparison.Ordinal)).IsTrue();
        await Assert.That(payload.ElementXml.Contains("base=\"p:AgeBase\"", StringComparison.Ordinal)).IsTrue();
        await Assert.That(payload.SchemaDocuments.Count).IsEqualTo(2);
        await Assert.That(payload.SchemaDocuments[0].Contains("<xs:redefine", StringComparison.Ordinal)).IsTrue();
        await Assert.That(payload.SchemaDocuments[1].Contains("name=\"AgeBase\"", StringComparison.Ordinal)).IsTrue();
        await Assert.That(payload.SchemaDocumentUris[1]).IsEqualTo(ageBaseUri);
        await Assert.That(payload.ElementXml.Contains("ref=\"p:AgeFields\"", StringComparison.Ordinal)).IsTrue();
        await Assert.That(payload.ElementXml.Contains("ref=\"p:AgeAttributes\"", StringComparison.Ordinal)).IsTrue();
        await Assert.That(payload.ElementXml.Contains("name=\"Names\"", StringComparison.Ordinal)).IsTrue();
        await Assert.That(payload.ElementXml.Contains("xpath=\"p:Name\"", StringComparison.Ordinal)).IsTrue();
        await Assert.That(payload.ElementXml.Contains("value=\"\\i\\c*\"", StringComparison.Ordinal)).IsTrue();
        var missing = await ApiOperationDocumentResolver.ResolveAsync(acquired.Format, acquired.Document.ContentType!,
            memory.ToArray(), ApiOperationReference.Parse(version +
                "#interfaces/%7Burn:api%7DNewPort/operations/%7Burn:api%7DRead"),
            new Uri(acquired.Document.Origin!), ResolveDependency);
        await Assert.That(missing.Status).IsEqualTo(ApiOperationResolutionStatus.NotFound);
    }

    [Test]
    public async Task ExactHttpWsdlAcquisitionPreservesNativeOperationSelectionAfterDefaultChangeAndDisposal()
    {
        const string first = """
            <definitions xmlns="http://schemas.xmlsoap.org/wsdl/" xmlns:m="urn:messages" targetNamespace="urn:users">
              <import namespace="urn:messages" location="messages.wsdl"/><portType name="Port">
                <operation name="Read"><input message="m:Message"/><output message="m:Message"/></operation>
              </portType>
            </definitions>
            """;
        var second = first.Replace("name=\"Read\"", "name=\"ReadNew\"", StringComparison.Ordinal);
        const string version = "/apigroups/g/apis/a/versions/1";
        await using var host = await TestHost.StartAsync(model: BuiltInRegistryModels.Compile(RegistryModelKind.Api),
            useBoundPublicRoot: true);
        foreach (var item in new[] { (Path: version, Bytes: first), (Path: "/apigroups/g/apis/a/versions/2", Bytes: second) })
        {
            using var request = new HttpRequestMessage(HttpMethod.Put, item.Path)
            {
                Content = new StringContent(item.Bytes, Encoding.UTF8, "application/xml")
            };
            request.Headers.TryAddWithoutValidation("xRegistry-format", "WSDL/1.1");
            using var response = await host.Client.SendAsync(request);
            await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Created)
                .Because(await response.Content.ReadAsStringAsync());
        }
        using var source = await HttpFederationReadSource.OpenAsync(host.Client.BaseAddress!,
            new() { AllowLoopbackHttp = true });
        var acquired = await ApiRegistryDocumentAcquirer.AcquireAsync(source, version);
        source.Dispose();
        await host.DisposeAsync();
        using var stream = acquired.Document.OpenRead();
        using var memory = new MemoryStream();
        await stream.CopyToAsync(memory);
        await Assert.That(Encoding.UTF8.GetString(memory.ToArray())).IsEqualTo(first);
        var calls = new List<string>();
        var dependencyUri = new Uri(new Uri(acquired.Document.Origin!), "messages.wsdl").AbsoluteUri;
        ValueTask<ReadOnlyMemory<byte>?> ResolveImport(string uri, CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            calls.Add(uri);
            return ValueTask.FromResult<ReadOnlyMemory<byte>?>(uri == dependencyUri ? Encoding.UTF8.GetBytes("""
                <definitions xmlns="http://schemas.xmlsoap.org/wsdl/" targetNamespace="urn:messages">
                  <message name="Message"/>
                </definitions>
                """) : (ReadOnlyMemory<byte>?)null);
        }
        var reference = ApiOperationReference.Parse(version + "#interfaces/%7Burn:users%7DPort/operations/Read");
        var unresolved = await ApiOperationDocumentResolver.ResolveAsync(acquired.Format, acquired.Document.ContentType!,
            memory.ToArray(), reference, new Uri(acquired.Document.Origin!));
        await Assert.That(unresolved.Status).IsEqualTo(ApiOperationResolutionStatus.Indeterminate);
        await Assert.That(calls.Count).IsEqualTo(0);
        var result = await ApiOperationDocumentResolver.ResolveAsync(acquired.Format, acquired.Document.ContentType!,
            memory.ToArray(), reference, new Uri(acquired.Document.Origin!), ResolveImport);
        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(result.WsdlOperation!.InterfaceName).IsEqualTo("{urn:users}Port");
        await Assert.That(result.WsdlOperation.OperationName).IsEqualTo("Read");
        await Assert.That(result.WsdlOperation.MessageExchangePattern).IsEqualTo(WsdlMessageExchangePattern.RequestResponse);
        await Assert.That(result.WsdlOperation.InputName).IsEqualTo("ReadRequest");
        await Assert.That(result.WsdlOperation.OutputName).IsEqualTo("ReadResponse");
        await Assert.That(result.WsdlOperation.InputMessage).IsEqualTo("{urn:messages}Message");
        await Assert.That(result.WsdlOperation.OutputMessage).IsEqualTo("{urn:messages}Message");
        await Assert.That(calls.Count).IsEqualTo(1);
        await Assert.That(calls[0]).IsEqualTo(dependencyUri);
        await Assert.That(result.DocumentUri!.AbsoluteUri).IsEqualTo(acquired.Document.Origin);
        var missing = await ApiOperationDocumentResolver.ResolveAsync(acquired.Format, acquired.Document.ContentType!,
            memory.ToArray(), ApiOperationReference.Parse(version +
                "#interfaces/%7Burn:users%7DPort/operations/ReadNew"), new Uri(acquired.Document.Origin!), ResolveImport);
        await Assert.That(missing.Status).IsEqualTo(ApiOperationResolutionStatus.NotFound);
    }

    [Test]
    public async Task HttpExternalApiAcquisitionRetainsTheAuthorizedEffectiveUrlForRelativeDependencies()
    {
        const string entry = """
            {"openapi":"3.1.1","info":{"title":"External","version":"1"},
             "paths":{"/value":{"$ref":"operations.json#/Read"}}}
            """;
        var initialRequests = 0;
        var finalRequests = 0;
        await using var destination = await TestHost.StartAsync(configureEndpoints: app =>
            app.MapGet("/relocated/api.json", (HttpContext context) =>
            {
                Interlocked.Increment(ref finalRequests);
                return context.Request.Headers.ContainsKey("Authorization") ||
                    context.Request.Headers.ContainsKey("Cookie")
                    ? Results.StatusCode(StatusCodes.Status403Forbidden)
                    : Results.Text(entry, "application/json");
            }));
        var effectiveUri = new Uri(destination.Client.BaseAddress!, "/relocated/api.json");
        var redirect = effectiveUri;
        await using var host = await TestHost.StartAsync(model: BuiltInRegistryModels.Compile(RegistryModelKind.Api),
            useBoundPublicRoot: true, documentReferencePolicy: new ExternalApiReferencePolicy(), configureEndpoints: app =>
            {
                app.MapGet("/api-entry", (HttpContext context) =>
                {
                    Interlocked.Increment(ref initialRequests);
                    return context.Request.Headers.Authorization.ToString() == "Fixture entry-only"
                        ? Results.Redirect(redirect.AbsoluteUri)
                        : Results.StatusCode(StatusCodes.Status401Unauthorized);
                });
            });
        var initialUri = new Uri(host.Client.BaseAddress!, "/api-entry");
        using var transport = new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = false, UseProxy = false, UseCookies = false
        }) { MaxResponseContentBufferSize = 4096 };
        const string version = "/apigroups/g/apis/a/versions/1";
        using (var request = new HttpRequestMessage(HttpMethod.Put, version + "$details")
        {
            Content = new StringContent(new JsonObject
            {
                ["format"] = "OpenAPI/3.1",
                ["apiurl"] = initialUri.AbsoluteUri,
                ["contenttype"] = "application/json"
            }.ToJsonString(), Encoding.UTF8, "application/json")
        })
        using (var response = await host.Client.SendAsync(request))
        {
            await Assert.That(response.IsSuccessStatusCode).IsTrue()
                .Because(await response.Content.ReadAsStringAsync());
        }
        var budget = new FederationReadBudget();
        using var source = await HttpFederationReadSource.OpenAsync(host.Client.BaseAddress!,
            new() { AllowLoopbackHttp = true }, new() { Limits = budget.Limits }, budget);
        var unfetched = await Assert.That(async () =>
            await ApiRegistryDocumentAcquirer.AcquireAsync(source, version, budget))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected unfetched descriptor.");
        await Assert.That(unfetched.Code).IsEqualTo(FederationErrorCode.Unavailable);
        await Assert.That(initialRequests).IsZero();
        foreach (var denied in new[] { new Uri("file:///unavailable.json"), new Uri("http://10.0.0.1/api"),
            new Uri(effectiveUri, "/unapproved"), initialUri })
        {
            redirect = denied;
            var failure = await Assert.That(async () =>
                await ApiRegistryDocumentAcquirer.AcquireAsync(source, version, budget, Resolve))
                .Throws<FederationException>();
            await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.PolicyDenied);
        }
        await Assert.That(initialRequests).IsEqualTo(4);
        await Assert.That(finalRequests).IsZero();
        redirect = effectiveUri;
        var acquired = await ApiRegistryDocumentAcquirer.AcquireDefaultAsync(source, "/apigroups/g/apis/a", budget,
            resolveExternal: Resolve);
        await Assert.That(initialRequests).IsEqualTo(5);
        await Assert.That(finalRequests).IsEqualTo(1);
        await Assert.That(acquired.VersionXid).IsEqualTo(version);
        await Assert.That(acquired.Document.Origin).IsEqualTo(effectiveUri.AbsoluteUri);
        await Assert.That(acquired.Document.Base).IsEqualTo(effectiveUri.AbsoluteUri);
        source.Dispose();
        await host.DisposeAsync();
        using var stream = acquired.Document.OpenRead();
        using var memory = new MemoryStream();
        await stream.CopyToAsync(memory);
        var calls = new List<string>();
        var selected = await ApiOperationDocumentResolver.ResolveAsync(acquired.Format, acquired.Document.ContentType!,
            memory.ToArray(), ApiOperationReference.Parse(version + "#operations/Read"), new Uri(acquired.Document.Base!),
            (uri, _) =>
            {
                calls.Add(uri);
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(
                    Encoding.UTF8.GetBytes("""{"Read":{"get":{"operationId":"Read"}}}"""));
            });
        await Assert.That(selected.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(calls.Count).IsEqualTo(1);
        await Assert.That(calls[0]).IsEqualTo(new Uri(effectiveUri, "operations.json").AbsoluteUri);
        await Assert.That(selected.DocumentUri!.AbsoluteUri).IsEqualTo(calls[0]);

        async ValueTask<FederationDocument?> Resolve(Uri uri, CancellationToken token)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(10));
            if (uri.AbsoluteUri != initialUri.AbsoluteUri) { throw new UnauthorizedAccessException(); }
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.Authorization = new AuthenticationHeaderValue("Fixture", "entry-only");
            using var first = await transport.SendAsync(request, deadline.Token);
            if (first.StatusCode != HttpStatusCode.Found || first.Headers.Location is not { } location ||
                new Uri(uri, location).AbsoluteUri != effectiveUri.AbsoluteUri)
            {
                throw new UnauthorizedAccessException();
            }
            using var last = await transport.GetAsync(effectiveUri, deadline.Token);
            last.EnsureSuccessStatusCode();
            return new FederationDocument(await last.Content.ReadAsByteArrayAsync(deadline.Token),
                last.Content.Headers.ContentType!.MediaType, documentOrigin: effectiveUri.AbsoluteUri);
        }
    }

    [Test]
    [Arguments("text/plain", "null", "filebase64", "bnVsbA==")]
    [Arguments("application/json", "null", "filebase64", "bnVsbA==")]
    [Arguments("text/plain", "", "filebase64", "")]
    [Arguments("text/plain", "null ", "file", "null ")]
    public async Task HttpInlineDistinguishesLiteralNullBytesFromEmptyAndOrdinaryText(
        string mediaType, string document, string field, string expected)
    {
        await using var host = await TestHost.StartAsync();
        const string path = "/teams/g/files/f/versions/v1";
        using var created = await host.Client.PutAsync(path, new StringContent(document, Encoding.UTF8, mediaType));
        await Assert.That(created.StatusCode).IsEqualTo(HttpStatusCode.Created);
        using var details = await host.Client.GetAsync(path + "$details?inline=file");
        await Assert.That(details.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var metadata = RegistryJson.Parse(await details.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(metadata.GetProperty(field).GetString()).IsEqualTo(expected);
        await Assert.That(metadata.TryGetProperty(field == "file" ? "filebase64" : "file", out _)).IsFalse();
        await Assert.That(await host.Client.GetStringAsync(path)).IsEqualTo(document);
    }

    [Test]
    public async Task ProducerDocumentLocatorServesExactBytesIndependentlyOfTheRegistry()
    {
        byte[] expected = [0, 13, 10, 255, 128, 1];
        var reads = 0;
        await using var producer = await TestHost.StartAsync(configureEndpoints: app =>
            app.MapGet("/api-entry", () =>
            {
                Interlocked.Increment(ref reads);
                return Results.Bytes([0, 13, 10, 255, 128, 1], "application/octet-stream");
            }));
        var locator = new Uri(producer.Client.BaseAddress!, "/api-entry");
        await using var registry = await TestHost.StartAsync(documentReferencePolicy: new ExternalApiReferencePolicy(locator));
        await Assert.That(registry.Client.BaseAddress!.Port).IsNotEqualTo(locator.Port);
        using var client = new XRegistryHttpClient(registry.Client.BaseAddress, new() { AllowLoopbackHttp = true });
        const string version = "teams/g/files/f/versions/v1";
        using var created = await client.SendAsync(HttpMethod.Put, version + "$details",
            Encoding.UTF8.GetBytes($$"""{"fileurl":"{{locator.AbsoluteUri}}"}"""), "application/json");
        await Assert.That(created.StatusCode).IsEqualTo(HttpStatusCode.Created);
        using var response = await client.SendAsync(HttpMethod.Get, version);
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.SeeOther);
        await Assert.That(response.Headers.Location).IsEqualTo(locator);
        await Assert.That(Volatile.Read(ref reads)).IsZero();
        await registry.DisposeAsync();

        using var consumer = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false });
        using var document = await consumer.GetAsync(locator);
        await Assert.That(document.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That((await document.Content.ReadAsByteArrayAsync()).SequenceEqual(expected)).IsTrue();
        await Assert.That(Volatile.Read(ref reads)).IsEqualTo(1);
    }

    [Test]
    public async Task HttpClientReadsChangingDocumentFormsForTheSameVersion()
    {
        var externalReads = 0;
        const string externalBytes = """{"external":true}""";
        await using var host = await TestHost.StartAsync(documentReferencePolicy: new ExternalApiReferencePolicy(),
            configureEndpoints: app => app.MapGet("/api-entry", () =>
            {
                Interlocked.Increment(ref externalReads);
                return Results.Text(externalBytes, "application/json");
            }));
        using var client = new XRegistryHttpClient(host.Client.BaseAddress!, new() { AllowLoopbackHttp = true });
        const string documentPath = "teams/g/files/f/versions/v1";
        const string version = documentPath + "$details";
        const string typed = """{"file":{"v":1},"contenttype":"application/json"}""";
        using var created = await client.SendAsync(HttpMethod.Put, version, Encoding.UTF8.GetBytes(typed), "application/json");
        await Assert.That(created.StatusCode).IsEqualTo(HttpStatusCode.Created);

        using var expanded = await client.SendAsync(HttpMethod.Get, version, query: [new("inline", "file")]);
        using var inline = await expanded.ReadMetadataAsync();
        await Assert.That(inline.RootElement.GetProperty("file").GetProperty("v").GetInt32()).IsEqualTo(1);
        await Assert.That(inline.RootElement.TryGetProperty("filebase64", out _)).IsFalse();
        using var encoded = await client.SendAsync(HttpMethod.Get, version, query: [new("inline", "file"), new("binary", null)]);
        using var binary = await encoded.ReadMetadataAsync();
        await Assert.That(binary.RootElement.GetProperty("filebase64").GetString()).IsEqualTo("eyJ2IjoxfQ==");
        await Assert.That(binary.RootElement.GetProperty("filebase64").GetBytesFromBase64()
            .SequenceEqual("""{"v":1}"""u8.ToArray())).IsTrue();
        await Assert.That(binary.RootElement.TryGetProperty("file", out _)).IsFalse();

        var uri = new Uri(host.Client.BaseAddress!, "/api-entry").AbsoluteUri;
        using var updated = await client.SendAsync(HttpMethod.Patch, version,
            Encoding.UTF8.GetBytes($$"""{"fileurl":"{{uri}}"}"""), "application/json");
        await Assert.That(updated.StatusCode).IsEqualTo(HttpStatusCode.OK);
        using var referenced = await client.SendAsync(HttpMethod.Get, version, query: [new("inline", "file")]);
        using var external = await referenced.ReadMetadataAsync();
        await Assert.That(external.RootElement.GetProperty("fileurl").GetString()).IsEqualTo(uri);
        await Assert.That(external.RootElement.TryGetProperty("file", out _)).IsFalse();
        await Assert.That(external.RootElement.TryGetProperty("filebase64", out _)).IsFalse();
        using var redirect = await client.SendAsync(HttpMethod.Get, documentPath);
        await Assert.That(redirect.StatusCode).IsEqualTo(HttpStatusCode.SeeOther);
        await Assert.That(redirect.Headers.Location?.AbsoluteUri).IsEqualTo(uri);
        await Assert.That(Volatile.Read(ref externalReads)).IsEqualTo(0);
        using var retrieved = await host.Client.GetAsync(redirect.Headers.Location!);
        await Assert.That(retrieved.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(await retrieved.Content.ReadAsStringAsync()).IsEqualTo(externalBytes);
        await Assert.That(Volatile.Read(ref externalReads)).IsEqualTo(1);

        using var replaced = await client.SendAsync(HttpMethod.Patch, version,
            """{"filebase64":"AP8=","contenttype":"application/octet-stream"}"""u8.ToArray(), "application/json");
        await Assert.That(replaced.StatusCode).IsEqualTo(HttpStatusCode.OK);
        using var localResponse = await client.SendAsync(HttpMethod.Get, version, query: [new("inline", "file")]);
        using var local = await localResponse.ReadMetadataAsync();
        await Assert.That(local.RootElement.GetProperty("filebase64").GetString()).IsEqualTo("AP8=");
        await Assert.That(local.RootElement.GetProperty("filebase64").GetBytesFromBase64()
            .SequenceEqual(new byte[] { 0, 255 })).IsTrue();
        await Assert.That(local.RootElement.TryGetProperty("fileurl", out _)).IsFalse();
    }

    private sealed class ExternalApiReferencePolicy(Uri? approved = null) : IRegistryDocumentReferencePolicy
    {
        public ValueTask AuthorizeAsync(ClaimsPrincipal caller, Uri reference,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!reference.IsLoopback || reference.Scheme != "http" || reference.AbsolutePath != "/api-entry" ||
                approved is not null && reference.AbsoluteUri != approved.AbsoluteUri)
            {
                throw new UnauthorizedAccessException("Only the loopback API entry is authorized.");
            }
            return ValueTask.CompletedTask;
        }
    }

    [Test]
    public async Task RelocatedApiUsesItsNewBaseAndPinnedImportDespiteDefaultChanges()
    {
        await using var host = await TestHost.StartAsync(model: BuiltInRegistryModels.Compile(RegistryModelKind.Api),
            useBoundPublicRoot: true);
        var root = host.Client.BaseAddress!;
        using var source = await HttpFederationReadSource.OpenAsync(root, new() { AllowLoopbackHttp = true });
        foreach (var group in new[] { "original", "relocated" })
        {
            var prefix = $"/apigroups/{group}/apis/";
            var dependency = prefix + "operations";
            var entry = prefix + "entry/versions/1";
            var pinned = dependency + "/versions/1";
            var relative = new Uri(root, entry).MakeRelativeUri(new Uri(root, pinned)).OriginalString;
            await Publish(pinned, Operation("Read"));
            await Publish(entry, Entry(relative));
            var original = await ApiRegistryDocumentAcquirer.AcquireAsync(source, entry);
            await Resolve(original, pinned, ApiOperationResolutionStatus.Selected);
            await Publish(dependency + "/versions/2", Operation("Changed"));
            var current = await ApiRegistryDocumentAcquirer.AcquireDefaultAsync(source, dependency);
            await Assert.That(current.VersionXid).IsEqualTo(dependency + "/versions/2");
            var reacquired = await ApiRegistryDocumentAcquirer.AcquireAsync(source, entry);
            await Assert.That(reacquired.ContentDigest).IsEqualTo(original.ContentDigest);
            await Resolve(reacquired, pinned, ApiOperationResolutionStatus.Selected);
            var floating = prefix + "floating/versions/1";
            await Publish(floating, Entry("../../operations"));
            await Resolve(await ApiRegistryDocumentAcquirer.AcquireAsync(source, floating), dependency,
                ApiOperationResolutionStatus.NotFound);
        }

        static string Entry(string path) => """
            {"openapi":"3.1.1","info":{"title":"Entry","version":"1"},
             "paths":{"/telemetry":{"$ref":"DEPENDENCY#/paths/~1telemetry"}}}
            """.Replace("DEPENDENCY", path, StringComparison.Ordinal);
        static string Operation(string name) => """
            {"openapi":"3.1.1","info":{"title":"Operations","version":"1"},
             "paths":{"/telemetry":{"get":{"operationId":"METHOD","responses":{"200":{"description":"OK"}}}}}}
            """.Replace("METHOD", name, StringComparison.Ordinal);
        async Task Publish(string path, string bytes)
        {
            using var request = new HttpRequestMessage(HttpMethod.Put, path) { Content = Json(bytes) };
            request.Headers.Add("xRegistry-format", "OpenAPI/3.1");
            using var response = await host.Client.SendAsync(request);
            await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Created);
        }
        async Task Resolve(ApiAcquiredDocument api, string dependency, ApiOperationResolutionStatus expected)
        {
            var origin = new Uri(api.Document.Origin!);
            await Assert.That(origin).IsEqualTo(new Uri(root, api.VersionXid));
            using var input = api.Document.OpenRead();
            using var bytes = new MemoryStream();
            await input.CopyToAsync(bytes);
            var authorized = new Uri(root, dependency);
            var selected = await ApiOperationDocumentResolver.ResolveAsync(api.Format, api.Document.ContentType!,
                bytes.ToArray(), ApiOperationReference.Parse(api.VersionXid + "#operations/Read"), origin,
                async (uri, token) =>
                {
                    if (uri != authorized.AbsoluteUri) { throw new UnauthorizedAccessException(); }
                    return await host.Client.GetByteArrayAsync(authorized, token);
                });
            await Assert.That(selected.Status).IsEqualTo(expected);
            if (expected == ApiOperationResolutionStatus.Selected)
            {
                await Assert.That(selected.DocumentUri).IsEqualTo(authorized);
                await Assert.That(selected.Operation.GetProperty("operationId").GetString()).IsEqualTo("Read");
            }
        }
    }

    [Test]
    public async Task ExactHttpApiAcquisitionFeedsOperationSelectionWithoutFollowingTheChangedDefault()
    {
        const string first = """
            {"openapi":"3.1.1","info":{"title":"Telemetry","version":"1"},
             "paths":{"/telemetry":{"$ref":"operations.json#/Read"}}}
            """;
        const string dependency = """
            {"Read":{"get":{"operationId":"Read","responses":{"200":{"description":"OK"}}}}}
            """;
        const string second = """
            {"openapi":"3.1.1","info":{"title":"Telemetry","version":"2"},
             "paths":{"/telemetry":{"get":{"operationId":"ReadNew","responses":{"200":{"description":"OK"}}}}}}
            """;
        const string version = "/apigroups/g/apis/a/versions/1";
        await using var host = await TestHost.StartAsync(model: BuiltInRegistryModels.Compile(RegistryModelKind.Api),
            useBoundPublicRoot: true);
        foreach (var item in new[] { (Path: version, Bytes: first), (Path: "/apigroups/g/apis/a/versions/2", Bytes: second) })
        {
            using var request = new HttpRequestMessage(HttpMethod.Put, item.Path)
            {
                Content = new StringContent(item.Bytes, Encoding.UTF8, "application/json")
            };
            request.Headers.TryAddWithoutValidation("xRegistry-format", "OpenAPI/3.1");
            using var response = await host.Client.SendAsync(request);
            await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Created)
                .Because(await response.Content.ReadAsStringAsync());
        }
        var budget = new FederationReadBudget();
        using var source = await HttpFederationReadSource.OpenAsync(host.Client.BaseAddress!,
            new() { AllowLoopbackHttp = true }, new() { Limits = budget.Limits }, budget);
        var acquired = await ApiRegistryDocumentAcquirer.AcquireAsync(source, version, budget);
        await Assert.That(acquired.VersionXid).IsEqualTo(version);
        await Assert.That(acquired.Format).IsEqualTo("OpenAPI/3.1");
        await Assert.That(acquired.Context.Source).IsEqualTo(source.Context.Source);
        await Assert.That(acquired.Document.Origin).IsEqualTo(new Uri(host.Client.BaseAddress!, version).AbsoluteUri);
        await Assert.That(source.Observations.Any(o => o.RequestUri.AbsolutePath.EndsWith("/versions/2", StringComparison.Ordinal)))
            .IsFalse();
        var currentDefault = await ApiRegistryDocumentAcquirer.AcquireDefaultAsync(source, "/apigroups/g/apis/a", budget);
        await Assert.That(currentDefault.VersionXid).IsEqualTo("/apigroups/g/apis/a/versions/2");
        using (var defaultStream = currentDefault.Document.OpenRead())
        using (var reader = new StreamReader(defaultStream, Encoding.UTF8))
        {
            await Assert.That(await reader.ReadToEndAsync()).IsEqualTo(second);
        }
        using (var change = new HttpRequestMessage(HttpMethod.Put, "/apigroups/g/apis/a/meta")
        {
            Content = new StringContent("""{"defaultversionid":"1","defaultversionsticky":true}""",
                Encoding.UTF8, "application/json")
        })
        using (var response = await host.Client.SendAsync(change))
        {
            await Assert.That(response.IsSuccessStatusCode).IsTrue()
                .Because(await response.Content.ReadAsStringAsync());
        }
        var stickyDefault = await ApiRegistryDocumentAcquirer.AcquireDefaultAsync(source, "/apigroups/g/apis/a", budget);
        await Assert.That(stickyDefault.VersionXid).IsEqualTo(version);
        await Assert.That(stickyDefault.ContentDigest).IsEqualTo(acquired.ContentDigest);
        using (var aliasRequest = new HttpRequestMessage(HttpMethod.Put, "/apigroups/g/apis/alias$details")
        {
            Content = new StringContent("""{"meta":{"xref":"/apigroups/g/apis/a"}}""",
                Encoding.UTF8, "application/json")
        })
        using (var response = await host.Client.SendAsync(aliasRequest))
        {
            await Assert.That(response.IsSuccessStatusCode).IsTrue()
                .Because(await response.Content.ReadAsStringAsync());
        }
        var aliasDefault = await ApiRegistryDocumentAcquirer.AcquireDefaultAsync(source, "/apigroups/g/apis/alias", budget);
        await Assert.That(aliasDefault.VersionXid).IsEqualTo(version);
        await Assert.That(aliasDefault.Document.Origin).IsEqualTo(acquired.Document.Origin);
        await Assert.That(aliasDefault.ContentDigest).IsEqualTo(acquired.ContentDigest);
        var reference = ApiOperationReference.Parse(version + "#operations/Read");
        source.Dispose();
        await host.DisposeAsync();
        using var stream = acquired.Document.OpenRead();
        using var memory = new MemoryStream();
        await stream.CopyToAsync(memory);
        var bytes = memory.ToArray();
        await Assert.That(Encoding.UTF8.GetString(bytes)).IsEqualTo(first);
        await Assert.That(acquired.ContentDigest).IsEqualTo(
            "sha256:" + Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant());
        var dependencyUri = new Uri(new Uri(acquired.Document.Origin!), "operations.json").AbsoluteUri;
        var calls = new List<string>();
        ValueTask<ReadOnlyMemory<byte>?> ResolveDependency(string uri, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            calls.Add(uri);
            return ValueTask.FromResult<ReadOnlyMemory<byte>?>(Encoding.UTF8.GetBytes(dependency));
        }
        var unavailable = await ApiOperationDocumentResolver.ResolveAsync(acquired.Format, acquired.Document.ContentType!,
            bytes, reference, new Uri(acquired.Document.Origin!));
        await Assert.That(unavailable.Status).IsEqualTo(ApiOperationResolutionStatus.Indeterminate);
        var selected = await ApiOperationDocumentResolver.ResolveAsync(acquired.Format, acquired.Document.ContentType!,
            bytes, reference, new Uri(acquired.Document.Origin!), ResolveDependency);
        await Assert.That(selected.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(selected.Operation.GetProperty("operationId").GetString()).IsEqualTo("Read");
        await Assert.That(selected.DocumentPath).IsEqualTo("$/Read/get");
        await Assert.That(selected.DocumentUri!.AbsoluteUri).IsEqualTo(dependencyUri);
        await Assert.That(calls.Count).IsEqualTo(1);
        await Assert.That(calls[0]).IsEqualTo(dependencyUri);
        var missing = await ApiOperationDocumentResolver.ResolveAsync(acquired.Format, acquired.Document.ContentType!,
            bytes, ApiOperationReference.Parse(version + "#operations/ReadNew"), new Uri(acquired.Document.Origin!),
            ResolveDependency);
        await Assert.That(missing.Status).IsEqualTo(ApiOperationResolutionStatus.NotFound);
        await Assert.That(missing.Diagnostic!.Code).IsEqualTo("selection.not_found");
    }

    [Test]
    [Arguments("JsonSchema/draft/2020-12")]
    [Arguments("JsonStructure/draft-04")]
    [Arguments("XSD/1.0")]
    public async Task HttpSchemaPointerAndXPathSelectionsRetainTheExactVersionAcrossDefaultChanges(string format)
    {
        var xml = format == "XSD/1.0";
        var structure = format == "JsonStructure/draft-04";
        var schema = xml
            ? """
              <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema" targetNamespace="urn:telemetry">
                <xs:annotation><xs:documentation>Telemetry</xs:documentation></xs:annotation>
                <xs:simpleType name="Count"><xs:restriction base="xs:string"/></xs:simpleType>
                <xs:element name="Event" type="xs:string"/>
              </xs:schema>
              """
            : structure
                ? """
                  {"$schema":"https://json-structure.org/meta/core/v0/#","$id":"https://schemas.test/telemetry",
                   "name":"Telemetry","$root":"/definitions/Root",
                   "definitions":{"Root":{"type":"object","properties":{"value":{"type":"int64"}}},"Count":{"type":"string"}}}
                  """
                : """
                  {"$schema":"https://json-schema.org/draft/2020-12/schema","title":"Telemetry",
                   "type":"object","$defs":{"Count":{"type":"string"}}}
                  """;
        var selector = xml ? "/xs:schema/xs:simpleType[@name='Count']"
            : structure ? "/definitions/Count" : "/$defs/Count";
        var missingSelector = xml ? "/xs:schema/xs:element[@name='Missing']"
            : structure ? "/definitions/Missing" : "/$defs/Missing";
        var wrongKindSelector = xml ? "/xs:schema/xs:annotation"
            : structure ? "/definitions" : "/title";
        const string versionPath = "/schemagroups/g/schemas/s/versions/1";
        var mediaType = xml ? "application/xml" : "application/json";
        await using var host = await TestHost.StartAsync(model: BuiltInRegistryModels.Compile(RegistryModelKind.Schema),
            resourceValidator: new BuiltInRegistryResourceValidator());
        using var publish = new HttpRequestMessage(HttpMethod.Put, versionPath)
        {
            Content = new StringContent(schema, Encoding.UTF8, mediaType)
        };
        publish.Headers.TryAddWithoutValidation("xRegistry-format", format);
        using var created = await host.Client.SendAsync(publish);
        await Assert.That(created.StatusCode).IsEqualTo(HttpStatusCode.Created)
            .Because(await created.Content.ReadAsStringAsync());
        using var read = await host.Client.GetAsync(versionPath);
        await Assert.That(read.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var bytes = await read.Content.ReadAsByteArrayAsync();
        await Assert.That(Encoding.UTF8.GetString(bytes)).IsEqualTo(schema);
        var root = await SchemaObjectSelector.SelectAsync(format, bytes, versionPath);
        await Assert.That(root.Status).IsEqualTo(SchemaObjectSelectionStatus.Selected);
        await Assert.That(root.Selection!.DocumentReference).IsEqualTo(versionPath);
        if (xml)
        {
            await Assert.That(root.Selection.Kind).IsEqualTo(SchemaTypeKind.XmlSchemaElement);
            await Assert.That(root.Selection.TypeName).IsEqualTo("{urn:telemetry}Event");
        }
        else
        {
            await Assert.That(root.Selection.JsonPointer).IsEqualTo(structure ? "/definitions/Root" : "");
            await Assert.That(root.Selection.Json!.Value.GetProperty("type").GetString()).IsEqualTo("object");
        }
        var selectedUri = versionPath + "#" + selector;
        var selected = await SchemaObjectSelector.SelectAsync(format, bytes, selectedUri);
        await Assert.That(selected.Status).IsEqualTo(SchemaObjectSelectionStatus.Selected);
        await Assert.That(selected.Selection!.SchemaUri).IsEqualTo(selectedUri);
        await Assert.That(selected.Selection.DocumentReference).IsEqualTo(versionPath);
        await Assert.That(Encoding.UTF8.GetString(selected.Selection.Document.Span)).IsEqualTo(schema);
        if (xml)
        {
            await Assert.That(selected.Selection.Kind).IsEqualTo(SchemaTypeKind.XmlSchemaType);
            await Assert.That(selected.Selection.TypeName).IsEqualTo("{urn:telemetry}Count");
            await Assert.That(selected.Selection.Xml!.Attribute("name")!.Value).IsEqualTo("Count");
        }
        else
        {
            await Assert.That(selected.Selection.Kind).IsEqualTo(structure
                ? SchemaTypeKind.JsonStructure : SchemaTypeKind.JsonSchema);
            await Assert.That(selected.Selection.JsonPointer).IsEqualTo(selector);
            await Assert.That(selected.Selection.Json!.Value.GetProperty("type").GetString()).IsEqualTo("string");
        }
        var missing = await SchemaObjectSelector.SelectAsync(format, bytes, versionPath + "#" + missingSelector);
        await Assert.That(missing.Status).IsEqualTo(SchemaObjectSelectionStatus.NotFound);
        await Assert.That(missing.Selection).IsNull();
        await Assert.That(missing.Diagnostics[0].Code).IsEqualTo("selection.not_found");
        var wrongKind = await SchemaObjectSelector.SelectAsync(format, bytes, versionPath + "#" + wrongKindSelector);
        await Assert.That(wrongKind.Status).IsEqualTo(SchemaObjectSelectionStatus.Invalid);
        await Assert.That(wrongKind.Selection).IsNull();
        await Assert.That(wrongKind.Diagnostics[0].Code).IsEqualTo("selection.not_type");

        var newerSchema = xml ? schema.Replace("xs:string", "xs:boolean", StringComparison.Ordinal)
            : schema.Replace("\"type\":\"string\"", "\"type\":\"boolean\"", StringComparison.Ordinal);
        using var publishNewer = new HttpRequestMessage(HttpMethod.Put, "/schemagroups/g/schemas/s/versions/2")
        {
            Content = new StringContent(newerSchema, Encoding.UTF8, mediaType)
        };
        publishNewer.Headers.TryAddWithoutValidation("xRegistry-format", format);
        using var newer = await host.Client.SendAsync(publishNewer);
        await Assert.That(newer.StatusCode).IsEqualTo(HttpStatusCode.Created);
        using var defaultRead = await host.Client.GetAsync("/schemagroups/g/schemas/s");
        await Assert.That(defaultRead.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(await defaultRead.Content.ReadAsStringAsync()).IsEqualTo(newerSchema);
        using var exactRead = await host.Client.GetAsync(versionPath);
        await Assert.That(exactRead.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(await exactRead.Content.ReadAsStringAsync()).IsEqualTo(schema);
        await host.DisposeAsync();
        Array.Fill(bytes, (byte)'!');
        var retained = await SchemaObjectSelector.SelectAsync(format, selected.Selection.Document, selectedUri);
        await Assert.That(retained.Status).IsEqualTo(SchemaObjectSelectionStatus.Selected);
        await Assert.That(Encoding.UTF8.GetString(retained.Selection!.Document.Span)).IsEqualTo(schema);
        if (xml)
        {
            await Assert.That(retained.Selection.TypeName).IsEqualTo("{urn:telemetry}Count");
            await Assert.That(retained.Selection.Xml!.Elements().Single().Attribute("base")!.Value).IsEqualTo("xs:string");
        }
        else
        {
            await Assert.That(retained.Selection.JsonPointer).IsEqualTo(selector);
            await Assert.That(retained.Selection.Json!.Value.GetProperty("type").GetString()).IsEqualTo("string");
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task HttpSchemaVersionsSupportDirectAndEmbeddedNamedSelectorsWithoutRefetching(bool protobuf)
    {
        var format = protobuf ? "Protobuf/3" : "Avro/1.11.0";
        var schema = protobuf
            ? """syntax="proto3"; message TelemetryEvent { string value=1; }"""
            : """{"type":"record","name":"TelemetryEvent","fields":[]}""";
        await using var host = await TestHost.StartAsync(model: BuiltInRegistryModels.Compile(RegistryModelKind.Schema),
            resourceValidator: new BuiltInRegistryResourceValidator());
        using var publish = new HttpRequestMessage(HttpMethod.Put, "/schemagroups/g/schemas/s/versions/1")
        {
            Content = new StringContent(schema, Encoding.UTF8, protobuf ? "text/plain" : "application/json")
        };
        publish.Headers.TryAddWithoutValidation("xRegistry-format", format);
        using var created = await host.Client.SendAsync(publish);
        await Assert.That(created.StatusCode).IsEqualTo(HttpStatusCode.Created);
        const string versionPath = "/schemagroups/g/schemas/s/versions/1";
        using var directRead = await host.Client.GetAsync(versionPath);
        await Assert.That(directRead.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var bytes = await directRead.Content.ReadAsByteArrayAsync();
        await Assert.That(Encoding.UTF8.GetString(bytes)).IsEqualTo(schema);
        var directUri = versionPath + "#TelemetryEvent";
        var direct = await SchemaObjectSelector.SelectAsync(format, bytes, directUri);
        await Assert.That(direct.Status).IsEqualTo(SchemaObjectSelectionStatus.Selected);
        await Assert.That(direct.Selection!.DocumentReference).IsEqualTo(versionPath);
        await Assert.That(direct.Selection.TypeName).IsEqualTo("TelemetryEvent");

        const string detailsPath = versionPath + "$details?inline=schema";
        using var embeddedRead = await host.Client.GetAsync(detailsPath);
        await Assert.That(embeddedRead.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var container = await embeddedRead.Content.ReadAsByteArrayAsync();
        var metadata = RegistryJson.Parse(container).RootElement;
        await Assert.That(metadata.GetProperty("versionid").GetString()).IsEqualTo("1");
        await Assert.That(metadata.GetProperty("format").GetString()).IsEqualTo(format);
        await Assert.That(metadata.GetProperty("schema").ValueKind).IsEqualTo(protobuf
            ? System.Text.Json.JsonValueKind.String : System.Text.Json.JsonValueKind.Object);
        var reference = detailsPath + "#/schema";
        var embedded = await SchemaObjectSelector.SelectEmbeddedAsync(format, container, reference + ":TelemetryEvent",
            new() { DocumentReference = reference });
        await Assert.That(embedded.Status).IsEqualTo(SchemaObjectSelectionStatus.Selected);
        await Assert.That(embedded.Selection!.TypeName).IsEqualTo(direct.Selection.TypeName);
        await Assert.That(embedded.Selection.Kind).IsEqualTo(direct.Selection.Kind);
        await Assert.That(Encoding.UTF8.GetString(embedded.Selection.Document.Span)).IsEqualTo(schema);
        await host.DisposeAsync();
        var retained = await SchemaObjectSelector.SelectEmbeddedAsync(format, container, reference + ":TelemetryEvent",
            new() { DocumentReference = reference });
        await Assert.That(retained.Status).IsEqualTo(SchemaObjectSelectionStatus.Selected);
        await Assert.That(retained.Selection!.TypeName).IsEqualTo("TelemetryEvent");
        await Assert.That(Encoding.UTF8.GetString(retained.Selection.Document.Span)).IsEqualTo(schema);
    }

    [Test]
    public async Task PublicationProjectionRequiresReadOnlyBackendAndEnforcesItsResponseBudget()
    {
        var snapshot = await CreateOpenedSnapshot();
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [] });
        await using var application = builder.Build();
        var writableBackend = new TestRegistryHostBackend { ReadOnly = false };
        var writable = await Assert.That(() =>
                application.MapPublicationSnapshot(writableBackend, snapshot))
            .Throws<ArgumentException>() ?? throw new InvalidOperationException("Expected writable backend rejection.");
        await Assert.That(writable.ParamName).IsEqualTo("backend");

        var limitedBackend = new TestRegistryHostBackend
        {
            ReadOnly = true,
            Limits = new() { MaxResponseBytes = snapshot.OpenRecord.GetExactBytes().Length - 1 }
        };
        var overBudget = await Assert.That(() =>
                application.MapPublicationSnapshot(limitedBackend, snapshot))
            .Throws<ArgumentOutOfRangeException>() ?? throw new InvalidOperationException("Expected context budget rejection.");
        await Assert.That(overBudget.ParamName).IsEqualTo("snapshot");
    }

    [Test]
    [Arguments("""{"registryid":"captured","xid":"/sets/g"}""")]
    [Arguments("""{"registryid":"captured","xid":null}""")]
    [Arguments("""{"registryid":"invalid id"}""")]
    public async Task PublicationProjectionRejectsACaptureThatDoesNotIdentifyARegistryRoot(string captured)
    {
        var (snapshot, _) = await CreateProjectionPublication(registryJson: captured);
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [] });
        await using var application = builder.Build();
        var backend = new TestRegistryHostBackend { ReadOnly = true };

        var failure = await Assert.That(() => application.MapPublicationSnapshot(backend, snapshot))
            .Throws<ArgumentException>();
        await Assert.That(failure!.ParamName).IsEqualTo("snapshot");
    }

    [Test]
    public async Task PublicationContextOnlyOccupiesItsExactRootPath()
    {
        var persistence = new InMemoryRegistryPersistence();
        var options = new RegistryEngineOptions
        {
            RegistryId = "captured",
            PublicRoot = new("https://public.example/registry"),
            Model = RegistryModel.Compile(RegistryJson.Parse("""
                {"attributes":{"vendor":"string"},"groups":{"sets":{"singular":"set"}}}
                """))
        };
        var writer = new RegistryEngine(options, persistence, new PermitPolicy());
        var context = new RegistryOperationContext(new ClaimsPrincipal(new ClaimsIdentity("test")));
        await writer.ExecuteAsync(new(RegistryAction.Patch, RegistryPath.Parse("/"))
        {
            Metadata = RegistryJson.Parse("""{"name":"root","vendor":"example","sets":{"g":{"name":"group"}}}""")
        }, context);
        var captured = await writer.ExecuteAsync(new(RegistryAction.Read, RegistryPath.Parse("/export")), context);
        var (snapshot, _) = await CreateProjectionPublication(registryJson: captured.Metadata!.RootElement.GetRawText());
        var backend = new RegistryEngine(options, new ReadOnlyProjectionPersistence(persistence), new PermitPolicy());
        await using var host = await TestHost.StartAsync(hostBackend: backend, publicationSnapshot: snapshot,
            httpOptions: new() { MountPath = "/registry" });
        const string prefix = "/registry";
        const string extension = PublicationEndpointRouteBuilderExtensions.ContextPath;
        await Assert.That((await host.Client.GetByteArrayAsync(prefix + extension))
            .SequenceEqual(snapshot.OpenRecord.GetExactBytes())).IsTrue();
        var root = RegistryJson.Parse(await host.Client.GetByteArrayAsync(prefix)).RootElement;
        await Assert.That(root.GetProperty("name").GetString()).IsEqualTo("root");
        await Assert.That(root.GetProperty("vendor").GetString()).IsEqualTo("example");
        var groups = RegistryJson.Parse(await host.Client.GetByteArrayAsync(prefix + "/sets")).RootElement;
        await Assert.That(groups.GetProperty("g").GetProperty("name").GetString()).IsEqualTo("group");
        var model = RegistryJson.Parse(await host.Client.GetByteArrayAsync(prefix + "/model")).RootElement;
        await Assert.That(model.GetProperty("groups").GetProperty("sets").GetProperty("singular").GetString()).IsEqualTo("set");
        foreach (var path in new[] { "/name", "/vendor", "/model" + extension, "/sets/g" + extension, extension + "/extra" })
        {
            using var response = await host.Client.GetAsync(prefix + path);
            await Assert.That(response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.NotFound).IsTrue().Because(path);
            await Assert.That(RegistryJson.Parse(await response.Content.ReadAsByteArrayAsync()).RootElement
                .GetProperty("code").GetString()).IsNotEmpty();
        }
    }

    [Test]
    public async Task PublicationContextGetReturnsExactOpenedRecordBytes()
    {
        var snapshot = await CreateOpenedSnapshot();
        var backend = new TestRegistryHostBackend
        {
            ReadOnly = true,
            Limits = new() { MaxResponseBytes = snapshot.OpenRecord.GetExactBytes().Length }
        };
        await using var host = await TestHost.StartAsync(hostBackend: backend, publicationSnapshot: snapshot);

        using var response = await host.Client.GetAsync(PublicationEndpointRouteBuilderExtensions.ContextPath);
        var bytes = await response.Content.ReadAsByteArrayAsync();

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(response.Content.Headers.ContentType!.MediaType).IsEqualTo("application/json");
        await Assert.That(bytes.SequenceEqual(snapshot.OpenRecord.GetExactBytes())).IsTrue();
        await Assert.That(backend.AuthorizationCount).IsEqualTo(1);
        await Assert.That(backend.ExecutionCount).IsZero();
    }

    [Test]
    public async Task PublicationContextHeadRetainsContentLengthAndHasNoBody()
    {
        var snapshot = await CreateOpenedSnapshot();
        await using var host = await TestHost.StartAsync(hostBackend: new TestRegistryHostBackend { ReadOnly = true },
            publicationSnapshot: snapshot);
        using var request = new HttpRequestMessage(HttpMethod.Head, PublicationEndpointRouteBuilderExtensions.ContextPath);

        using var response = await host.Client.SendAsync(request);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(response.Content.Headers.ContentLength).IsEqualTo(snapshot.OpenRecord.GetExactBytes().Length);
        await Assert.That(await response.Content.ReadAsByteArrayAsync()).IsEmpty();
    }

    [Test]
    public async Task PublicationContextRejectsUnsupportedMethodsWith405()
    {
        var snapshot = await CreateOpenedSnapshot();
        await using var host = await TestHost.StartAsync(hostBackend: new TestRegistryHostBackend { ReadOnly = true },
            publicationSnapshot: snapshot);
        using var response = await host.Client.PostAsync(PublicationEndpointRouteBuilderExtensions.ContextPath, Json("{}"));
        var problem = RegistryJson.Parse(await response.Content.ReadAsByteArrayAsync()).RootElement;

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.MethodNotAllowed);
        await Assert.That(problem.GetProperty("code").GetString()).IsEqualTo("action_not_supported");
        await Assert.That(response.Content.Headers.Allow.ToArray()).IsEquivalentTo(["GET", "HEAD"], StringComparer.Ordinal);
    }

    [Test]
    public async Task PublicationContextRouteRequiresReadAuthorization()
    {
        var snapshot = await CreateOpenedSnapshot();
        var backend = new TestRegistryHostBackend { ReadOnly = true, DenyAuthorization = true };
        await using var host = await TestHost.StartAsync(hostBackend: backend, publicationSnapshot: snapshot);
        using var response = await host.Client.GetAsync(PublicationEndpointRouteBuilderExtensions.ContextPath);
        var problem = RegistryJson.Parse(await response.Content.ReadAsByteArrayAsync()).RootElement;

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Forbidden);
        await Assert.That(problem.GetProperty("code").GetString()).IsEqualTo("forbidden");
        await Assert.That(backend.AuthorizationCount).IsEqualTo(1);
        await Assert.That(backend.ExecutionCount).IsZero();

        using var headRequest = new HttpRequestMessage(HttpMethod.Head,
            PublicationEndpointRouteBuilderExtensions.ContextPath);
        using var headResponse = await host.Client.SendAsync(headRequest);
        await Assert.That(headResponse.StatusCode).IsEqualTo(HttpStatusCode.Forbidden);
        await Assert.That(backend.AuthorizationCount).IsEqualTo(2);
        await Assert.That(backend.ExecutionCount).IsZero();

        using var postResponse = await host.Client.PostAsync(PublicationEndpointRouteBuilderExtensions.ContextPath, Json("{}"));
        await Assert.That(postResponse.StatusCode).IsEqualTo(HttpStatusCode.Forbidden);
        await Assert.That(postResponse.Content.Headers.Allow.ToArray()).IsEmpty();
        await Assert.That(backend.AuthorizationCount).IsEqualTo(3);
        await Assert.That(backend.ExecutionCount).IsZero();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task PublicationContextAndRootStopWhenARetainedPinIsRevoked(bool revokeRegistry)
    {
        string? denied = null;
        var (snapshot, _) = await CreateProjectionPublication(canReadVersion: reference => reference.Version != denied);
        await using var host = await TestHost.StartAsync(hostBackend: new TestRegistryHostBackend { ReadOnly = true },
            publicationSnapshot: snapshot);
        using (var permitted = await host.Client.GetAsync(PublicationEndpointRouteBuilderExtensions.ContextPath))
        {
            await Assert.That(permitted.StatusCode).IsEqualTo(HttpStatusCode.OK);
            await Assert.That(permitted.Headers.CacheControl!.NoStore).IsTrue();
        }

        denied = revokeRegistry ? snapshot.OpenRecord.Registry.Reference.Version : snapshot.OpenRecord.Snapshot.Reference.Version;
        using var root = await host.Client.GetAsync("/");
        await Assert.That(root.StatusCode).IsEqualTo(HttpStatusCode.Forbidden);
        await Assert.That(root.Headers.TryGetValues("Link", out var links) &&
            links.Any(link => link.Contains(PublicationHttpContext.Relation, StringComparison.Ordinal))).IsFalse();
        using var model = await host.Client.GetAsync("/model");
        await Assert.That(model.StatusCode).IsEqualTo(HttpStatusCode.Forbidden);
        await Assert.That(model.Headers.CacheControl!.NoStore).IsTrue();
        foreach (var method in new[] { HttpMethod.Get, HttpMethod.Head })
        {
            using var request = new HttpRequestMessage(method, PublicationEndpointRouteBuilderExtensions.ContextPath);
            using var response = await host.Client.SendAsync(request);
            await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Forbidden);
        }
    }

    [Test]
    [Arguments("projected", false, HttpStatusCode.OK)]
    [Arguments("projected", true, HttpStatusCode.Forbidden)]
    [Arguments("corrupted", false, HttpStatusCode.InternalServerError)]
    [Arguments("short", false, HttpStatusCode.InternalServerError)]
    public async Task PublicationDocumentChecksTheExactSupplyingVersion(
        string payload, bool omitVersion, HttpStatusCode expected)
    {
        const string viewVersion = "/groups/g/resources/item/versions/v2";
        const string objectVersion = "/publications/team/objects/document/versions/content";
        var deny = false;
        var (snapshot, _) = await CreateProjectionPublication(canReadVersion: reference =>
            !deny || reference.Version != objectVersion, documentVersion: viewVersion);
        await using var host = await TestHost.StartAsync(hostBackend: new TestRegistryHostBackend
        {
            ReadOnly = true,
            AllowedActions = [RegistryAction.Read, RegistryAction.Head],
            ResponseResource = RegistryModel.Compile(RegistryJson.Parse(
                """{"groups":{"groups":{"singular":"group","resources":{"resources":{"singular":"resource","hasdocument":true}}}}}"""))
                .Groups["groups"].Resources["resources"],
            ResponseMetadata = RegistryJson.Parse("{}"),
            ResponseDocument = new(Encoding.UTF8.GetBytes(payload)),
            ResponseDocumentVersion = omitVersion ? null : RegistryPath.Parse(viewVersion)
        }, publicationSnapshot: snapshot);

        const string resource = "/groups/g/resources/item";
        foreach (var method in new[] { HttpMethod.Get, HttpMethod.Head })
        {
            using var request = new HttpRequestMessage(method, resource);
            using var initial = await host.Client.SendAsync(request);
            await Assert.That(initial.StatusCode).IsEqualTo(expected);
            if (expected == HttpStatusCode.OK && method == HttpMethod.Get)
            {
                await Assert.That(await initial.Content.ReadAsStringAsync()).IsEqualTo("projected");
            }
            else if (expected != HttpStatusCode.OK)
            {
                await Assert.That(initial.Content.Headers.ContentDisposition).IsNull();
            }
        }
        deny = true;
        foreach (var method in new[] { HttpMethod.Get, HttpMethod.Head })
        {
            using var request = new HttpRequestMessage(method, resource);
            using var response = await host.Client.SendAsync(request);
            await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Forbidden);
        }
        using var root = await host.Client.GetAsync(PublicationEndpointRouteBuilderExtensions.ContextPath);
        await Assert.That(root.StatusCode).IsEqualTo(HttpStatusCode.OK);
    }

    [Test]
    [Arguments("/sets/g/items/r", false, null, null, HttpStatusCode.InternalServerError)]
    [Arguments("/sets/g/items/r/versions/v1", false, null, null, HttpStatusCode.InternalServerError)]
    [Arguments("/sets/g/items/alias", false, null, null, HttpStatusCode.InternalServerError)]
    [Arguments("/sets/g/items/alias", true, null, null, HttpStatusCode.OK)]
    [Arguments("/sets/g/items/alias", true, null, "missing", HttpStatusCode.InternalServerError)]
    [Arguments("/sets/g/items/alias/versions/v1", true, null, "chain", HttpStatusCode.InternalServerError)]
    [Arguments("/sets/g/items/missing", true, null, null, HttpStatusCode.InternalServerError)]
    [Arguments("/sets/g/items/missing/versions/v1", true, null, null, HttpStatusCode.InternalServerError)]
    [Arguments("/sets/g/items/r/versions/v1", false, "/sets/g/items/r/versions/v2", null, HttpStatusCode.InternalServerError)]
    [Arguments("/sets/g/items/r/versions/v1", true, "/sets/g/items/r/versions/%761", null, HttpStatusCode.OK)]
    public async Task PublicationDocumentMustUseTheCapturedVersionSelection(
        string path, bool useSelectedVersion, string? reportedPath, string? aliasTarget, HttpStatusCode expected)
    {
        const string versions = "/sets/g/items/r/versions";
        const string captured = """
            {"registryid":"captured","sets":{"g":{"items":{
              "r":{"meta":{"defaultversionid":"v1"},"versions":{"v1":{},"v2":{}}},
              "chain":{"meta":{"xref":"/sets/g/items/r"}},
              "alias":{"meta":{"xref":"/sets/g/items/r"}}
            }}}}
            """;
        var graph = JsonNode.Parse(captured)!;
        if (aliasTarget is not null) { graph["sets"]!["g"]!["items"]!["alias"]!["meta"]!["xref"] = "/sets/g/items/" + aliasTarget; }
        var (snapshot, _) = await CreateProjectionPublication(registryJson: graph.ToJsonString(), documentVersion: versions + "/v1",
            additionalDocumentVersion: versions + "/v2");
        var model = RegistryModel.Compile(RegistryJson.Parse(
            """{"groups":{"sets":{"singular":"set","resources":{"items":{"singular":"item"}}}}}"""));
        await using var host = await TestHost.StartAsync(hostBackend: new TestRegistryHostBackend
        {
            ReadOnly = true,
            ResponseResource = model.Groups["sets"].Resources["items"],
            ResponseMetadata = RegistryJson.Parse("{}"),
            ResponsePath = reportedPath is null ? null : RegistryPath.Parse(reportedPath),
            ResponseDocument = new("projected"u8.ToArray()),
            ResponseDocumentVersion = RegistryPath.Parse(versions + (useSelectedVersion ? "/v1" : "/v2"))
        }, publicationSnapshot: snapshot);

        using var response = await host.Client.GetAsync(path);
        await Assert.That(response.StatusCode).IsEqualTo(expected);
        if (expected == HttpStatusCode.OK)
        {
            await Assert.That(await response.Content.ReadAsStringAsync()).IsEqualTo("projected");
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task PublicationDocumentAssociationCannotSupplyAnUncapturedVersion(bool defaultRead)
    {
        const string resource = "/sets/g/items/item";
        const string version = resource + "/versions/v2";
        var (snapshot, _) = await CreateProjectionPublication(documentVersion: version, registryJson: """
            {"registryid":"captured","sets":{"g":{"items":{"item":{"meta":{"defaultversionid":"v2"},
              "versions":{"v1":{}}}}}}}
            """);
        var model = RegistryModel.Compile(RegistryJson.Parse(
            """{"groups":{"sets":{"singular":"set","resources":{"items":{"singular":"item"}}}}}"""));
        await using var host = await TestHost.StartAsync(hostBackend: new TestRegistryHostBackend
        {
            ReadOnly = true,
            ResponseResource = model.Groups["sets"].Resources["items"],
            ResponseMetadata = RegistryJson.Parse("{}"),
            ResponseDocument = new("projected"u8.ToArray()),
            ResponseDocumentVersion = RegistryPath.Parse(version)
        }, publicationSnapshot: snapshot);

        using var response = await host.Client.GetAsync(defaultRead ? resource : version);
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.InternalServerError);
    }

    [Test]
    [Arguments("""{"xid":"/sets/g/items/r","versionid":"v1","isdefault":true}""", HttpStatusCode.OK)]
    [Arguments("""{"xid":"/sets/g/items/other","versionid":"v1","isdefault":true}""", HttpStatusCode.InternalServerError)]
    [Arguments("""{"versionid":"v2"}""", HttpStatusCode.InternalServerError)]
    [Arguments("""{"isdefault":false}""", HttpStatusCode.InternalServerError)]
    [Arguments("""{"versionid":"v1","epoch":18446744073709551616}""", HttpStatusCode.OK)]
    [Arguments("""{"versionid":"v1","epoch":18446744073709551617}""", HttpStatusCode.InternalServerError)]
    public async Task PublicationDocumentMetadataCannotContradictTheSelectedVersion(string metadata, HttpStatusCode expected)
    {
        const string resource = "/sets/g/items/r";
        const string version = resource + "/versions/v1";
        var (snapshot, _) = await CreateProjectionPublication(documentVersion: version, registryJson: """
            {"registryid":"captured","sets":{"g":{"items":{"r":{"meta":{"defaultversionid":"v1"},
               "versions":{"v1":{"epoch":18446744073709551616}}}}}}}
            """);
        var model = RegistryModel.Compile(RegistryJson.Parse(
            """{"groups":{"sets":{"singular":"set","resources":{"items":{"singular":"item"}}}}}"""));
        await using var host = await TestHost.StartAsync(hostBackend: new TestRegistryHostBackend
        {
            ReadOnly = true,
            ResponseResource = model.Groups["sets"].Resources["items"],
            ResponseMetadata = RegistryJson.Parse(metadata),
            ResponseDocument = new("projected"u8.ToArray()),
            ResponseDocumentVersion = RegistryPath.Parse(version)
        }, publicationSnapshot: snapshot);

        using var response = await host.Client.GetAsync(resource);
        await Assert.That(response.StatusCode).IsEqualTo(expected);
        await Assert.That(response.Headers.Contains("xRegistry-versionid")).IsEqualTo(expected == HttpStatusCode.OK);
    }

    [Test]
    [Arguments("application/octet-stream; PROFILE=Example", HttpStatusCode.OK)]
    [Arguments("application/octet-stream; profile=example", HttpStatusCode.InternalServerError)]
    public async Task PublicationDocumentChecksThePreparedContentType(string contentType, HttpStatusCode expected)
    {
        const string xid = "/sets/g/items/r/versions/v1";
        const string captured = """
            {"registryid":"captured","sets":{"g":{"items":{"r":{"versions":{"v1":{
              "contenttype":"application/octet-stream; profile=\"Example\""
            }}}}}}}
            """;
        var (snapshot, _) = await CreateProjectionPublication(registryJson: captured, documentVersion: xid);
        var model = RegistryModel.Compile(RegistryJson.Parse(
            """{"groups":{"sets":{"singular":"set","resources":{"items":{"singular":"item"}}}}}"""));
        await using var host = await TestHost.StartAsync(hostBackend: new TestRegistryHostBackend
        {
            ReadOnly = true,
            ResponseResource = model.Groups["sets"].Resources["items"],
            ResponseMetadata = RegistryJson.Parse(new JsonObject { ["contenttype"] = contentType }.ToJsonString()),
            ResponseDocument = new("projected"u8.ToArray()),
            ResponseDocumentVersion = RegistryPath.Parse(xid)
        }, publicationSnapshot: snapshot);

        using var response = await host.Client.GetAsync(xid);
        await Assert.That(response.StatusCode).IsEqualTo(expected);
        if (expected == HttpStatusCode.OK)
        {
            await Assert.That(response.Content.Headers.ContentType!.Parameters.Single().Value).IsEqualTo("Example");
        }
        else
        {
            await Assert.That(response.Content.Headers.ContentDisposition).IsNull();
        }
    }

    [Test]
    [Arguments("https://documents.example/item", "https://documents.example/item", true, HttpStatusCode.SeeOther)]
    [Arguments("https://documents.example/item", null, true, HttpStatusCode.SeeOther)]
    [Arguments("https://documents.example/item", "https://documents.example/other", true, HttpStatusCode.InternalServerError)]
    [Arguments("https://documents.example/other", null, true, HttpStatusCode.InternalServerError)]
    [Arguments(null, null, true, HttpStatusCode.InternalServerError)]
    [Arguments("https://documents.example/item", null, false, HttpStatusCode.InternalServerError)]
    [Arguments(null, "https://documents.example/item", false, HttpStatusCode.InternalServerError)]
    public async Task PublicationDocumentRedirectMustMatchTheRetainedUrl(
        string? retainedUrl, string? reportedUrl, bool redirect, HttpStatusCode expected)
    {
        const string xid = "/sets/g/items/r/versions/v1";
        const string destination = "https://documents.example/item";
        var graph = JsonNode.Parse(
            """{"registryid":"captured","sets":{"g":{"items":{"r":{"versions":{"v1":{}}}}}}}""")!.AsObject();
        if (retainedUrl is not null) { graph["sets"]!["g"]!["items"]!["r"]!["versions"]!["v1"]!["itemurl"] = retainedUrl; }
        var (snapshot, _) = await CreateProjectionPublication(registryJson: graph.ToJsonString(), documentVersion: xid);
        var model = RegistryModel.Compile(RegistryJson.Parse(
            """{"groups":{"sets":{"singular":"set","resources":{"items":{"singular":"item"}}}}}"""));
        await using var host = await TestHost.StartAsync(hostBackend: new TestRegistryHostBackend
        {
            ReadOnly = true,
            ResponseResource = model.Groups["sets"].Resources["items"],
            ResponseMetadata = RegistryJson.Parse(reportedUrl is null ? "{}" :
                new JsonObject { ["itemurl"] = reportedUrl }.ToJsonString()),
            ResponseKind = redirect ? RegistryResultKind.SeeOther : RegistryResultKind.Success,
            ResponseLocation = redirect ? new(destination) : null,
            ResponseDocument = redirect ? null : new("projected"u8.ToArray()),
            ResponseDocumentVersion = RegistryPath.Parse(xid)
        }, publicationSnapshot: snapshot);
        using var client = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false })
        {
            BaseAddress = host.Client.BaseAddress
        };
        using var response = await client.GetAsync(xid);
        await Assert.That(response.StatusCode).IsEqualTo(expected);
        await Assert.That(response.Headers.Location?.AbsoluteUri)
            .IsEqualTo(expected == HttpStatusCode.SeeOther ? destination : null);
    }

    [Test]
    [Arguments("missing")]
    [Arguments("different")]
    [Arguments("different-size")]
    [Arguments("matching")]
    public async Task PublicationProjectionChecksRepeatedSourcesBeforeServingItsRecord(string scenario)
    {
        var (snapshot, _) = await CreateProjectionPublication(scenario);
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [] });
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        await using var application = builder.Build();
        var backend = new TestRegistryHostBackend { ReadOnly = true };
        await Assert.That(() => application.MapPublicationSnapshot(backend, snapshot)).Throws<ArgumentException>();

        if (scenario == "missing")
        {
            await Assert.That(async () => await application.MapPublicationSnapshotAsync(backend, snapshot)).Throws<ArgumentException>();
        }
        else if (scenario is "different" or "different-size")
        {
            var failure = await Assert.That(async () => await application.MapPublicationSnapshotAsync(backend, snapshot))
                .Throws<PublicationException>();
            await Assert.That(failure!.Code).IsEqualTo("inconsistent_snapshot");
        }
        else
        {
            _ = await application.MapPublicationSnapshotAsync(backend, snapshot);
            await application.StartAsync();
            using var http = new HttpClient { BaseAddress = new Uri(application.Urls.Single()) };
            using var response = await http.GetAsync(PublicationEndpointRouteBuilderExtensions.ContextPath);
            response.EnsureSuccessStatusCode();
            await Assert.That((await response.Content.ReadAsByteArrayAsync()).SequenceEqual(snapshot.OpenRecord.GetExactBytes())).IsTrue();
        }
    }

    [Test]
    public async Task HostedPublicationRootAdvertisesARetrievableContextThatReopensItsExactSnapshot()
    {
        var (snapshot, publisher) = await CreateProjectionPublication();
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [] });
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        await using var application = builder.Build();
        application.MapGet("/ready", () => Results.Ok());
        application.UseRouting();
        application.UseEndpoints(static _ => { });
        await application.StartAsync();
        var rootUri = new Uri(application.Urls.Single());
        application.MapPublicationSnapshot(new TestRegistryHostBackend
        {
            ReadOnly = true,
            PublicRoot = rootUri,
            ResponseMetadata = RegistryJson.Parse(snapshot.GetExactRegistryBytes())
        }, snapshot);

        using var http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false });
        using var root = await http.GetAsync(rootUri);
        root.EnsureSuccessStatusCode();
        var rootMetadata = RegistryJson.Parse(await root.Content.ReadAsByteArrayAsync());
        var requests = new List<Uri>();
        var reopened = await PublicationHttpContext.OpenVerifiedAdvertisedSnapshotAsync(root.RequestMessage!.RequestUri!,
            rootMetadata, root.Headers.GetValues("Link"), async (destination, token) =>
            {
                if (destination != new Uri(rootUri, PublicationEndpointRouteBuilderExtensions.ContextPath))
                {
                    throw new InvalidOperationException("The selected context must be served at the projected Registry mount.");
                }
                requests.Add(destination);
                using var response = await http.GetAsync(destination, token);
                response.EnsureSuccessStatusCode();
                return new FederationDocument(await response.Content.ReadAsByteArrayAsync(token), "application/json");
            }, publisher);

        await Assert.That(requests.Count).IsEqualTo(1);
        await Assert.That(reopened.OpenRecord.Snapshot.Digest).IsEqualTo(snapshot.OpenRecord.Snapshot.Digest);
        await Assert.That(reopened.GetExactManifestBytes().SequenceEqual(snapshot.GetExactManifestBytes())).IsTrue();
        var displayed = rootMetadata.RootElement;
        var captured = RegistryJson.Parse(reopened.GetExactRegistryBytes()).RootElement;
        await Assert.That(displayed.GetProperty("registryid").GetString()).IsEqualTo(captured.GetProperty("registryid").GetString());
    }

    [Test]
    public async Task MovingPublicationChannelRedirectsEachOpenToItsOwnRetainedSnapshot()
    {
        var deny = false;
        var (first, _) = await CreateProjectionPublication(registryJson: """{"registryid":"first"}""",
            canReadVersion: _ => !deny);
        var (second, _) = await CreateProjectionPublication(registryJson: """{"registryid":"second"}""");
        PublicationOpenedSnapshot? head = first;
        var opens = 0;
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [] });
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        await using var application = builder.Build();
        application.UsePathBase("/service");
        application.MapGet("/ready", () => Results.Ok());
        application.MapPublicationChannelRedirect("/stable", "/snapshots", (_, _) =>
        {
            opens++;
            return ValueTask.FromResult<PublicationOpenedSnapshot?>(head);
        });
        application.UseRouting();
        application.UseEndpoints(static _ => { });
        await application.StartAsync();
        var service = new Uri(application.Urls.Single());
        foreach (var snapshot in new[] { first, second })
        {
            var mount = "/snapshots/" + snapshot.Manifest.SnapshotId;
            application.MapPublicationSnapshot(new TestRegistryHostBackend
            {
                ReadOnly = true,
                PublicRoot = new Uri(service, "/service" + mount),
                ResponseMetadata = RegistryJson.Parse(snapshot.GetExactRegistryBytes())
            }, snapshot, new RegistryHttpOptions { MountPath = mount });
        }

        using var http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false }) { BaseAddress = service };
        using var headRequest = new HttpRequestMessage(HttpMethod.Head, "/service/stable?inline=model");
        using var firstRedirect = await http.SendAsync(headRequest);
        await Assert.That(firstRedirect.StatusCode).IsEqualTo(HttpStatusCode.TemporaryRedirect);
        await Assert.That(firstRedirect.Content.Headers.ContentLength ?? 0L).IsEqualTo(0L);
        await Assert.That(firstRedirect.Headers.Location!.OriginalString)
            .IsEqualTo("/service/snapshots/" + first.Manifest.SnapshotId + "?inline=model");
        await Assert.That(firstRedirect.Headers.CacheControl!.NoStore).IsTrue();
        await Assert.That(firstRedirect.Headers.Contains("Link")).IsFalse();

        head = second;
        using var secondRedirect = await http.GetAsync("/service/stable");
        await Assert.That(secondRedirect.StatusCode).IsEqualTo(HttpStatusCode.TemporaryRedirect);
        await Assert.That(secondRedirect.Headers.Location!.OriginalString)
            .IsEqualTo("/service/snapshots/" + second.Manifest.SnapshotId);
        await Assert.That(opens).IsEqualTo(2);
        foreach (var (snapshot, redirect, registryId) in new[]
                 { (first, firstRedirect, "first"), (second, secondRedirect, "second") })
        {
            var rootPath = new Uri(service, redirect.Headers.Location!).AbsolutePath;
            using var root = await http.GetAsync(rootPath);
            root.EnsureSuccessStatusCode();
            await Assert.That(RegistryJson.Parse(await root.Content.ReadAsByteArrayAsync())
                .RootElement.GetProperty("registryid").GetString()).IsEqualTo(registryId);
            var contextPath = rootPath + PublicationEndpointRouteBuilderExtensions.ContextPath;
            await Assert.That(root.Headers.GetValues("Link").Single()).Contains(new Uri(service, contextPath).AbsoluteUri);
            using var context = await http.GetAsync(contextPath);
            context.EnsureSuccessStatusCode();
            await Assert.That(PublicationOpenRecord.Parse(await context.Content.ReadAsByteArrayAsync()).Snapshot.Digest)
                .IsEqualTo(snapshot.OpenRecord.Snapshot.Digest);
        }
        await Assert.That(opens).IsEqualTo(2);

        head = first;
        deny = true;
        using var denied = await http.GetAsync("/service/stable");
        await Assert.That(denied.StatusCode).IsEqualTo(HttpStatusCode.Forbidden);
        await Assert.That(denied.Headers.Location is null && !denied.Headers.Contains("Link")).IsTrue();
        head = null;
        using var missing = await http.GetAsync("/service/stable");
        await Assert.That(missing.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        await Assert.That(missing.Headers.Location is null && !missing.Headers.Contains("Link")).IsTrue();
    }

    [Test]
    [Arguments("/export", null, "https://documents.example/added", HttpStatusCode.InternalServerError)]
    [Arguments("/export", "https://documents.example/retained", "https://documents.example/retained", HttpStatusCode.OK)]
    [Arguments("/sets/g/items/item/versions", null, "https://documents.example/added", HttpStatusCode.InternalServerError)]
    [Arguments("/sets/g/items/item/versions/v1$details", "https://documents.example/retained", null, HttpStatusCode.InternalServerError)]
    public async Task PublicationMetadataPreservesExternalDocumentReferences(
        string path, string? retained, string? projected, HttpStatusCode expected)
    {
        var capture = JsonNode.Parse("""
            {"registryid":"captured","model":{"groups":{"sets":{"resources":{"items":{"singular":"item"}}}}},
             "sets":{"g":{"items":{"item":{"versions":{"v1":{}}}}}}}
            """)!.AsObject();
        var versions = capture["sets"]!["g"]!["items"]!["item"]!["versions"]!.AsObject();
        var version = versions["v1"]!.AsObject();
        if (retained is not null) { version["itemurl"] = retained; }
        var (snapshot, _) = await CreateProjectionPublication(registryJson: capture.ToJsonString());

        if (projected is null) { version.Remove("itemurl"); }
        else { version["itemurl"] = projected; }
        var metadata = path switch
        {
            "/export" => capture,
            _ when path.EndsWith("$details", StringComparison.Ordinal) => version,
            _ => versions
        };
        await using var host = await TestHost.StartAsync(hostBackend: new TestRegistryHostBackend
        {
            ReadOnly = true,
            ResponseMetadata = RegistryJson.Parse(metadata.ToJsonString())
        }, publicationSnapshot: snapshot);
        using var response = await host.Client.GetAsync(path);
        await Assert.That(response.StatusCode).IsEqualTo(expected);
    }

    [Test]
    [Arguments("/export")]
    [Arguments("/sets/g/items/item/versions")]
    [Arguments("/sets/g/items/item/versions/v1$details")]
    public async Task PublicationCoreMetadataChecksPolicyForAnAssociatedExternalUrl(string path)
    {
        const string version = "/sets/g/items/item/versions/v1";
        const string url = "http://127.0.0.1/api-entry";
        var persistence = new InMemoryRegistryPersistence();
        var options = new RegistryEngineOptions
        {
            RegistryId = "captured",
            PublicRoot = new("http://127.0.0.1"),
            Model = RegistryModel.Compile(RegistryJson.Parse(
                """{"groups":{"sets":{"singular":"set","resources":{"items":{"singular":"item"}}}}}""")),
            DocumentReferencePolicy = new ExternalApiReferencePolicy()
        };
        var writer = new RegistryEngine(options, persistence, new PermitPolicy());
        var context = new RegistryOperationContext(new ClaimsPrincipal(new ClaimsIdentity("test")));
        await writer.ExecuteAsync(new(RegistryAction.Replace, RegistryPath.Parse(version + "$details"))
        {
            Metadata = RegistryJson.Parse($$"""{"itemurl":"{{url}}"}""")
        }, context);
        var capture = await writer.ExecuteAsync(new(RegistryAction.Read, RegistryPath.Parse("/export")), context);
        var deny = false;
        var (snapshot, _) = await CreateProjectionPublication(registryJson: capture.Metadata!.RootElement.GetRawText(),
            documentVersion: version,
            canReadVersion: pin => !deny || pin.Version != "/publications/team/objects/document/versions/content");
        await using var host = await TestHost.StartAsync(publicationSnapshot: snapshot, useBoundPublicRoot: true,
            createHostBackend: root => new RegistryEngine(options with { PublicRoot = root },
                new ReadOnlyProjectionPersistence(persistence), new PermitPolicy()));

        using var allowed = await host.Client.GetAsync(path);
        await Assert.That(allowed.StatusCode).IsEqualTo(HttpStatusCode.OK)
            .Because(await allowed.Content.ReadAsStringAsync());
        await Assert.That(await allowed.Content.ReadAsStringAsync()).Contains(url);
        deny = true;
        using var forbidden = await host.Client.GetAsync(path);
        await Assert.That(forbidden.StatusCode).IsEqualTo(HttpStatusCode.Forbidden);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    [Arguments(false, """{"item":1}""", "application/json", false)]
    [Arguments(false, "null", "application/json")]
    [Arguments(false, """ { "item": 1 } """, "application/json")]
    [Arguments(false, "\"\\u0061\"", "application/json")]
    [Arguments(false, "\"\u00e9\"", "application/json")]
    [Arguments(false, "text with a newline\n", "text/plain")]
    public async Task CoreBackedPublicationProjectionServesItsCapturedExportAndExactDocument(bool conflictingDocument,
        string content = "projected", string contentType = "application/octet-stream", bool expectBase64 = true)
    {
        const string resource = "/sets/g/items/item";
        const string version = resource + "/versions/v2";
        var persistence = new InMemoryRegistryPersistence();
        var options = new RegistryEngineOptions
        {
            RegistryId = "captured",
            PublicRoot = new("https://public.example/registry"),
            Model = RegistryModel.Compile(RegistryJson.Parse(
                """{"groups":{"sets":{"singular":"set","resources":{"items":{"singular":"item"}}}}}"""))
        };
        var writer = new RegistryEngine(options, persistence, new PermitPolicy());
        var context = new RegistryOperationContext(new ClaimsPrincipal(new ClaimsIdentity("test")));
        await using var document = new MemoryStream(
            conflictingDocument ? "different"u8.ToArray() : Encoding.UTF8.GetBytes(content));
        await writer.ExecuteAsync(new(RegistryAction.Replace, RegistryPath.Parse(version))
        {
            Document = document,
            ContentType = contentType
        }, context);
        var exported = await writer.ExecuteAsync(new(RegistryAction.Read, RegistryPath.Parse("/export")), context);
        var captured = exported.Metadata!.RootElement;
        await Assert.That(captured.TryGetProperty("modelsource", out _)).IsTrue();
        await Assert.That(captured.TryGetProperty("model", out _)).IsFalse();
        var denyDocument = false;
        var retainedRegistryJson = captured.GetRawText() + "\n  ";
        var (snapshot, publisher) = await CreateProjectionPublication(registryJson: retainedRegistryJson,
            documentVersion: version, documentContent: content, canReadVersion: reference =>
                !denyDocument || reference.Version != "/publications/team/objects/document/versions/content");
        await using var host = await TestHost.StartAsync(publicationSnapshot: snapshot, useBoundPublicRoot: true,
            createHostBackend: root => new RegistryEngine(options with { PublicRoot = root },
                new ReadOnlyProjectionPersistence(persistence), new PermitPolicy()));

        using var root = await host.Client.GetAsync("/");
        await Assert.That(root.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(root.Headers.GetValues("Link").Single()).Contains(PublicationHttpContext.Relation);
        using var export = await host.Client.GetAsync("/export");
        if (conflictingDocument)
        {
            await Assert.That(export.StatusCode).IsEqualTo(HttpStatusCode.InternalServerError);
            using var inline = await host.Client.GetAsync(version + "$details?inline=item");
            await Assert.That(inline.StatusCode).IsEqualTo(HttpStatusCode.InternalServerError);
            return;
        }
        await Assert.That(export.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var exportBytes = await export.Content.ReadAsByteArrayAsync();
        await Assert.That(exportBytes.SequenceEqual(snapshot.GetExactRegistryBytes())).IsFalse();
        var group = RegistryJson.Parse(exportBytes).RootElement.GetProperty("sets").GetProperty("g");
        var item = group.GetProperty("items").GetProperty("item");
        await Assert.That(item.GetProperty("meta").GetProperty("defaultversionid").GetString()).IsEqualTo("v2");
        await Assert.That(item.GetProperty("versions").GetProperty("v2").GetProperty("self").GetString())
            .IsEqualTo("#/sets/g/items/item/versions/v2");
        var representation = item.GetProperty("versions").GetProperty("v2");
        if (expectBase64)
        {
            await Assert.That(representation.TryGetProperty("item", out _)).IsFalse();
            await Assert.That(representation.GetProperty("itembase64").GetString())
                .IsEqualTo(Convert.ToBase64String(Encoding.UTF8.GetBytes(content)));
        }
        else
        {
            await Assert.That(representation.GetProperty("item").GetRawText()).IsEqualTo(content);
            await Assert.That(representation.TryGetProperty("itembase64", out _)).IsFalse();
        }

        var mountedRoot = host.Client.BaseAddress!;
        var rootMetadata = RegistryJson.Parse(await root.Content.ReadAsByteArrayAsync());
        var opened = await PublicationHttpContext.OpenVerifiedAdvertisedSnapshotAsync(mountedRoot,
            rootMetadata, root.Headers.GetValues("Link"),
            async (destination, token) =>
            {
                if (destination != new Uri(mountedRoot, PublicationEndpointRouteBuilderExtensions.ContextPath))
                {
                    throw new InvalidOperationException("The fixture must retrieve only its advertised context.");
                }
                using var response = await host.Client.GetAsync(destination, token);
                response.EnsureSuccessStatusCode();
                return new FederationDocument(await response.Content.ReadAsByteArrayAsync(token), "application/json");
            }, publisher);
        await Assert.That(opened.GetExactRegistryBytes().SequenceEqual(Encoding.UTF8.GetBytes(retainedRegistryJson))).IsTrue();
        using var source = await HttpFederationReadSource.OpenAsync(mountedRoot, new() { AllowLoopbackHttp = true });
        var verifiedExport = await source.ReadVerifiedPublicationExportAsync(opened);
        await Assert.That(verifiedExport.Metadata.GetProperty("entity").GetProperty("sets").GetProperty("g")
            .GetProperty("items").GetProperty("item").GetProperty("versions").GetProperty("v2")
            .GetProperty("self").GetString()).IsEqualTo("#/entity/sets/g/items/item/versions/v2");
        var verifiedVersions = await source.ReadVerifiedPublicationVersionsAsync(opened, resource + "/versions");
        await Assert.That(verifiedVersions.Metadata.GetProperty("entities").EnumerateObject().Single().Name).IsEqualTo("v2");
        var verifiedMeta = await source.ReadVerifiedPublicationMetaAsync(opened, resource + "/meta");
        await Assert.That(verifiedMeta.Metadata.GetProperty("entity").GetProperty("defaultversionid").GetString()).IsEqualTo("v2");
        var verifiedDocument = await source.ReadVerifiedPublicationDocumentAsync(opened, version);
        await Assert.That(verifiedDocument.Base).IsEqualTo("https://publisher.example.test");
        await using var verifiedBytes = verifiedDocument.OpenRead();
        using var verifiedText = new StreamReader(verifiedBytes);
        await Assert.That(await verifiedText.ReadToEndAsync()).IsEqualTo(content);
        const string equivalentExport = "/$doc?inline=modelsource&inline=capabilities,*";
        using (var equivalent = await host.Client.GetAsync(equivalentExport))
        {
            await Assert.That(equivalent.StatusCode).IsEqualTo(HttpStatusCode.OK);
        }

        var groups = await Follow(rootMetadata.RootElement, "setsurl");
        var groupApi = await Follow(groups.GetProperty("g"), "self");
        var items = await Follow(groupApi, "itemsurl");
        var itemApi = await Follow(items.GetProperty("item"), "self");
        var meta = await Follow(itemApi, "metaurl");
        var versions = await Follow(itemApi, "versionsurl");
        var exact = await Follow(versions.GetProperty("v2"), "self");
        var defaultVersion = await Follow(meta, "defaultversionurl");
        await Assert.That(exact.GetProperty("xid").GetString()).IsEqualTo(version);
        await Assert.That(defaultVersion.GetProperty("xid").GetString()).IsEqualTo(version);

        async Task<System.Text.Json.JsonElement> Follow(System.Text.Json.JsonElement entity, string field)
        {
            var destination = new Uri(entity.GetProperty(field).GetString()!, UriKind.Absolute);
            await Assert.That(destination.GetLeftPart(UriPartial.Authority))
                .IsEqualTo(mountedRoot.GetLeftPart(UriPartial.Authority));
            using var response = await host.Client.GetAsync(destination);
            await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
            return RegistryJson.Parse(await response.Content.ReadAsByteArrayAsync()).RootElement;
        }

        foreach (var path in new[] { resource, version })
        {
            using var response = await host.Client.GetAsync(path);
            await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
            await Assert.That(await response.Content.ReadAsStringAsync()).IsEqualTo(content);
        }

        denyDocument = true;
        foreach (var path in new[] { "/export", "/$doc?inline=*", version + "$details?inline=item",
            resource + "/versions?inline=item" })
        {
            using var denied = await host.Client.GetAsync(path);
            await Assert.That(denied.StatusCode).IsEqualTo(HttpStatusCode.Forbidden);
        }
        denyDocument = false;

        await using var changed = new MemoryStream("different"u8.ToArray());
        await writer.ExecuteAsync(new(RegistryAction.Replace, RegistryPath.Parse(version))
        {
            Document = changed,
            ContentType = "application/octet-stream"
        }, context);
        await writer.ExecuteAsync(new(RegistryAction.Patch, RegistryPath.Parse(resource + "/meta"))
        {
            Metadata = RegistryJson.Parse("""{"labels":{"state":"changed"}}""")
        }, context);
        await writer.ExecuteAsync(new(RegistryAction.Patch, RegistryPath.Parse("/sets/g"))
        {
            Metadata = RegistryJson.Parse("""{"labels":{"state":"changed"}}""")
        }, context);
        foreach (var path in new[] { "/export", equivalentExport, "/sets", "/sets/g", "/sets/g/items", resource, version, resource + "$details",
            resource + "/meta", resource + "/versions", version + "$details" })
        {
            using var response = await host.Client.GetAsync(path);
            await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.InternalServerError);
            await Assert.That(response.Content.Headers.ContentDisposition).IsNull();
        }
    }

    [Test]
    public async Task PublicationCursorRechecksOnlyTheDocumentsInTheRequestedPage()
    {
        const string collection = "/sets/g/items/item/versions";
        const string firstVersion = collection + "/v1";
        const string secondVersion = collection + "/v2";
        const string firstObject = "/publications/team/objects/document/versions/content";
        const string secondObject = "/publications/team/objects/document-2/versions/content";
        var persistence = new InMemoryRegistryPersistence();
        var options = new RegistryEngineOptions
        {
            RegistryId = "captured",
            PublicRoot = new("https://public.example/registry"),
            AllowCapabilityUpdates = true,
            Model = RegistryModel.Compile(RegistryJson.Parse(
                """{"groups":{"sets":{"singular":"set","resources":{"items":{"singular":"item"}}}}}"""))
        };
        var writer = new RegistryEngine(options, persistence, new PermitPolicy());
        var context = new RegistryOperationContext(new ClaimsPrincipal(new ClaimsIdentity("test")));
        await writer.ExecuteAsync(new(RegistryAction.Patch, RegistryPath.Parse("/capabilities"))
        {
            Metadata = RegistryJson.Parse("""{"pagination":true}""")
        }, context);
        foreach (var path in new[] { firstVersion, secondVersion })
        {
            await using var input = new MemoryStream("projected"u8.ToArray());
            await writer.ExecuteAsync(new(RegistryAction.Replace, RegistryPath.Parse(path))
            {
                Document = input,
                ContentType = "application/octet-stream"
            }, context);
        }
        var captured = await writer.ExecuteAsync(new(RegistryAction.Read, RegistryPath.Parse("/export")), context);
        string? denied = null;
        var (snapshot, _) = await CreateProjectionPublication(registryJson: captured.Metadata!.RootElement.GetRawText(),
            documentVersion: firstVersion, additionalDocumentVersion: secondVersion,
            canReadVersion: pin => pin.Version != denied);
        var backend = new RegistryEngine(options, new ReadOnlyProjectionPersistence(persistence), new PermitPolicy());
        await using var host = await TestHost.StartAsync(hostBackend: backend, publicationSnapshot: snapshot);

        using var first = await host.Client.GetAsync(collection + "?limit=1&inline=item");
        await Assert.That(first.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var firstId = await ReadInlineMemberAsync(first);
        var links = RegistryHttpLink.Parse(first.Headers.GetValues("Link"));
        string Cursor(string relation) => collection + new Uri(first.RequestMessage!.RequestUri!,
            links.Single(link => link.Relations.Contains(relation)).Reference).Query;
        using var second = await host.Client.GetAsync(Cursor("next"));
        await Assert.That(second.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var secondId = await ReadInlineMemberAsync(second);
        await Assert.That(new[] { firstId, secondId }.Order(StringComparer.Ordinal).SequenceEqual(["v1", "v2"]))
            .IsTrue();

        denied = secondId == "v1" ? firstObject : secondObject;
        using var allowedReplay = await host.Client.GetAsync(Cursor("self"));
        await Assert.That(allowedReplay.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(await ReadInlineMemberAsync(allowedReplay)).IsEqualTo(firstId);
        using var deniedReplay = await host.Client.GetAsync(Cursor("next"));
        await Assert.That(deniedReplay.StatusCode).IsEqualTo(HttpStatusCode.Forbidden);
        await Assert.That(deniedReplay.Headers.CacheControl!.NoStore).IsTrue();

        static async Task<string> ReadInlineMemberAsync(HttpResponseMessage response)
        {
            var member = RegistryJson.Parse(await response.Content.ReadAsByteArrayAsync()).RootElement.EnumerateObject().Single();
            await Assert.That(member.Value.GetProperty("itembase64").GetString()).IsEqualTo(Convert.ToBase64String("projected"u8));
            return member.Name;
        }
    }

    [Test]
    public async Task CoreHostWithPublicationModelDoesNotAdvertisePublicationSupport()
    {
        await using var host = await TestHost.StartAsync(
            model: BuiltInRegistryModels.Compile(RegistryModelKind.Publication));

        using var root = await host.Client.GetAsync("/");
        using var collection = await host.Client.GetAsync("/publications");
        using var context = await host.Client.GetAsync(PublicationEndpointRouteBuilderExtensions.ContextPath);

        await Assert.That(root.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(collection.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(root.Headers.GetValues("Link").Single())
            .IsEqualTo("<https://public.example/registry>;rel=xregistry-root");
        await Assert.That(context.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
    }

    [Test]
    public async Task PublicationSnapshotRootLinkRelationTargetsTheContextUrl()
    {
        var snapshot = await CreateOpenedSnapshot();
        await using var host = await TestHost.StartAsync(hostBackend: new TestRegistryHostBackend
        {
            ReadOnly = true,
            ResponseMetadata = RegistryJson.Parse("""{"registryid":"captured"}""")
        },
            publicationSnapshot: snapshot);

        using var response = await host.Client.GetAsync("/");

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(response.Headers.GetValues("Link").Single()).IsEqualTo(
            "<https://public.example/registry>;rel=xregistry-root, " +
            "<https://public.example/registry" + PublicationEndpointRouteBuilderExtensions.ContextPath +
            ">;rel=\"https://xregistry.io/workingdrafts/publication/context\"");
    }

    [Test]
    [Arguments("{}", HttpStatusCode.InternalServerError, true)]
    [Arguments("""{"registryid":"Captured"}""", HttpStatusCode.InternalServerError, true)]
    [Arguments("""{"registryid":"captured","description":"changed"}""", HttpStatusCode.InternalServerError, true)]
    [Arguments("""{"registryid":"captured","description":"retained","setscount":0}""", HttpStatusCode.OK, true)]
    [Arguments("""{"registryid":"captured","description":"changed"}""", HttpStatusCode.InternalServerError, false)]
    [Arguments("""{"registryid":"captured","description":"retained"}""", HttpStatusCode.OK, false)]
    [Arguments("""{"registryid":"captured","description":"retained","xid":"/"}""", HttpStatusCode.OK, false)]
    [Arguments("""{"registryid":"captured","description":"retained","xid":"/sets/g"}""", HttpStatusCode.InternalServerError, false)]
    [Arguments("""{"registryid":"captured","description":"retained","xid":null}""", HttpStatusCode.InternalServerError, false)]
    public async Task PublicationRootDoesNotAdvertiseAMismatchedCapturedRegistry(
        string metadata, HttpStatusCode expected, bool modeled)
    {
        var (snapshot, _) = await CreateProjectionPublication(registryJson: modeled ? """
            {"registryid":"captured","description":"retained","model":{"groups":{"sets":{}}},
             "sets":{"g":{}},"setscount":1}
            """ : """{"registryid":"captured","description":"retained"}""");
        await using var host = await TestHost.StartAsync(hostBackend: new TestRegistryHostBackend
        {
            ReadOnly = true,
            ResponseMetadata = RegistryJson.Parse(metadata)
        }, publicationSnapshot: snapshot);

        using var root = await host.Client.GetAsync("/");
        await Assert.That(root.StatusCode).IsEqualTo(expected);
        await Assert.That(root.Headers.TryGetValues("Link", out var links) &&
            links.Any(link => link.Contains(PublicationHttpContext.Relation, StringComparison.Ordinal)))
            .IsEqualTo(expected == HttpStatusCode.OK);
    }

    [Test]
    [Arguments("""{"g":{"description":"retained"}}""", HttpStatusCode.OK)]
    [Arguments("""{}""", HttpStatusCode.OK)]
    [Arguments("""{"g":{"description":"changed"}}""", HttpStatusCode.InternalServerError)]
    [Arguments("""{"other":{"description":"retained"}}""", HttpStatusCode.InternalServerError)]
    [Arguments("""{"g":{"description":"retained","items":{"item":{"name":"retained item"}}}}""", HttpStatusCode.OK)]
    [Arguments("""{"g":{"description":"retained","items":{"item":{"name":"changed item"}}}}""", HttpStatusCode.InternalServerError)]
    [Arguments("""{"g":{"description":"retained","items":{"other":{}}}}""", HttpStatusCode.InternalServerError)]
    [Arguments("""{"g":{"description":"retained","emptyitems":{}}}""", HttpStatusCode.OK)]
    [Arguments("""{"g":{"description":"retained","emptyitems":{"injected":{}}}}""", HttpStatusCode.InternalServerError)]
    public async Task PublicationRootChecksInlinedGroupMembersAgainstTheCapture(string groups, HttpStatusCode expected)
    {
        var (snapshot, _) = await CreateProjectionPublication(registryJson: """
            {"registryid":"captured","model":{"groups":{"sets":{"resources":{
             "items":{"singular":"item","hasdocument":false},"emptyitems":{"singular":"emptyitem","hasdocument":false}}}}},
             "sets":{"g":{"description":"retained","items":{"item":{"name":"retained item"}}}},"setscount":1}
            """);
        await using var host = await TestHost.StartAsync(hostBackend: new TestRegistryHostBackend
        {
            ReadOnly = true,
            ResponseMetadata = RegistryJson.Parse($$"""{"registryid":"captured","sets":{{groups}} }""")
        }, publicationSnapshot: snapshot);

        using var root = await host.Client.GetAsync("/?inline=sets.items,sets.emptyitems");
        await Assert.That(root.StatusCode).IsEqualTo(expected);
        await Assert.That(root.Headers.TryGetValues("Link", out var links) &&
            links.Any(link => link.Contains(PublicationHttpContext.Relation, StringComparison.Ordinal)))
            .IsEqualTo(expected == HttpStatusCode.OK);
    }

    [Test]
    [Arguments("""{"registryid":"captured","sets":{},"setscount":0}""", HttpStatusCode.OK)]
    [Arguments("""{"registryid":"captured","sets":{},"setscount":1}""", HttpStatusCode.InternalServerError)]
    [Arguments("""{"registryid":"captured","sets":{"g":{"items":{},"itemscount":1}}}""", HttpStatusCode.InternalServerError)]
    [Arguments("""{"registryid":"captured","sets":{"g":{"items":{"r":{"versions":{},"versionscount":1}}}}}""", HttpStatusCode.InternalServerError)]
    public async Task PublicationProjectionChecksCountsOfInlinedCollections(string metadata, HttpStatusCode expected)
    {
        var (snapshot, _) = await CreateProjectionPublication(registryJson: """
            {"registryid":"captured","model":{"groups":{"sets":{"resources":{"items":{"singular":"item","hasdocument":false}}}}},
             "sets":{"g":{"items":{"r":{"versions":{"v1":{}}}}}}}
            """);
        await using var host = await TestHost.StartAsync(hostBackend: new TestRegistryHostBackend
        {
            ReadOnly = true,
            ResponseMetadata = RegistryJson.Parse(metadata)
        }, publicationSnapshot: snapshot);

        using var root = await host.Client.GetAsync("/?inline=sets.items.versions");
        await Assert.That(root.StatusCode).IsEqualTo(expected);
    }

    [Test]
    [Arguments("""{"v1":{"name":"retained version"}}""", HttpStatusCode.OK)]
    [Arguments("""{}""", HttpStatusCode.OK)]
    [Arguments("""{"v1":{"name":"changed version"}}""", HttpStatusCode.InternalServerError)]
    [Arguments("""{"other":{"name":"retained version"}}""", HttpStatusCode.InternalServerError)]
    public async Task PublicationRootChecksInlinedVersionsAgainstTheCapture(string versions, HttpStatusCode expected)
    {
        var (snapshot, _) = await CreateProjectionPublication(registryJson: """
            {"registryid":"captured","model":{"groups":{"sets":{"resources":{"items":{"singular":"item","hasdocument":false}}}}},
             "sets":{"g":{"items":{"item":{"versions":{"v1":{"name":"retained version"}}}}}}}
            """);
        await using var host = await TestHost.StartAsync(hostBackend: new TestRegistryHostBackend
        {
            ReadOnly = true,
            ResponseMetadata = RegistryJson.Parse(
                """{"registryid":"captured","sets":{"g":{"items":{"item":{"versions":""" + versions + "}}}}}")
        }, publicationSnapshot: snapshot);

        using var root = await host.Client.GetAsync("/?inline=sets.items.versions");
        await Assert.That(root.StatusCode).IsEqualTo(expected);
        await Assert.That(root.Headers.TryGetValues("Link", out var links) &&
            links.Any(link => link.Contains(PublicationHttpContext.Relation, StringComparison.Ordinal)))
            .IsEqualTo(expected == HttpStatusCode.OK);
    }

    [Test]
    [Arguments("""{"defaultversionid":"v1","labels":{"source":"retained"}}""", HttpStatusCode.OK)]
    [Arguments("""{"defaultversionid":"v2","labels":{"source":"retained"}}""", HttpStatusCode.InternalServerError)]
    [Arguments("""{"defaultversionid":"v1","labels":{"source":"changed"}}""", HttpStatusCode.InternalServerError)]
    [Arguments("""{"defaultversionid":"v1","labels":{"source":"retained"},"xref":"/sets/g/items/other"}""", HttpStatusCode.InternalServerError)]
    [Arguments("null", HttpStatusCode.InternalServerError)]
    public async Task PublicationRootChecksInlinedResourceMetaAgainstTheCapture(string meta, HttpStatusCode expected)
    {
        var (snapshot, _) = await CreateProjectionPublication(registryJson: """
            {"registryid":"captured","model":{"groups":{"sets":{"resources":{"items":{"singular":"item","hasdocument":false}}}}},
             "sets":{"g":{"items":{"item":{"meta":{"defaultversionid":"v1","labels":{"source":"retained"}},
              "versions":{"v1":{},"v2":{}}}}}}}
            """);
        await using var host = await TestHost.StartAsync(hostBackend: new TestRegistryHostBackend
        {
            ReadOnly = true,
            ResponseMetadata = RegistryJson.Parse(
                """{"registryid":"captured","sets":{"g":{"items":{"item":{"meta":""" + meta + "}}}}}")
        }, publicationSnapshot: snapshot);

        using var root = await host.Client.GetAsync("/?inline=sets.items.meta");
        await Assert.That(root.StatusCode).IsEqualTo(expected);
        await Assert.That(root.Headers.TryGetValues("Link", out var links) &&
            links.Any(link => link.Contains(PublicationHttpContext.Relation, StringComparison.Ordinal)))
            .IsEqualTo(expected == HttpStatusCode.OK);
    }

    [Test]
    [Arguments("""{"xref":"/sets/g/items/target"}""", HttpStatusCode.OK)]
    [Arguments("""{"xref":"/sets/g/items/different"}""", HttpStatusCode.InternalServerError)]
    [Arguments("{}", HttpStatusCode.InternalServerError)]
    public async Task PublicationRootChecksInlinedAliasXrefAgainstTheCapture(string meta, HttpStatusCode expected)
    {
        var (snapshot, _) = await CreateProjectionPublication(registryJson: """
            {"registryid":"captured","model":{"groups":{"sets":{"resources":{"items":{"singular":"item","hasdocument":false}}}}},
             "sets":{"g":{"items":{"alias":{"meta":{"xref":"/sets/g/items/target"}}}}}}
            """);
        await using var host = await TestHost.StartAsync(hostBackend: new TestRegistryHostBackend
        {
            ReadOnly = true,
            ResponseMetadata = RegistryJson.Parse(
                """{"registryid":"captured","sets":{"g":{"items":{"alias":{"meta":""" + meta + "}}}}}")
        }, publicationSnapshot: snapshot);

        using var root = await host.Client.GetAsync("/?inline=sets.items.meta");
        await Assert.That(root.StatusCode).IsEqualTo(expected);
        await Assert.That(root.Headers.TryGetValues("Link", out var links) &&
            links.Any(link => link.Contains(PublicationHttpContext.Relation, StringComparison.Ordinal)))
            .IsEqualTo(expected == HttpStatusCode.OK);
    }

    [Test]
    [Arguments("/sets/g", "{}", HttpStatusCode.OK)]
    [Arguments("/sets/g", """{"setid":"elsewhere"}""", HttpStatusCode.InternalServerError)]
    [Arguments("/sets/missing", "{}", HttpStatusCode.InternalServerError)]
    [Arguments("/sets/g/items/item", "{}", HttpStatusCode.OK)]
    [Arguments("/sets/g/items/item", """{"versionid":"v1"}""", HttpStatusCode.OK)]
    [Arguments("/sets/g/items/item", """{"versionid":"v1","isdefault":false}""", HttpStatusCode.InternalServerError)]
    [Arguments("/sets/g/items/orphan", """{"versionid":"v2"}""", HttpStatusCode.InternalServerError)]
    [Arguments("/sets/g/items/item", """{"itemid":"elsewhere"}""", HttpStatusCode.InternalServerError)]
    [Arguments("/sets/g/items/item/meta", """{"xref":"/sets/g/items/other"}""", HttpStatusCode.InternalServerError)]
    [Arguments("/sets/g/items/item/meta", """{"defaultversionid":"v1"}""", HttpStatusCode.OK)]
    [Arguments("/sets/g/items/missing/meta", "{}", HttpStatusCode.InternalServerError)]
    [Arguments("/sets/g/items/missing", "{}", HttpStatusCode.InternalServerError)]
    [Arguments("/sets/g/items/item/versions/v1", """{"xid":"/sets/g/items/item/versions/%761"}""", HttpStatusCode.OK)]
    [Arguments("/sets/g/items/item/versions/v1", """{"xid":"/sets/g/items/item/versions/v2"}""", HttpStatusCode.InternalServerError)]
    [Arguments("/sets/g/items/item/versions/v1", """{"itemid":"item","versionid":"v1"}""", HttpStatusCode.OK)]
    [Arguments("/sets/g/items/item/versions/v1", """{"isdefault":true}""", HttpStatusCode.OK)]
    [Arguments("/sets/g/items/item/versions/v1", """{"isdefault":false}""", HttpStatusCode.InternalServerError)]
    [Arguments("/sets/g/items/item/versions/v3", """{"isdefault":false}""", HttpStatusCode.OK)]
    [Arguments("/sets/g/items/item/versions/v3", """{"isdefault":true}""", HttpStatusCode.InternalServerError)]
    [Arguments("/sets/g/items/item/versions/v1", """{"versionid":"v2"}""", HttpStatusCode.InternalServerError)]
    [Arguments("/sets/g/items/item/versions/v2", "{}", HttpStatusCode.InternalServerError)]
    public async Task PublicationProjectionRejectsStandaloneEntitiesOutsideTheCapture(
        string path, string metadata, HttpStatusCode expected)
    {
        var (snapshot, _) = await CreateProjectionPublication(registryJson: """
            {"registryid":"captured","model":{"groups":{"sets":{"singular":"set",
             "resources":{"items":{"singular":"item","hasdocument":false}}}}},
             "sets":{"g":{"items":{
              "item":{"meta":{"defaultversionid":"v1"},"versions":{"v1":{},"v3":{}}},
              "orphan":{"meta":{"defaultversionid":"v2"},"versions":{"v1":{}}}}}}}
            """);
        await using var host = await TestHost.StartAsync(hostBackend: new TestRegistryHostBackend
        {
            ReadOnly = true,
            ResponseMetadata = RegistryJson.Parse(metadata)
        }, publicationSnapshot: snapshot);

        using var response = await host.Client.GetAsync(path);
        await Assert.That(response.StatusCode).IsEqualTo(expected);
    }

    [Test]
    [Arguments("/sets/g", "{}", HttpStatusCode.OK)]
    [Arguments("/sets/missing", "{}", HttpStatusCode.InternalServerError)]
    [Arguments("/sets/g/items/item", "{}", HttpStatusCode.InternalServerError)]
    [Arguments("/sets/g/items", """{"item":{}}""", HttpStatusCode.InternalServerError)]
    [Arguments("/sets/g/items", "{}", HttpStatusCode.OK)]
    public async Task PublicationProjectionUsesCapturedMembershipEvenWithoutAModel(
        string path, string metadata, HttpStatusCode expected)
    {
        var (snapshot, _) = await CreateProjectionPublication(registryJson: """{"registryid":"captured","sets":{"g":{}}}""");
        await using var host = await TestHost.StartAsync(hostBackend: new TestRegistryHostBackend
        {
            ReadOnly = true,
            ResponseMetadata = RegistryJson.Parse(metadata)
        }, publicationSnapshot: snapshot);

        using var response = await host.Client.GetAsync(path);
        await Assert.That(response.StatusCode).IsEqualTo(expected);
    }

    [Test]
    [Arguments("""{"g":{}}""", 1, HttpStatusCode.OK)]
    [Arguments("""{"g":{},"other":{}}""", 2, HttpStatusCode.OK)]
    [Arguments("""{"g":{},"other":{}}""", 1, HttpStatusCode.InternalServerError)]
    [Arguments("""{"g":{},"G":{}}""", 2, HttpStatusCode.InternalServerError)]
    [Arguments("""{"g":{},"invalid id":{}}""", 2, HttpStatusCode.InternalServerError)]
    [Arguments("""{"g":{},"other":null}""", 2, HttpStatusCode.InternalServerError)]
    public async Task PublicationProjectionRejectsInvalidCapturedMembersEvenWhenNotReturned(
        string capturedGroups, int capturedCount, HttpStatusCode expected)
    {
        var (snapshot, _) = await CreateProjectionPublication(
            registryJson: $$"""{"registryid":"captured","setscount":{{capturedCount}},"sets":{{capturedGroups}} }""");
        await using var host = await TestHost.StartAsync(hostBackend: new TestRegistryHostBackend
        {
            ReadOnly = true,
            ResponseMetadata = RegistryJson.Parse("""{"g":{}}""")
        }, publicationSnapshot: snapshot);

        using var response = await host.Client.GetAsync("/sets");
        await Assert.That(response.StatusCode).IsEqualTo(expected);
    }

    [Test]
    [Arguments("alias", "v1", "retained", "alias", "version", HttpStatusCode.OK)]
    [Arguments("alias", "v1", "changed", "alias", "version", HttpStatusCode.InternalServerError)]
    [Arguments("alias", "v1", "retained", "target", "version", HttpStatusCode.InternalServerError)]
    [Arguments("alias", "v2", "retained", "alias", "version", HttpStatusCode.InternalServerError)]
    [Arguments("dangling", "v1", "retained", "dangling", "version", HttpStatusCode.InternalServerError)]
    [Arguments("secondhop", "v1", "retained", "secondhop", "version", HttpStatusCode.InternalServerError)]
    [Arguments("alias", "v1", "retained", "alias", "collection", HttpStatusCode.OK)]
    [Arguments("alias", "v1", "changed", "alias", "collection", HttpStatusCode.InternalServerError)]
    [Arguments("alias", "v2", "retained", "alias", "collection", HttpStatusCode.InternalServerError)]
    [Arguments("secondhop", "v1", "retained", "secondhop", "collection", HttpStatusCode.InternalServerError)]
    [Arguments("alias", "v1", "retained", "alias", "inline", HttpStatusCode.OK)]
    [Arguments("alias", "v1", "changed", "alias", "inline", HttpStatusCode.InternalServerError)]
    [Arguments("alias", "v2", "retained", "alias", "inline", HttpStatusCode.InternalServerError)]
    [Arguments("secondhop", "v1", "retained", "secondhop", "inline", HttpStatusCode.InternalServerError)]
    [Arguments("alias", "v1", "retained", "alias", "default", HttpStatusCode.OK)]
    [Arguments("alias", "v1", "changed", "alias", "default", HttpStatusCode.InternalServerError)]
    [Arguments("alias", "v2", "retained", "alias", "default", HttpStatusCode.InternalServerError)]
    [Arguments("secondhop", "v1", "retained", "secondhop", "default", HttpStatusCode.InternalServerError)]
    public async Task PublicationProjectionRequiresAnExactOneHopAliasVersion(
        string alias, string version, string name, string projectedId, string route, HttpStatusCode expected)
    {
        var (snapshot, _) = await CreateProjectionPublication(registryJson: """
            {"registryid":"captured","model":{"groups":{"sets":{"resources":{"items":{"singular":"item","hasdocument":false}}}}},
             "sets":{"g":{"items":{"target":{"meta":{"defaultversionid":"v1"},"versions":{"v1":{
               "name":"retained","itemid":"target","xid":"/sets/g/items/target/versions/v1"}}},
              "alias":{"meta":{"xref":"/sets/g/items/target"}},
              "dangling":{"meta":{"xref":"/sets/g/items/missing"}},
              "secondhop":{"meta":{"xref":"/sets/g/items/alias"}}}}}}
            """);
        var metadata = $$"""{"name":"{{name}}","itemid":"{{projectedId}}","xid":"/sets/g/items/{{alias}}/versions/{{version}}"}""";
        var versions = "{\"" + version + "\":" + metadata + "}";
        await using var host = await TestHost.StartAsync(hostBackend: new TestRegistryHostBackend
        {
            ReadOnly = true,
            ResponseMetadata = RegistryJson.Parse(route switch
            {
                "version" => metadata,
                "collection" => versions,
                "default" => $$"""{"name":"{{name}}","itemid":"{{projectedId}}","versionid":"{{version}}","xid":"/sets/g/items/{{alias}}"}""",
                _ => "{\"versions\":" + versions + "}"
            })
        }, publicationSnapshot: snapshot);

        using var response = await host.Client.GetAsync($"/sets/g/items/{alias}" + (route switch
        {
            "version" => "/versions/" + version,
            "collection" => "/versions",
            "default" => "",
            _ => "?inline=versions"
        }));
        await Assert.That(response.StatusCode).IsEqualTo(expected);
    }

    [Test]
    [Arguments("/model", """{"groups":{},"description":"captured"}""", HttpStatusCode.OK)]
    [Arguments("/model", """{"groups":{},"description":"different"}""", HttpStatusCode.InternalServerError)]
    [Arguments("/modelsource", "{}", HttpStatusCode.OK)]
    [Arguments("/modelsource", """{"groups":{}}""", HttpStatusCode.InternalServerError)]
    [Arguments("/?inline=model", """{"registryid":"captured","model":{"groups":{}}}""", HttpStatusCode.InternalServerError)]
    public async Task PublicationProjectionPreservesRetainedModelRepresentations(
        string path, string metadata, HttpStatusCode expected)
    {
        var (snapshot, _) = await CreateProjectionPublication(registryJson:
            """{"registryid":"captured","model":{"description":"captured","groups":{}},"modelsource":{}}""");
        await using var host = await TestHost.StartAsync(hostBackend: new TestRegistryHostBackend
        {
            ReadOnly = true,
            ResponseMetadata = RegistryJson.Parse(metadata)
        }, publicationSnapshot: snapshot);

        using var response = await host.Client.GetAsync(path);
        await Assert.That(response.StatusCode).IsEqualTo(expected);
        if (expected != HttpStatusCode.OK)
        {
            await Assert.That(response.Headers.TryGetValues("Link", out var links) &&
                links.Any(link => link.Contains(PublicationHttpContext.Relation, StringComparison.Ordinal))).IsFalse();
        }
    }

    [Test]
    [Arguments("""{"v2":{},"v1":{}}""", "", HttpStatusCode.OK)]
    [Arguments("""{"v1":{}}""", "", HttpStatusCode.InternalServerError)]
    [Arguments("""{"V1":{},"v2":{}}""", "", HttpStatusCode.InternalServerError)]
    [Arguments("""{"v1":{},"v2":{},"v3":{}}""", "", HttpStatusCode.InternalServerError)]
    [Arguments("""{"v2":{},"v1":{}}""", ""","versionscount":2""", HttpStatusCode.OK)]
    [Arguments("""{"v2":{},"v1":{}}""", ""","versionscount":1""", HttpStatusCode.InternalServerError)]
    [Arguments("""{"v2":{},"v1":{}}""", ""","meta":{"defaultversionid":"v2"}""", HttpStatusCode.InternalServerError)]
    [Arguments("""{"v1":{"xid":"/sets/g/items/r/versions/%761"},"v2":{}}""", "", HttpStatusCode.OK)]
    [Arguments("""{"v1":{"xid":"/sets/g/items/r/versions/v2"},"v2":{}}""", "", HttpStatusCode.InternalServerError)]
    [Arguments("""{"v1":{"xid":"https://documents.example/v1"},"v2":{}}""", "", HttpStatusCode.InternalServerError)]
    public async Task PublicationExportPreservesCapturedCollectionMembership(
        string versions, string additionalResourceFields, HttpStatusCode expected)
    {
        var (snapshot, _) = await CreateProjectionPublication(registryJson: """
            {"registryid":"captured",
             "model":{"groups":{"sets":{"resources":{"items":{}}},"unused":{"resources":{}}}},
             "sets":{"g":{"items":{"r":{"versions":{"v1":{},"v2":{}}}}}}}
            """);
        await using var host = await TestHost.StartAsync(hostBackend: new TestRegistryHostBackend
        {
            ReadOnly = true,
            ResponseMetadata = RegistryJson.Parse(
                """{"registryid":"captured","sets":{"g":{"items":{"r":{"versions":""" + versions + additionalResourceFields + "}}}}}")
        }, publicationSnapshot: snapshot);

        using var response = await host.Client.GetAsync("/export");
        await Assert.That(response.StatusCode).IsEqualTo(expected);
    }

    [Test]
    [Arguments("", "", HttpStatusCode.OK)]
    [Arguments(""","epoch":42""", "", HttpStatusCode.InternalServerError)]
    [Arguments("", ""","versions":{"v1":{}}""", HttpStatusCode.InternalServerError)]
    public async Task PublicationExportDoesNotExpandAliasTargetState(
        string aliasMetaFields, string aliasResourceFields, HttpStatusCode expected)
    {
        var metadata = """
            {"registryid":"captured","model":{"groups":{"sets":{"resources":{"items":{}}}}},
             "sets":{"g":{"items":{"alias":{"meta":{"xref":"/sets/g/items/target"
            """ + aliasMetaFields + "}" + aliasResourceFields + "}}}}}";
        var (snapshot, _) = await CreateProjectionPublication(registryJson: metadata);
        await using var host = await TestHost.StartAsync(hostBackend: new TestRegistryHostBackend
        {
            ReadOnly = true,
            ResponseMetadata = RegistryJson.Parse(metadata)
        }, publicationSnapshot: snapshot);

        using var response = await host.Client.GetAsync("/export");
        await Assert.That(response.StatusCode).IsEqualTo(expected);
    }

    [Test]
    [Arguments("""{"itembase64":"cHJvamVjdGVk"}""", "projected", HttpStatusCode.OK)]
    [Arguments("{}", "projected", HttpStatusCode.InternalServerError)]
    [Arguments("null", "projected", HttpStatusCode.InternalServerError)]
    [Arguments("""{"itembase64":"ZGlmZmVyZW50"}""", "projected", HttpStatusCode.InternalServerError)]
    [Arguments("""{"itembase64":"cHJv amVjdGVk"}""", "projected", HttpStatusCode.InternalServerError)]
    [Arguments("""{"itembase64":"cHJvamVjdGVk","itemurl":"https://documents.example/item"}""", "projected", HttpStatusCode.InternalServerError)]
    [Arguments("""{"item":{"x":1},"itembase64":"eyJ4IjoxfQ=="}""", """{"x":1}""", HttpStatusCode.InternalServerError)]
    [Arguments("""{"item":{"x":1}}""", """{"x":1}""", HttpStatusCode.OK)]
    [Arguments("""{"item":{"x":1}}""", """{ "x": 1 }""", HttpStatusCode.InternalServerError)]
    [Arguments("""{"item":null}""", "null", HttpStatusCode.InternalServerError)]
    [Arguments("""{"itembase64":"bnVsbA=="}""", "null", HttpStatusCode.OK)]
    [Arguments("""{"item":null}""", "", HttpStatusCode.InternalServerError)]
    [Arguments("""{"item":null,"itembase64":"bnVsbA=="}""", "null", HttpStatusCode.InternalServerError)]
    [Arguments("""{"item":null}""", "null", HttpStatusCode.InternalServerError, "application/*")]
    [Arguments("""{"item":null}""", "null", HttpStatusCode.InternalServerError, "Application/JSON; charset=UTF-8")]
    public async Task PublicationCustomExportVerifiesInlineDocumentBytes(
        string inline, string retained, HttpStatusCode expected, string? contentType = null)
    {
        const string captured = """
            {"registryid":"captured","model":{"groups":{"sets":{"resources":{"items":{"singular":"item"}}}}},
             "sets":{"g":{"items":{"r":{"versions":{"v1":{}}}}}}}
            """;
        var projected = JsonNode.Parse(captured)!.AsObject();
        var versions = projected["sets"]!["g"]!["items"]!["r"]!["versions"]!.AsObject();
        if (inline == "null") { versions.Clear(); }
        if (contentType is not null) { versions["v1"]!["contenttype"] = contentType; }
        var (snapshot, _) = await CreateProjectionPublication(registryJson: projected.ToJsonString(),
            documentVersion: "/sets/g/items/r/versions/v1", documentContent: retained);
        if (inline != "null")
        {
            var version = JsonNode.Parse(inline)!;
            if (contentType is not null) { version["contenttype"] = contentType; }
            versions["v1"] = version;
        }
        await using var host = await TestHost.StartAsync(hostBackend: new TestRegistryHostBackend
        {
            ReadOnly = true,
            ResponseMetadata = RegistryJson.Parse(projected.ToJsonString())
        }, publicationSnapshot: snapshot);

        using var response = await host.Client.GetAsync("/export");
        await Assert.That(response.StatusCode).IsEqualTo(expected);
    }

    [Test]
    [Arguments("version")]
    [Arguments("versions")]
    [Arguments("versions-foreign-member")]
    [Arguments("resource-default")]
    [Arguments("resource-wrong-default")]
    [Arguments("resource-wrong-default-metadata")]
    [Arguments("resource-nested")]
    [Arguments("resources")]
    [Arguments("group")]
    [Arguments("groups")]
    [Arguments("registry")]
    [Arguments("alias-default")]
    [Arguments("alias-version")]
    [Arguments("alias-versions")]
    [Arguments("alias-unknown-version")]
    [Arguments("alias-external-default")]
    [Arguments("alias-external-url")]
    [Arguments("alias-changed-url")]
    [Arguments("alias-unretained-url")]
    [Arguments("version", true)]
    [Arguments("versions", true)]
    public async Task PublicationCustomMetadataReadsVerifyInlineDocumentPolicy(string route, bool malformedType = false)
    {
        const string resource = "/sets/g/items/r";
        const string versions = resource + "/versions";
        const string captured = """
            {"registryid":"captured","model":{"groups":{"sets":{"resources":{"items":{"singular":"item"}}}}},
             "sets":{"g":{"items":{"r":{"meta":{"defaultversionid":"v1"},"versions":{"v1":{}}},
              "alias":{"meta":{"xref":"/sets/g/items/r"}}}}}}
            """;
        var deny = false;
        var graph = JsonNode.Parse(captured)!;
        if (malformedType)
        {
            graph["sets"]!["g"]!["items"]!["r"]!["versions"]!["v1"]!["contenttype"] = "text/*";
        }
        if (route is "alias-external-default" or "alias-external-url" or "alias-changed-url")
        {
            graph["sets"]!["g"]!["items"]!["r"]!["versions"]!["v1"]!["itemurl"] = "https://documents.example/captured";
        }
        var (snapshot, _) = await CreateProjectionPublication(registryJson: graph.ToJsonString(), documentVersion: versions + "/v1",
            canReadVersion: pin => !deny || pin.Version != "/publications/team/objects/document/versions/content");
        var inline = malformedType
            ? """{"itembase64":"cHJvamVjdGVk","contenttype":"text/*"}"""
            : """{"itembase64":"cHJvamVjdGVk"}""";
        var versionMap = """{"v1":""" + inline + "}";
        var resourceView = """{"versions":""" + versionMap + "}";
        var resources = """{"r":""" + resourceView + "}";
        var group = """{"items":""" + resources + "}";
        var groups = """{"g":""" + group + "}";
        var (path, metadata) = route switch
        {
            "version" => (versions + "/v1$details", inline),
            "versions" => (versions, versionMap),
            "versions-foreign-member" => (versions, """{"V1":{}}"""),
            "resource-default" => (resource + "$details", """{"versionid":"v1","itembase64":"cHJvamVjdGVk"}"""),
            "resource-wrong-default" => (resource + "$details", """{"versionid":"v2","itembase64":"cHJvamVjdGVk"}"""),
            "resource-wrong-default-metadata" => (resource + "$details", """{"versionid":"v2"}"""),
            "resource-nested" => (resource + "$details", resourceView),
            "resources" => ("/sets/g/items", resources),
            "group" => ("/sets/g", group),
            "groups" => ("/sets", groups),
            "registry" => ("/", """{"registryid":"captured","sets":""" + groups + "}"),
            "alias-default" or "alias-external-default" =>
                ("/sets/g/items/alias$details", """{"versionid":"v1","itembase64":"cHJvamVjdGVk"}"""),
            "alias-external-url" or "alias-unretained-url" =>
                ("/sets/g/items/alias$details", """{"itemurl":"https://documents.example/captured"}"""),
            "alias-changed-url" =>
                ("/sets/g/items/alias$details", """{"itemurl":"https://documents.example/different"}"""),
            "alias-version" => ("/sets/g/items/alias/versions/v1$details", inline),
            "alias-versions" => ("/sets/g/items/alias/versions", versionMap),
            "alias-unknown-version" => ("/sets/g/items/alias/versions/v2$details", inline),
            _ => throw new ArgumentOutOfRangeException(nameof(route))
        };
        await using var host = await TestHost.StartAsync(hostBackend: new TestRegistryHostBackend
        {
            ReadOnly = true,
            ResponseMetadata = RegistryJson.Parse(metadata)
        }, publicationSnapshot: snapshot);

        using var allowed = await host.Client.GetAsync(path);
        if (malformedType || route is "resource-wrong-default" or "resource-wrong-default-metadata" or "versions-foreign-member" or
            "alias-unknown-version" or "alias-external-default" or "alias-changed-url" or "alias-unretained-url")
        {
            await Assert.That(allowed.StatusCode).IsEqualTo(HttpStatusCode.InternalServerError);
            return;
        }
        await Assert.That(allowed.StatusCode).IsEqualTo(HttpStatusCode.OK);
        deny = true;
        using var forbidden = await host.Client.GetAsync(path);
        await Assert.That(forbidden.StatusCode).IsEqualTo(HttpStatusCode.Forbidden);
    }

    [Test]
    [Arguments("equivalent", HttpStatusCode.OK)]
    [Arguments("changed-attribute", HttpStatusCode.InternalServerError)]
    [Arguments("missing-attribute", HttpStatusCode.InternalServerError)]
    [Arguments("different-default", HttpStatusCode.InternalServerError)]
    [Arguments("matching-default-markers", HttpStatusCode.OK)]
    [Arguments("wrong-default-marker", HttpStatusCode.InternalServerError)]
    [Arguments("matching-ids", HttpStatusCode.OK)]
    [Arguments("wrong-group-id", HttpStatusCode.InternalServerError)]
    [Arguments("wrong-resource-id", HttpStatusCode.InternalServerError)]
    [Arguments("wrong-meta-id", HttpStatusCode.InternalServerError)]
    [Arguments("wrong-version-id", HttpStatusCode.InternalServerError)]
    [Arguments("orphaned-default", HttpStatusCode.InternalServerError)]
    [Arguments("added-default", HttpStatusCode.InternalServerError)]
    [Arguments("added-alias", HttpStatusCode.InternalServerError)]
    [Arguments("wrong-self", HttpStatusCode.InternalServerError)]
    [Arguments("wrong-default-link", HttpStatusCode.InternalServerError)]
    [Arguments("omitted-collection-link", HttpStatusCode.InternalServerError)]
    public async Task PublicationExportPreservesRetainedVersionAttributesAndDefaults(string scenario, HttpStatusCode expected)
    {
        const string captured = """
            {"registryid":"captured","model":{"groups":{"sets":{"singular":"set",
             "resources":{"items":{"singular":"item","hasdocument":false}}},"unused":{}}},
             "sets":{"g":{"items":{"r":{
                "meta":{"defaultversionid":"v1","defaultversionurl":"https://capture.example/versions/v1"},
                "versions":{"v1":{"epoch":1,"labels":{"purpose":"production"}},"v2":{}}
             }}}}}
            """;
        var projected = JsonNode.Parse(captured)!.AsObject();
        var resource = projected["sets"]!["g"]!["items"]!["r"]!;
        if (scenario == "added-default") { resource["meta"] = new JsonObject(); }
        if (scenario == "orphaned-default") { resource["meta"]!["defaultversionid"] = "missing"; }
        var (snapshot, _) = await CreateProjectionPublication(registryJson: projected.ToJsonString());
        var version = resource["versions"]!["v1"]!.AsObject();
        version["epoch"] = JsonNode.Parse("1.0");
        resource["meta"]!["defaultversionurl"] = scenario == "orphaned-default"
            ? "https://capture.example/versions/missing" : "#/sets/g/items/r/versions/v1";
        version["self"] = "#/sets/g/items/r/versions/%76%31";
        switch (scenario)
        {
            case "changed-attribute": version["labels"]!["purpose"] = "testing"; break;
            case "missing-attribute": version.Remove("labels"); break;
            case "different-default": resource["meta"]!["defaultversionid"] = "v2"; break;
            case "matching-default-markers":
                version["isdefault"] = true;
                resource["versions"]!["v2"]!["isdefault"] = false;
                break;
            case "wrong-default-marker": resource["versions"]!["v2"]!["isdefault"] = true; break;
            case "matching-ids":
                projected["sets"]!["g"]!["setid"] = "g";
                resource["itemid"] = "r";
                resource["meta"]!["itemid"] = "r";
                version["itemid"] = "r";
                version["versionid"] = "v1";
                break;
            case "wrong-group-id": projected["sets"]!["g"]!["setid"] = "other"; break;
            case "wrong-resource-id": resource["itemid"] = "other"; break;
            case "wrong-meta-id": resource["meta"]!["itemid"] = "other"; break;
            case "wrong-version-id": version["versionid"] = "v2"; break;
            case "added-default": resource["meta"]!["defaultversionid"] = "v1"; break;
            case "added-alias": resource["meta"]!["xref"] = "/sets/g/items/other"; break;
            case "wrong-self": version["self"] = "#/sets/g/items/r/versions/v2"; break;
            case "wrong-default-link": resource["meta"]!["defaultversionurl"] = "#/sets/g/items/r/versions/v2"; break;
            case "omitted-collection-link": projected["unusedurl"] = "#/unused"; break;
        }
        await using var host = await TestHost.StartAsync(hostBackend: new TestRegistryHostBackend
        {
            ReadOnly = true,
            ResponseMetadata = RegistryJson.Parse(projected.ToJsonString())
        }, publicationSnapshot: snapshot);

        using var response = await host.Client.GetAsync("/export");
        await Assert.That(response.StatusCode).IsEqualTo(expected);
    }

    [Test]
    [Arguments("/", false, true)]
    [Arguments("/", true, false)]
    [Arguments("/model", false, false)]
    public async Task PublicationContextLinkOnlyAdvertisesSuccessfulRootMetadata(string path, bool noContent, bool advertised)
    {
        var snapshot = await CreateOpenedSnapshot();
        await using var host = await TestHost.StartAsync(hostBackend: new TestRegistryHostBackend
        {
            ReadOnly = true,
            ResponsePath = RegistryPath.Parse(path),
            ResponseMetadata = RegistryJson.Parse("""{"registryid":"captured"}"""),
            ResponseKind = noContent ? RegistryResultKind.NoContent : RegistryResultKind.Success
        }, publicationSnapshot: snapshot);
        using var response = await host.Client.GetAsync(path);
        await Assert.That(response.StatusCode).IsEqualTo(noContent ? HttpStatusCode.NoContent : HttpStatusCode.OK);
        await Assert.That(response.Headers.GetValues("Link").Any(link =>
            link.Contains(PublicationHttpContext.Relation, StringComparison.Ordinal))).IsEqualTo(advertised);
    }

    [Test]
    [Arguments("/model", "/")]
    [Arguments("/sets/missing", "/sets/g")]
    [Arguments("/sets/g/items/item/versions/v2$details", "/sets/g/items/item/versions/v1")]
    public async Task PublicationProjectionRejectsMetadataFromADifferentBackendRoute(string requested, string reported)
    {
        var (snapshot, _) = await CreateProjectionPublication(registryJson: """
            {"registryid":"captured","model":{"groups":{"sets":{"resources":{"items":{"singular":"item"}}}}},
             "sets":{"g":{"items":{"item":{"versions":{"v1":{}}}}}}}
            """);
        await using var host = await TestHost.StartAsync(hostBackend: new TestRegistryHostBackend
        {
            ReadOnly = true,
            ResponsePath = RegistryPath.Parse(reported),
            ResponseMetadata = RegistryJson.Parse("""{"registryid":"captured"}""")
        }, publicationSnapshot: snapshot);

        using var response = await host.Client.GetAsync(requested);
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.InternalServerError);
        await Assert.That(response.Headers.TryGetValues("Link", out var links) &&
            links.Any(link => link.Contains(PublicationHttpContext.Relation, StringComparison.Ordinal))).IsFalse();
    }

    [Test]
    public async Task PublicationProjectionLeavesOrdinaryNonRootLinkHeaderUnchanged()
    {
        var snapshot = await CreateOpenedSnapshot();
        await using var host = await TestHost.StartAsync(hostBackend: new TestRegistryHostBackend { ReadOnly = true },
            publicationSnapshot: snapshot);

        using var response = await host.Client.GetAsync("/teams");

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(response.Headers.GetValues("Link").Single())
            .IsEqualTo("<https://public.example/registry>;rel=xregistry-root");
    }

    [Test]
    public async Task SchemaHostSeparatesAuthenticatedReadersAndPublishers()
    {
        var store = new InMemoryRegistryPersistence();
        var engine = new RegistryEngine(new()
        {
            RegistryId = "schemas",
            PublicRoot = new("https://public.example/registry"),
            Model = BuiltInRegistryModels.Compile(RegistryModelKind.Schema)
        }, store, new SchemaPolicy());
        Task<TestHost> Open(string? subject) => TestHost.StartAsync(authenticated: false, hostBackend: engine,
            started: context =>
            {
                if (subject is not null)
                {
                    context.User = new ClaimsPrincipal(new ClaimsIdentity(
                        [new Claim(ClaimTypes.NameIdentifier, subject)], "schema-fixture"));
                }
            });
        const string path = "/schemagroups/g/schemas/s$details";
        await using var publisher = await Open("publisher");
        using var created = await publisher.Client.PutAsync(path,
            Json("""{"format":"JsonSchema/draft-07","schema":{"type":"string"}}"""));
        await Assert.That(created.StatusCode).IsEqualTo(HttpStatusCode.Created);
        using var before = await store.ReadSnapshotAsync();
        foreach (var subject in new string?[] { null, "unassigned", "reader" })
        {
            await using var host = await Open(subject);
            host.Client.DefaultRequestHeaders.Add("x-user", "publisher");
            var denial = subject is null ? HttpStatusCode.Unauthorized : HttpStatusCode.Forbidden;
            using var read = await host.Client.GetAsync(path);
            await Assert.That(read.StatusCode).IsEqualTo(subject == "reader" ? HttpStatusCode.OK : denial);
            if (subject == "reader")
            {
                var entity = RegistryJson.Parse(await read.Content.ReadAsByteArrayAsync()).RootElement;
                await Assert.That(entity.GetProperty("schemaid").GetString()).IsEqualTo("s");
            }
            using var write = await host.Client.PatchAsync(path, Json("""{"description":"denied"}"""));
            await Assert.That(write.StatusCode).IsEqualTo(denial);
        }
        using var after = await store.ReadSnapshotAsync();
        await Assert.That(after.Generation).IsEqualTo(before.Generation);
    }

    private sealed class SchemaPolicy : IRegistryAuthorizationPolicy
    {
        public ValueTask<bool> AuthorizeAsync(ClaimsPrincipal caller, RegistryAccess access, RegistryPath path,
            CancellationToken cancellationToken = default) => new(caller.FindFirst(ClaimTypes.NameIdentifier)?.Value switch
            {
                "publisher" => access is RegistryAccess.Read or RegistryAccess.Create or RegistryAccess.Update,
                "reader" => access == RegistryAccess.Read,
                _ => false
            });
    }

    [Test]
    public async Task KestrelRejectsConcreteAvroIncompatibilityWithoutPublishingTheDocument()
    {
        await using var host = await TestHost.StartAsync(model: BuiltInRegistryModels.Compile(RegistryModelKind.Schema),
            resourceValidator: new BuiltInRegistryResourceValidator());
        using var first = new HttpRequestMessage(HttpMethod.Put, "/schemagroups/g/schemas/s")
        {
            Content = Json("\"int\"")
        };
        first.Headers.TryAddWithoutValidation("xRegistry-format", "Avro/1.11.0");
        using var created = await host.Client.SendAsync(first);
        await Assert.That(created.StatusCode).IsEqualTo(HttpStatusCode.Created);
        await Assert.That(created.Headers.GetValues("xRegistry-formatvalidated").Single()).IsEqualTo("true");
        await Assert.That(created.Headers.Contains("xRegistry-formatvalidatedreason")).IsFalse();
        await Assert.That(created.Headers.Contains("xRegistry-compatibilityvalidated")).IsFalse();
        await Assert.That(created.Headers.Contains("xRegistry-compatibilityvalidatedreason")).IsFalse();
        using var policy = await host.Client.PatchAsync("/schemagroups/g/schemas/s/meta", Json("""{"compatibility":"forward"}"""));
        await Assert.That(policy.StatusCode).IsEqualTo(HttpStatusCode.OK);
        using var next = new HttpRequestMessage(HttpMethod.Post, "/schemagroups/g/schemas/s")
        {
            Content = Json("\"long\"")
        };
        next.Headers.TryAddWithoutValidation("xRegistry-format", "Avro/1.11.0");
        using var rejected = await host.Client.SendAsync(next);
        await Assert.That(rejected.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        await Assert.That(RegistryJson.Parse(await rejected.Content.ReadAsByteArrayAsync()).RootElement.GetProperty("code").GetString())
            .IsEqualTo("compatibility_violation");
        await RegistryErrorContractHttpTests.AssertProblem(rejected, 400, "compatibility_violation", "spec.md",
            "The request would cause one or more Versions of \"/schemagroups/g/schemas/s\" to violate its compatibility rule (forward).",
            "/schemagroups/g/schemas/s", """{"compat":"forward"}""");
        using var unchanged = await host.Client.GetAsync("/schemagroups/g/schemas/s");
        await Assert.That(await unchanged.Content.ReadAsStringAsync()).IsEqualTo("\"int\"");
        await Assert.That(unchanged.Headers.GetValues("xRegistry-versionid").Single()).IsEqualTo("1");
        await Assert.That(unchanged.Headers.GetValues("xRegistry-compatibilityvalidated").Single()).IsEqualTo("true");
        await Assert.That(unchanged.Headers.Contains("xRegistry-compatibilityvalidatedreason")).IsFalse();
    }

    [Test]
    public async Task KestrelDistinguishesInvalidSchemasFromUncheckedUnsupportedFormats()
    {
        await using var host = await TestHost.StartAsync(model: BuiltInRegistryModels.Compile(RegistryModelKind.Schema),
            resourceValidator: new BuiltInRegistryResourceValidator());
        using var uncheckedFormat = await host.Client.PutAsync("/schemagroups/g/schemas/unchecked$details",
            Json("""{"format":"XSD/1.1","schema":"not fetched or interpreted as XSD 1.0","meta":{"compatibility":"full"}}"""));
        await Assert.That(uncheckedFormat.StatusCode).IsEqualTo(HttpStatusCode.Created);
        var metadata = RegistryJson.Parse(await uncheckedFormat.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(metadata.GetProperty("formatvalidated").GetBoolean()).IsFalse();
        await Assert.That(metadata.GetProperty("formatvalidatedreason").GetString()!).Contains("format.unsupported");
        await Assert.That(metadata.GetProperty("compatibilityvalidated").GetBoolean()).IsFalse();
        using var document = await host.Client.GetAsync("/schemagroups/g/schemas/unchecked");
        await Assert.That(document.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(document.Headers.GetValues("xRegistry-formatvalidated").Single()).IsEqualTo("false");
        await Assert.That(document.Headers.GetValues("xRegistry-compatibilityvalidated").Single()).IsEqualTo("false");
        await Assert.That(RegistryHeaderEncoding.Decode(document.Headers.GetValues("xRegistry-formatvalidatedreason").Single()))
            .Contains("format.unsupported");
        await Assert.That(RegistryHeaderEncoding.Decode(document.Headers.GetValues("xRegistry-compatibilityvalidatedreason").Single()))
            .Contains("format has not been validated");
        using var invalid = await host.Client.PutAsync("/schemagroups/g/schemas/invalid$details",
            Json("""{"format":"Avro/1.11.0","schema":{}}"""));
        await Assert.That(invalid.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        var problem = RegistryJson.Parse(await invalid.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(problem.GetProperty("code").GetString()).IsEqualTo("format_violation");
        await RegistryErrorContractHttpTests.AssertProblem(invalid, 400, "format_violation", "spec.md",
            "The request would cause Version \"/schemagroups/g/schemas/invalid/versions/1\" to be non-compliant with its \"format\" (Avro/1.11.0).",
            "/schemagroups/g/schemas/invalid/versions/1", """{"format":"Avro/1.11.0"}""");
        await Assert.That(problem.TryGetProperty("formatvalidated", out _)).IsFalse();
        using var absent = await host.Client.GetAsync("/schemagroups/g/schemas/invalid$details");
        await Assert.That(absent.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
    }

    [Test]
    [Arguments(RegistryModelKind.Endpoint)]
    [Arguments(RegistryModelKind.CloudEvents)]
    public async Task KestrelEnforcesOptedInEndpointUsageWithoutPublishingInvalidPatches(RegistryModelKind kind)
    {
        await using var host = await TestHost.StartAsync(model: BuiltInRegistryModels.Compile(kind));
        using var created = await host.Client.PutAsync("/endpoints/e",
            Json("""{"usage":["subscriber","consumer"],"protocol":"MQTT/5.0"}"""));
        await Assert.That(created.StatusCode).IsEqualTo(HttpStatusCode.Created);
        using var rejected = await host.Client.PatchAsync("/endpoints/e", Json("""{"protocol":"HTTP"}"""));
        await Assert.That(rejected.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        var problem = RegistryJson.Parse(await rejected.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(problem.GetProperty("type").GetString()).IsEqualTo("https://github.com/xregistry/spec/blob/main/core/spec.md#invalid_attribute");
        await Assert.That(problem.GetProperty("code").GetString()).IsEqualTo("invalid_attribute");
        using var get = await host.Client.GetAsync("/endpoints/e");
        var unchanged = RegistryJson.Parse(await get.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(unchanged.GetProperty("protocol").GetString()).IsEqualTo("MQTT/5.0");
        await Assert.That(unchanged.GetProperty("usage").GetArrayLength()).IsEqualTo(2);
        await Assert.That(unchanged.GetProperty("epoch").GetInt32()).IsEqualTo(0);
    }

    [Test]
    public async Task KestrelDoesNotInferEndpointDomainFromACollectionName()
    {
        var model = RegistryModel.Compile(RegistryJson.Parse("""
            {"groups":{"endpoints":{"singular":"endpoint","attributes":{"kind":{"type":"string"}}}}}
            """));
        await using var host = await TestHost.StartAsync(model: model);
        using var response = await host.Client.PutAsync("/endpoints/e", Json("""{"kind":"ordinary-group"}"""));
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Created);
        var metadata = RegistryJson.Parse(await response.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(metadata.GetProperty("kind").GetString()).IsEqualTo("ordinary-group");
        await Assert.That(metadata.TryGetProperty("usage", out _)).IsFalse();
    }

    [Test]
    public async Task KestrelUsesRawStatusHeadersAndConfiguredRootRatherThanHost()
    {
        await using var host = await TestHost.StartAsync();
        using var request = new HttpRequestMessage(HttpMethod.Put, "/teams/g/files/f")
        {
            Content = new ByteArrayContent([0, 255, 123, 0])
        };
        request.Headers.Host = "attacker.invalid";
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        using var created = await host.Client.SendAsync(request);
        await Assert.That(created.StatusCode).IsEqualTo(HttpStatusCode.Created);
        await Assert.That(created.Headers.Location!.AbsoluteUri).IsEqualTo("https://public.example/registry/teams/g/files/f");
        await Assert.That(created.Content.Headers.ContentLocation!.AbsoluteUri)
            .IsEqualTo("https://public.example/registry/teams/g/files/f/versions/1");
        await Assert.That(RegistryHeaderEncoding.Decode(created.Headers.GetValues("xRegistry-self").Single()))
            .IsEqualTo("https://public.example/registry/teams/g/files/f");
        await Assert.That(RegistryHeaderEncoding.Decode(created.Headers.GetValues("xRegistry-detailsurl").Single()))
            .IsEqualTo("https://public.example/registry/teams/g/files/f$details");
        await Assert.That(created.Headers.GetValues("Link").Single()).IsEqualTo("<https://public.example/registry>;rel=xregistry-root");
        await Assert.That(created.Headers.GetValues("xRegistry-versionid").Single()).IsEqualTo("1");
        await Assert.That(Convert.ToBase64String(await created.Content.ReadAsByteArrayAsync())).IsEqualTo("AP97AA==");
        using var metadata = await host.Client.GetAsync("/teams/g/files/f$details");
        await Assert.That(metadata.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var root = RegistryJson.Parse(await metadata.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(root.GetProperty("self").GetString()).IsEqualTo("https://public.example/registry/teams/g/files/f$details");
        await Assert.That(root.GetProperty("fileid").GetString()).IsEqualTo("f");
    }

    [Test]
    [Arguments("GET", false, "f", "f")]
    [Arguments("HEAD", false, "f", "f")]
    [Arguments("GET", true, "f", "f")]
    [Arguments("HEAD", true, "f", "f")]
    [Arguments("GET", false, "item%3A1%40home", "item:1@home")]
    [Arguments("HEAD", false, "item%3A1%40home", "item:1@home")]
    [Arguments("GET", true, "item%3A1%40home", "item:1@home")]
    [Arguments("HEAD", true, "item%3A1%40home", "item:1@home")]
    public async Task DocumentSelfAndDetailsUrlIdentifyDistinctViews(
        string method, bool exactVersion, string escapedId, string resourceId)
    {
        var model = RegistryModel.Compile(RegistryJson.Parse("""
            {"groups":{"teams":{"singular":"team","resources":{
                "files":{"singular":"file","maxversions":2,"attributes":{"rating":{"type":"integer"}}}
            }}}}
            """));
        await using var host = await TestHost.StartAsync(model: model);
        var resourcePath = "/teams/g/files/" + escapedId;
        using var create = new HttpRequestMessage(HttpMethod.Put, resourcePath)
        {
            Content = new ByteArrayContent([1, 2, 3])
        };
        create.Headers.Add("xRegistry-rating", "17");
        using var created = await host.Client.SendAsync(create);
        await Assert.That(created.StatusCode).IsEqualTo(HttpStatusCode.Created);
        await Assert.That(created.Content.Headers.ContentDisposition!.DispositionType).IsEqualTo("attachment");
        await Assert.That(created.Content.Headers.ContentDisposition!.FileName!.Trim('"')).IsEqualTo(resourceId);

        if (exactVersion)
        {
            using var putDefault = new HttpRequestMessage(HttpMethod.Put, resourcePath + "/versions/2")
            {
                Content = new ByteArrayContent([4, 5, 6])
            };
            putDefault.Headers.Add("xRegistry-rating", "99");
            using var newerDefault = await host.Client.SendAsync(putDefault);
            await Assert.That(newerDefault.StatusCode).IsEqualTo(HttpStatusCode.Created);
        }

        var path = resourcePath + (exactVersion ? "/versions/1" : "");
        using var metadata = await host.Client.GetAsync(path + "$details");
        await Assert.That(metadata.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(metadata.Content.Headers.ContentType?.MediaType).IsEqualTo("application/json");
        await Assert.That(metadata.Content.Headers.ContentType?.CharSet).IsEqualTo("utf-8");
        await Assert.That(metadata.Headers.Location).IsNull();
        await Assert.That(metadata.Content.Headers.ContentLocation).IsNull();
        var entity = RegistryJson.Parse(await metadata.Content.ReadAsByteArrayAsync()).RootElement;
        var self = entity.GetProperty("self").GetString();
        await Assert.That(entity.GetProperty("versionid").GetString()).IsEqualTo("1");
        await Assert.That(entity.GetProperty("isdefault").GetBoolean()).IsEqualTo(!exactVersion);
        await Assert.That(entity.GetProperty("rating").GetInt32()).IsEqualTo(17);
        using var request = new HttpRequestMessage(new HttpMethod(method), path);
        using var document = await host.Client.SendAsync(request);
        await Assert.That(document.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(RegistryHeaderEncoding.Decode(document.Headers.GetValues("xRegistry-detailsurl").Single())).IsEqualTo(self);
        var documentUrl = "https://public.example/registry" + path;
        await Assert.That(entity.GetProperty("documenturl").GetString()).IsEqualTo(documentUrl);
        await Assert.That(RegistryHeaderEncoding.Decode(document.Headers.GetValues("xRegistry-self").Single())).IsEqualTo(documentUrl);
        await Assert.That(RegistryHeaderEncoding.Decode(document.Headers.GetValues("xRegistry-documenturl").Single())).IsEqualTo(documentUrl);
        await Assert.That(RegistryHeaderEncoding.Decode(document.Headers.GetValues("xRegistry-fileid").Single()))
            .IsEqualTo(resourceId);
        await Assert.That(RegistryHeaderEncoding.Decode(document.Headers.GetValues("xRegistry-versionid").Single()))
            .IsEqualTo("1");
        await Assert.That(RegistryHeaderEncoding.Decode(document.Headers.GetValues("xRegistry-xid").Single()))
            .IsEqualTo(entity.GetProperty("xid").GetString());
        await Assert.That(document.Headers.GetValues("xRegistry-epoch").Single())
            .IsEqualTo(entity.GetProperty("epoch").GetRawText());
        foreach (var name in new[] { "createdat", "modifiedat", "ancestorid" })
        {
            await Assert.That(RegistryHeaderEncoding.Decode(document.Headers.GetValues("xRegistry-" + name).Single()))
                .IsEqualTo(entity.GetProperty(name).GetString());
        }
        await Assert.That(document.Headers.GetValues("xRegistry-isdefault").Single()).IsEqualTo(exactVersion ? "false" : "true");
        await Assert.That(document.Headers.GetValues("xRegistry-rating").Single()).IsEqualTo("17");
        foreach (var name in new[] { "metaurl", "versionsurl", "versionscount" })
        {
            var present = document.Headers.TryGetValues("xRegistry-" + name, out var values);
            await Assert.That(present).IsEqualTo(!exactVersion);
            if (present)
            {
                var expected = entity.GetProperty(name);
                await Assert.That(RegistryHeaderEncoding.Decode(values!.Single()))
                    .IsEqualTo(name == "versionscount" ? expected.GetRawText() : expected.GetString());
            }
        }
        await Assert.That(self).IsEqualTo("https://public.example/registry" + path + "$details");
        await Assert.That(document.Headers.Location).IsNull();
        await Assert.That(document.Content.Headers.ContentLocation?.AbsoluteUri).IsEqualTo(exactVersion ? null : documentUrl + "/versions/1");
        await Assert.That(document.Content.Headers.ContentDisposition!.DispositionType).IsEqualTo("attachment");
        await Assert.That(document.Content.Headers.ContentDisposition!.FileName!.Trim('"')).IsEqualTo(resourceId);
        await Assert.That(Convert.ToHexString(await document.Content.ReadAsByteArrayAsync()))
            .IsEqualTo(method == "GET" ? "010203" : "");

        if (exactVersion)
        {
            using var meta = await host.Client.GetAsync(resourcePath + "/meta");
            var defaultVersionUrl = RegistryJson.Parse(await meta.Content.ReadAsByteArrayAsync())
                .RootElement.GetProperty("defaultversionurl").GetString();
            await Assert.That(defaultVersionUrl).IsEqualTo("https://public.example/registry" + resourcePath + "/versions/2$details");
        }
    }

    [Test]
    public async Task RawDocumentIfMatchScopesStrongValidatorsToTheRepresentation()
    {
        await using var host = await TestHost.StartAsync(httpOptions: new() { EnableDocumentIfMatch = true });
        const string resource = "/teams/g/files/f";
        const string version = resource + "/versions/1";
        using var initialContent = new ByteArrayContent([1, 2, 3]);
        initialContent.Headers.ContentType = new("text/plain");
        using var created = await host.Client.PutAsync(resource, initialContent);
        await Assert.That(created.StatusCode).IsEqualTo(HttpStatusCode.Created);
        await Assert.That(created.Headers.ETag).IsNull();
        using var initial = await host.Client.GetAsync(version);
        var tag = initial.Headers.ETag ?? throw new InvalidOperationException("The raw response must have an ETag.");
        await Assert.That(tag.IsWeak).IsFalse();
        await Assert.That(initial.Headers.CacheControl!.NoTransform).IsTrue();
        await Assert.That(initial.Headers.CacheControl!.NoStore).IsTrue();

        using var matched = await SendAsync(HttpMethod.Get, version, tag.ToString());
        await Assert.That(matched.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(matched.Headers.ETag?.ToString()).IsEqualTo(tag.ToString());
        await Assert.That(Convert.ToHexString(await matched.Content.ReadAsByteArrayAsync())).IsEqualTo("010203");
        using var head = await SendAsync(HttpMethod.Head, version, tag.ToString());
        await Assert.That(head.Headers.ETag?.ToString()).IsEqualTo(tag.ToString());
        await Assert.That(await head.Content.ReadAsByteArrayAsync()).IsEmpty();

        using var weak = await SendAsync(HttpMethod.Get, version, "W/" + tag);
        await Assert.That(weak.StatusCode).IsEqualTo(HttpStatusCode.PreconditionFailed);
        using var wrongRepresentation = await SendAsync(HttpMethod.Get, resource, tag.ToString());
        await Assert.That(wrongRepresentation.StatusCode).IsEqualTo(HttpStatusCode.PreconditionFailed);
        using var wildcard = await SendAsync(HttpMethod.Get, version, "*");
        await Assert.That(wildcard.StatusCode).IsEqualTo(HttpStatusCode.OK);
        using var malformed = await SendAsync(HttpMethod.Get, version, tag + ", unquoted");
        await Assert.That(malformed.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        using var mixedWildcard = await SendAsync(HttpMethod.Get, version, "*, " + tag);
        await Assert.That(mixedWildcard.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);

        using var replacement = new ByteArrayContent([1, 2, 3]);
        replacement.Headers.ContentType = new("application/octet-stream");
        using var updated = await host.Client.PutAsync(version, replacement);
        await Assert.That(updated.StatusCode).IsEqualTo(HttpStatusCode.OK);
        using var stale = await SendAsync(HttpMethod.Get, version, tag.ToString());
        await Assert.That(stale.StatusCode).IsEqualTo(HttpStatusCode.PreconditionFailed);
        using var problem = await System.Text.Json.JsonDocument.ParseAsync(await stale.Content.ReadAsStreamAsync());
        await Assert.That(problem.RootElement.GetProperty("code").GetString()).IsEqualTo("document_precondition_failed");
        using var changed = await host.Client.GetAsync(version);
        await Assert.That(changed.Headers.ETag?.ToString()).IsNotEqualTo(tag.ToString());

        async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, string value)
        {
            using var request = new HttpRequestMessage(method, path);
            request.Headers.TryAddWithoutValidation("If-Match", value);
            return await host.Client.SendAsync(request);
        }
    }

    [Test]
    public async Task FederationConditionalReadRejectsAnExactVersionChangedByTheRealHttpHost()
    {
        await using var host = await TestHost.StartAsync(useBoundPublicRoot: true,
            httpOptions: new() { EnableDocumentIfMatch = true, ReserveResponseTransactionIds = true });
        const string resource = "/teams/g/files/f";
        const string version = resource + "/versions/1";
        using var created = await host.Client.PutAsync(resource, new ByteArrayContent([1, 2, 3]));
        await Assert.That(created.StatusCode).IsEqualTo(HttpStatusCode.Created);

        using var source = await HttpFederationReadSource.OpenAsync(host.Client.BaseAddress!,
            new() { AllowLoopbackHttp = true });
        var exact = new FederationReadRequest(FederationOperation.Document, version);
        var original = await source.ReadAsync(exact);
        var initialTag = RawObservation().ETag ?? throw new InvalidOperationException("Expected a raw Document ETag.");
        await Assert.That(await ReadHexAsync(original)).IsEqualTo("010203");
        var firstMatch = await source.ReadDocumentIfMatchAsync(version, initialTag);
        await Assert.That(await ReadHexAsync(firstMatch)).IsEqualTo("010203");
        await Assert.That(RawObservation().SelectedXid).IsEqualTo(version);
        await Assert.That(RawObservation().ETag).IsEqualTo(initialTag);

        using var updated = await host.Client.PutAsync(version, new ByteArrayContent([4, 5, 6]));
        await Assert.That(updated.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var observations = source.Observations.Count;
        var failure = await Assert.That(async () => await source.ReadDocumentIfMatchAsync(version, initialTag))
            .Throws<FederationException>();
        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
        await Assert.That(failure.HttpStatusCode).IsEqualTo(412);
        await Assert.That(failure.HttpProblemDetails.GetProperty("code").GetString()).IsEqualTo("document_precondition_failed");
        await Assert.That(failure.HttpTransactionId).IsNotNull();
        await Assert.That(source.Observations.Count).IsEqualTo(observations + 2);
        await Assert.That(source.Observations[^1].TransactionId).IsEqualTo(failure.HttpTransactionId);
        await Assert.That(await ReadHexAsync(original)).IsEqualTo("010203");

        var current = await source.ReadAsync(exact);
        var changedTag = RawObservation().ETag ?? throw new InvalidOperationException("Expected a replacement raw Document ETag.");
        await Assert.That(changedTag).IsNotEqualTo(initialTag);
        await Assert.That(await ReadHexAsync(current)).IsEqualTo("040506");
        await Assert.That(await ReadHexAsync(await source.ReadDocumentIfMatchAsync(version, changedTag))).IsEqualTo("040506");
        await Assert.That(source.Context.IsImmutable).IsFalse();

        HttpFederationObservation RawObservation() => source.Observations.Last(entry => entry.RequestUri.AbsolutePath == version);

        static async Task<string> ReadHexAsync(FederationReadResult result)
        {
            using var input = result.Document!.OpenRead();
            using var output = new MemoryStream();
            await input.CopyToAsync(output);
            return Convert.ToHexString(output.ToArray());
        }
    }

    [Test]
    public async Task FederationExportReadsTheRealCoreInlineDocumentView()
    {
        await using var host = await TestHost.StartAsync(useBoundPublicRoot: true);
        const string resource = "/teams/g/files/f";
        using var created = await host.Client.PutAsync(resource, new ByteArrayContent([1, 2, 3]));
        await Assert.That(created.StatusCode).IsEqualTo(HttpStatusCode.Created);

        using var nativeExport = await host.Client.GetAsync("/export");
        using var inline = await host.Client.GetAsync("/$doc?inline=*,capabilities,modelsource");
        await Assert.That(nativeExport.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(inline.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var exportBody = System.Text.Json.Nodes.JsonNode.Parse(await nativeExport.Content.ReadAsStringAsync());
        var inlineBody = System.Text.Json.Nodes.JsonNode.Parse(await inline.Content.ReadAsStringAsync());
        await Assert.That(System.Text.Json.Nodes.JsonNode.DeepEquals(exportBody, inlineBody)).IsTrue();

        using var source = await HttpFederationReadSource.OpenAsync(host.Client.BaseAddress!,
            new() { AllowLoopbackHttp = true });
        var before = source.Observations.Count;
        var result = await source.ReadExportAsync();
        await Assert.That(source.Observations.Count).IsEqualTo(before + 1);
        await Assert.That(source.Observations[^1].RequestUri.AbsolutePath).IsEqualTo("/export");
        await Assert.That(source.Context.IsImmutable).IsFalse();
        var entity = result.Metadata.GetProperty("entity");
        await Assert.That(entity.GetProperty("self").GetString()).IsEqualTo("#/entity");
        var file = entity.GetProperty("teams").GetProperty("g").GetProperty("files").GetProperty("f");
        await Assert.That(file.GetProperty("self").GetString()).IsEqualTo("#/entity" + resource);
        var version = file.GetProperty("versions").GetProperty("1");
        await Assert.That(version.GetProperty("self").GetString()).IsEqualTo("#/entity" + resource + "/versions/1");
        await Assert.That(version.GetProperty("xid").GetString()).IsEqualTo(resource + "/versions/1");
    }

    [Test]
    public async Task RawDocumentIfMatchDoesNotExposeAValidatorBeforeAuthorization()
    {
        var backend = new TestRegistryHostBackend { DenyAuthorization = true };
        await using var host = await TestHost.StartAsync(hostBackend: backend,
            httpOptions: new() { EnableDocumentIfMatch = true });
        using var request = new HttpRequestMessage(HttpMethod.Get, "/teams/g/files/f/versions/1");
        request.Headers.TryAddWithoutValidation("If-Match", "*");
        using var response = await host.Client.SendAsync(request);
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Forbidden);
        await Assert.That(response.Headers.ETag).IsNull();
        await Assert.That(backend.ExecutionCount).IsEqualTo(0);
    }

    [Test]
    public async Task NewVersionLocationsMatchMetadataAndUpdatesDoNotCreateLocations()
    {
        await using var host = await TestHost.StartAsync();
        using var resource = await host.Client.PutAsync("/teams/g/files/f", new ByteArrayContent([1]));
        await Assert.That(resource.StatusCode).IsEqualTo(HttpStatusCode.Created);
        using var created = await host.Client.PutAsync("/teams/g/files/f/versions/2", new ByteArrayContent([2]));
        await Assert.That(created.StatusCode).IsEqualTo(HttpStatusCode.Created);
        using var metadata = await host.Client.GetAsync("/teams/g/files/f/versions/2$details");
        var self = RegistryJson.Parse(await metadata.Content.ReadAsByteArrayAsync()).RootElement.GetProperty("self").GetString();
        await Assert.That(self).IsEqualTo("https://public.example/registry/teams/g/files/f/versions/2$details");
        const string documentUrl = "https://public.example/registry/teams/g/files/f/versions/2";
        await Assert.That(created.Headers.Location!.AbsoluteUri).IsEqualTo(documentUrl);
        await Assert.That(created.Content.Headers.ContentLocation!.AbsoluteUri).IsEqualTo(documentUrl);
        await Assert.That(RegistryHeaderEncoding.Decode(created.Headers.GetValues("xRegistry-self").Single())).IsEqualTo(documentUrl);
        await Assert.That(created.Content.Headers.ContentDisposition!.FileName!.Trim('"')).IsEqualTo("f");

        using var updated = await host.Client.PutAsync("/teams/g/files/f/versions/2", new ByteArrayContent([3]));
        await Assert.That(updated.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(updated.Headers.Location).IsNull();
        await Assert.That(updated.Content.Headers.ContentLocation).IsNull();
        await Assert.That(updated.Content.Headers.ContentDisposition!.FileName!.Trim('"')).IsEqualTo("f");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task BackdatedWritePrunedBeforeRenderingReturnsOkWithoutLocators(bool post)
    {
        var model = RegistryModel.Compile(RegistryJson.Parse("""
            {"groups":{"teams":{"singular":"team","resources":{"notes":{
              "singular":"note","hasdocument":false,"versionmode":"createdat","maxversions":1,"singleversionroot":true
            }}}}}
            """));
        await using var host = await TestHost.StartAsync(model: model);
        const string resource = "/teams/g/notes/n";
        const string candidate = resource + "/versions/old";
        using var seed = await host.Client.PutAsync(resource + "/versions/current", Json("""{"createdat":"2025-01-01T00:00:00Z"}"""));
        await Assert.That(seed.StatusCode).IsEqualTo(HttpStatusCode.Created);
        using var request = new HttpRequestMessage(post ? HttpMethod.Post : HttpMethod.Put, post ? resource : candidate)
        {
            Content = Json("""{"versionid":"old","createdat":"2000-01-01T00:00:00Z"}""")
        };
        using var write = await host.Client.SendAsync(request);
        await Assert.That(write.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(write.Headers.Location).IsNull();
        await Assert.That(write.Content.Headers.ContentLocation).IsNull();
        await Assert.That(await write.Content.ReadAsByteArrayAsync()).IsEmpty();
        using var absent = await host.Client.GetAsync(candidate);
        await Assert.That(absent.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        var retained = RegistryJson.Parse(await host.Client.GetByteArrayAsync(resource + "/versions")).RootElement;
        await Assert.That(retained.EnumerateObject().Single().Name).IsEqualTo("current");
        using var deleted = await host.Client.DeleteAsync(resource + "/versions/current");
        await Assert.That(deleted.StatusCode).IsEqualTo(HttpStatusCode.NoContent);
    }

    [Test]
    [Arguments(true, false)]
    [Arguments(false, false)]
    [Arguments(true, true)]
    [Arguments(false, true)]
    public async Task ResourceMetadataPatchOmitsContentLocationRegardlessOfRetention(bool survives, bool singleVersion)
    {
        var model = RegistryModel.Compile(RegistryJson.Parse("""
            {"groups":{"teams":{"singular":"team","resources":{"files":{
                "singular":"file","versionmode":"semver","singleversionroot":true,"maxversions":LIMIT
            }}}}}
            """.Replace("LIMIT", singleVersion ? "1" : "2", StringComparison.Ordinal)));
        await using var host = await TestHost.StartAsync(model: model);
        const string resource = "/teams/g/files/f";
        const string versions = resource + "/versions/";
        using var seed = await host.Client.PutAsync(resource + "$details",
            Json(singleVersion ? """{"versions":{"9.0.0":{"name":"default"}}}""" :
                """{"versions":{"8.0.0":{"name":"existing"},"9.0.0":{"name":"default"}}}"""));
        await Assert.That(seed.StatusCode).IsEqualTo(HttpStatusCode.Created).Because(await seed.Content.ReadAsStringAsync());

        var earlierInRequest = survives ? "10.0.0" : "1.0.0";
        using var patch = await host.Client.PatchAsync(resource + "$details", Json($$"""
            {"versions":{"{{earlierInRequest}}":{"name":"candidate"},"2.0.0":{"name":"pruned"} } }
            """));
        await Assert.That(patch.StatusCode).IsEqualTo(HttpStatusCode.OK).Because(await patch.Content.ReadAsStringAsync());
        using var pruned = await host.Client.GetAsync(versions + "2.0.0$details");
        await Assert.That(pruned.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        using var candidate = await host.Client.GetAsync(versions + earlierInRequest + "$details");
        await Assert.That(candidate.StatusCode).IsEqualTo(survives ? HttpStatusCode.OK : HttpStatusCode.NotFound);
        await Assert.That(patch.Content.Headers.ContentLocation).IsNull();
        using var priorDefault = await host.Client.GetAsync(versions + "9.0.0$details");
        await Assert.That(priorDefault.StatusCode).IsEqualTo(singleVersion && survives ? HttpStatusCode.NotFound : HttpStatusCode.OK);
        using var meta = await host.Client.GetAsync(resource + "/meta");
        await Assert.That(meta.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var metadataAfterPatch = RegistryJson.Parse(await meta.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(metadataAfterPatch.GetProperty("defaultversionid").GetString()).IsEqualTo(survives ? "10.0.0" : "9.0.0");
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task ResourcePostReturnsCreatedLocationOnlyForNewDocumentVersions(bool metadata, bool existingResource)
    {
        await using var host = await TestHost.StartAsync();
        if (existingResource)
        {
            using var seed = await host.Client.PutAsync("/teams/g/files/f", new ByteArrayContent([1]));
            await Assert.That(seed.StatusCode).IsEqualTo(HttpStatusCode.Created);
        }

        var versionSelf = "https://public.example/registry/teams/g/files/f/versions/v3" + (metadata ? "$details" : "");
        for (var update = 0; update < 2; update++)
        {
            var name = update == 0 ? "first" : "second";
            using var post = new HttpRequestMessage(HttpMethod.Post, "/teams/g/files/f" + (metadata ? "$details" : ""))
            {
                Content = metadata
                    ? Json(update == 0
                        ? """{"versionid":"v3","name":"first","description":"remove on replacement"}"""
                        : """{"versionid":"v3","name":"second","versionscount":999,"versionsurl":{"invalid":true}}""")
                    : new ByteArrayContent([(byte)(4 + update)])
            };
            if (!metadata) { post.Headers.TryAddWithoutValidation("xRegistry-versionid", "v3"); }
            using var response = await host.Client.SendAsync(post);
            var created = !metadata && update == 0;
            await Assert.That(response.StatusCode).IsEqualTo(created ? HttpStatusCode.Created : HttpStatusCode.OK)
                .Because(await response.Content.ReadAsStringAsync());
            await Assert.That(response.Headers.Location?.AbsoluteUri).IsEqualTo(created ? versionSelf : null);
            if (update == 0)
            {
                await Assert.That(response.Content.Headers.ContentLocation!.AbsoluteUri).IsEqualTo(versionSelf);
            }
            else
            {
                await Assert.That(response.Content.Headers.ContentLocation).IsNull();
            }
            if (metadata)
            {
                await Assert.That(response.Content.Headers.ContentType?.MediaType).IsEqualTo("application/json");
                await Assert.That(response.Content.Headers.ContentType?.CharSet).IsEqualTo("utf-8");
                var entity = RegistryJson.Parse(await response.Content.ReadAsByteArrayAsync()).RootElement;
                await Assert.That(entity.GetProperty("versionid").GetString()).IsEqualTo("v3");
                await Assert.That(entity.GetProperty("self").GetString()).IsEqualTo(versionSelf);
                await Assert.That(entity.GetProperty("name").GetString()).IsEqualTo(name);
                if (update == 0)
                {
                    await Assert.That(entity.GetProperty("description").GetString()).IsEqualTo("remove on replacement");
                }
                else
                {
                    await Assert.That(entity.TryGetProperty("description", out _)).IsFalse();
                    using var received = await host.Client.GetAsync("/teams/g/files/f$details");
                    await Assert.That(received.StatusCode).IsEqualTo(HttpStatusCode.OK);
                    var resource = RegistryJson.Parse(await received.Content.ReadAsByteArrayAsync()).RootElement;
                    await Assert.That(resource.GetProperty("versionscount").GetInt32()).IsEqualTo(existingResource ? 2 : 1);
                    await Assert.That(resource.GetProperty("versionsurl").GetString())
                        .IsEqualTo("https://public.example/registry/teams/g/files/f/versions");
                }
            }
            else
            {
                await Assert.That(response.Headers.GetValues("xRegistry-versionid").Single()).IsEqualTo("v3");
                await Assert.That(RegistryHeaderEncoding.Decode(response.Headers.GetValues("xRegistry-self").Single()))
                    .IsEqualTo(versionSelf);
                await Assert.That(response.Content.Headers.ContentDisposition!.DispositionType).IsEqualTo("attachment");
                await Assert.That(response.Content.Headers.ContentDisposition!.FileName!.Trim('"')).IsEqualTo("f");
                await Assert.That(Convert.ToHexString(await response.Content.ReadAsByteArrayAsync()))
                    .IsEqualTo(update == 0 ? "04" : "05");
            }
        }

        using var idless = new HttpRequestMessage(HttpMethod.Post, "/teams/g/files/f" + (metadata ? "$details" : ""))
        {
            Content = metadata ? Json("""{"name":"allocated"}""") : new ByteArrayContent([6])
        };
        using var allocated = await host.Client.SendAsync(idless);
        await Assert.That(allocated.StatusCode).IsEqualTo(metadata ? HttpStatusCode.OK : HttpStatusCode.Created).Because(await allocated.Content.ReadAsStringAsync());
        var allocatedId = metadata
            ? RegistryJson.Parse(await allocated.Content.ReadAsByteArrayAsync()).RootElement.GetProperty("versionid").GetString()!
            : RegistryHeaderEncoding.Decode(allocated.Headers.GetValues("xRegistry-versionid").Single());
        await Assert.That(allocatedId).IsNotEqualTo("v3");
        var allocatedPath = "/teams/g/files/f/versions/" + Uri.EscapeDataString(allocatedId);
        await Assert.That(allocated.Content.Headers.ContentLocation?.AbsoluteUri)
            .IsEqualTo("https://public.example/registry" + allocatedPath + (metadata ? "$details" : ""));
        using var stored = await host.Client.GetAsync(allocatedPath + (metadata ? "$details" : ""));
        await Assert.That(stored.StatusCode).IsEqualTo(HttpStatusCode.OK);
        if (metadata)
        {
            var value = RegistryJson.Parse(await stored.Content.ReadAsByteArrayAsync()).RootElement;
            await Assert.That(value.GetProperty("versionid").GetString()).IsEqualTo(allocatedId);
            await Assert.That(value.GetProperty("name").GetString()).IsEqualTo("allocated");
        }
        else
        {
            await Assert.That(Convert.ToHexString(await stored.Content.ReadAsByteArrayAsync())).IsEqualTo("06");
        }
    }

    [Test]
    public async Task KestrelHostsAnApplicationOwnedRegistryBackend()
    {
        var backend = new TestRegistryHostBackend();
        await using var host = await TestHost.StartAsync(hostBackend: backend);
        using var response = await host.Client.GetAsync("/");
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(RegistryJson.Parse(await response.Content.ReadAsByteArrayAsync()).RootElement
            .GetProperty("backend").GetBoolean()).IsTrue();
        await Assert.That(backend.AuthorizationCount).IsEqualTo(2);
        await Assert.That(backend.DescriptionCount).IsEqualTo(1);
        await Assert.That(backend.ExecutionCount).IsEqualTo(1);
        await Assert.That(backend.ResponsePreparationCount).IsEqualTo(1);
    }

    [Test]
    [Arguments("north,west", "north%2Cwest")]
    [Arguments("Euro \u20ac%", "Euro%20%E2%82%AC%25")]
    public async Task CustomBackendCorrelationHeaderEncodesItsInteractionId(string correlation, string wire)
    {
        var backend = new TestRegistryHostBackend { ResponseCorrelationId = correlation };
        await using var host = await TestHost.StartAsync(hostBackend: backend);
        using var response = await host.Client.GetAsync("/");

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(response.Headers.GetValues("xRegistry-txid").Single()).IsEqualTo(wire);
        await Assert.That(response.Headers.Contains("xRegistry-xregcorrelationid")).IsFalse();
        await Assert.That(RegistryHeaderEncoding.Decode(wire)).IsEqualTo(correlation);
        await Assert.That(backend.Published).IsTrue();
    }

    [Test]
    public async Task InvalidCorrelationUnicodePreventsCustomBackendPublication()
    {
        var backend = new TestRegistryHostBackend
        {
            AllowedActions = [RegistryAction.Replace],
            ResponseCorrelationId = "\uD800"
        };
        await using var host = await TestHost.StartAsync(hostBackend: backend);
        using var response = await host.Client.PutAsync("/custom", Json("{}"));

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        await Assert.That(RegistryJson.Parse(await response.Content.ReadAsByteArrayAsync()).RootElement
            .GetProperty("code").GetString()).IsEqualTo("header_error");
        await Assert.That(response.Headers.Contains("xRegistry-xregcorrelationid")).IsFalse();
        await Assert.That(backend.ExecutionCount).IsEqualTo(1);
        await Assert.That(backend.ResponsePreparationCount).IsZero();
        await Assert.That(backend.Published).IsFalse();
    }

    [Test]
    public async Task CorrelationHeaderByteLimitPreventsCustomBackendPublication()
    {
        var backend = new TestRegistryHostBackend
        {
            AllowedActions = [RegistryAction.Replace],
            Limits = new() { MaxHeaderBytes = 4096 },
            ResponseCorrelationId = new string(',', 1366)
        };
        await using var host = await TestHost.StartAsync(hostBackend: backend);
        using var response = await host.Client.PutAsync("/custom", Json("{}"));

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.NotAcceptable);
        await Assert.That(RegistryJson.Parse(await response.Content.ReadAsByteArrayAsync()).RootElement
            .GetProperty("code").GetString()).IsEqualTo("too_large");
        await Assert.That(response.Headers.Contains("xRegistry-xregcorrelationid")).IsFalse();
        await Assert.That(backend.ExecutionCount).IsEqualTo(1);
        await Assert.That(backend.ResponsePreparationCount).IsZero();
        await Assert.That(backend.Published).IsFalse();
    }

    [Test]
    public async Task CustomBackendDoesNotPublishWhenResponsePreparationFails()
    {
        var backend = new TestRegistryHostBackend
        {
            AllowedActions = [RegistryAction.Replace],
            Limits = new() { MaxResponseBytes = 1 },
            ResponseMetadata = RegistryJson.Parse("""{"response":"exceeds budget"}""")
        };
        await using var host = await TestHost.StartAsync(hostBackend: backend);
        using var response = await host.Client.PutAsync("/custom", Json("{}"));
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.NotAcceptable);
        await Assert.That(RegistryJson.Parse(await response.Content.ReadAsByteArrayAsync()).RootElement
            .GetProperty("code").GetString()).IsEqualTo("too_large");
        await Assert.That(backend.ExecutionCount).IsEqualTo(1);
        await Assert.That(backend.ResponsePreparationCount).IsZero();
        await Assert.That(backend.Published).IsFalse();
    }

    [Test]
    public async Task RequestScopeIsSharedAcrossBackendPhasesAndDisposedAfterResponsePreparation()
    {
        var backend = new TestRegistryHostBackend();
        var scope = new TestRequestScope(new ClaimsPrincipal(
            new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "scoped-caller")], "test")));
        var factoryCalls = 0;
        await using var host = await TestHost.StartAsync(hostBackend: backend, httpOptions: new RegistryHttpOptions
        {
            RequestScopeFactory = (_, cancellationToken) =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                factoryCalls++;
                return ValueTask.FromResult<IRegistryRequestScope>(scope);
            }
        });

        using var response = await host.Client.GetAsync("/");

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(factoryCalls).IsEqualTo(1);
        await Assert.That(scope.DisposeCount).IsEqualTo(1);
        await Assert.That(backend.RequestScopes).IsNotEmpty();
        await Assert.That(backend.RequestScopes.All(observed => ReferenceEquals(observed, scope))).IsTrue();
        await Assert.That(scope.Caller.FindFirst(ClaimTypes.NameIdentifier)!.Value).IsEqualTo("scoped-caller");
    }

    [Test]
    public async Task RequestScopeAuthorizationFailureIsAnUnauthorizedProblem()
    {
        var backend = new TestRegistryHostBackend();
        await using var host = await TestHost.StartAsync(hostBackend: backend, httpOptions: new RegistryHttpOptions
        {
            RequestScopeFactory = (_, _) =>
                ValueTask.FromException<IRegistryRequestScope>(new UnauthorizedAccessException())
        });

        using var response = await host.Client.GetAsync("/");
        var problem = RegistryJson.Parse(await response.Content.ReadAsByteArrayAsync()).RootElement;

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);
        await Assert.That(problem.GetProperty("code").GetString()).IsEqualTo("unauthorized");
        await Assert.That(problem.GetProperty("type").GetString()).IsEqualTo("urn:xregistry-dotnet:problem:unauthorized");
        await Assert.That(problem.GetProperty("subject").GetString()).IsEqualTo("/");
        await Assert.That(problem.GetProperty("title").GetString()).IsEqualTo("Authentication is required for: /.");
        await Assert.That(problem.GetProperty("detail").GetString()).IsEqualTo("The caller is not authorized to acquire this Registry request scope.");
        await Assert.That(backend.DescriptionCount).IsZero();
        await Assert.That(backend.ExecutionCount).IsZero();
    }

    [Test]
    public async Task RequestScopeIsDisposedWhenBackendAuthorizationRejectsTheRequest()
    {
        var backend = new TestRegistryHostBackend
        {
            AuthorizationFailure = new UnauthorizedAccessException()
        };
        var scope = new TestRequestScope(new ClaimsPrincipal(new ClaimsIdentity("test")));
        await using var host = await TestHost.StartAsync(hostBackend: backend, httpOptions: new RegistryHttpOptions
        {
            RequestScopeFactory = (_, _) => ValueTask.FromResult<IRegistryRequestScope>(scope)
        });

        using var response = await host.Client.GetAsync("/");

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.InternalServerError);
        var problem = RegistryJson.Parse(await response.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(problem.GetProperty("code").GetString()).IsEqualTo("server_error");
        await Assert.That(problem.GetProperty("detail").GetString())
            .DoesNotContain("acquire this Registry request scope");
        await Assert.That(backend.ExecutionCount).IsZero();
        await Assert.That(scope.DisposeCount).IsEqualTo(1);
    }

    [Test]
    public async Task RequestScopeDisposalFailureDoesNotSuppressPreparedResponseOrDisposeTwice()
    {
        var backend = new TestRegistryHostBackend();
        var scope = new TestRequestScope(new ClaimsPrincipal(new ClaimsIdentity("test")),
            new TimeoutException("Injected cleanup failure."));
        await using var host = await TestHost.StartAsync(hostBackend: backend, httpOptions: new RegistryHttpOptions
        {
            RequestScopeFactory = (_, _) => ValueTask.FromResult<IRegistryRequestScope>(scope)
        });

        using var response = await host.Client.GetAsync("/");

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(backend.ResponsePreparationCount).IsEqualTo(1);
        await Assert.That(scope.DisposeCount).IsEqualTo(1);
    }

    [Test]
    [Arguments("GET", "/", 200)]
    [Arguments("HEAD", "/", 200)]
    [Arguments("GET", "/.xregistry", 200)]
    [Arguments("GET", "/model", 200)]
    [Arguments("GET", "/modelsource", 200)]
    [Arguments("GET", "/capabilities", 200)]
    [Arguments("GET", "/capabilitiesoffered", 200)]
    [Arguments("GET", "/export", 200)]
    [Arguments("GET", "/teams", 200)]
    [Arguments("PUT", "/teams", 405)]
    [Arguments("DELETE", "/", 405)]
    [Arguments("PATCH", "/model", 405)]
    [Arguments("POST", "/modelsource", 405)]
    [Arguments("GET", "/unknown", 400)]
    public async Task RootAndAdministrativeRouteMatrixHasIndependentStatuses(string method, string path, int expectedStatus)
    {
        await using var host = await TestHost.StartAsync();
        using var request = new HttpRequestMessage(new HttpMethod(method), path);
        using var response = await host.Client.SendAsync(request);
        await Assert.That((int)response.StatusCode).IsEqualTo(expectedStatus);
        await Assert.That(response.Headers.Contains("Link")).IsTrue();
        if (expectedStatus == 405)
        {
            await Assert.That(response.Content.Headers.Allow.Contains("GET")).IsTrue();
        }

        if (method == "HEAD")
        {
            await Assert.That((await response.Content.ReadAsByteArrayAsync()).Length).IsEqualTo(0);
            await Assert.That(response.Content.Headers.ContentLength.GetValueOrDefault()).IsGreaterThan(0L);
        }
    }

    [Test]
    public async Task EntityRouteMatrixAndDetailsAreModelDriven()
    {
        await using var host = await TestHost.StartAsync();
        using var created = await host.Client.PutAsync("/teams/g/notes/n", Json("""{"name":"metadata-only"}"""));
        await Assert.That(created.StatusCode).IsEqualTo(HttpStatusCode.Created);
        await Assert.That(created.Headers.Location!.AbsoluteUri).IsEqualTo("https://public.example/registry/teams/g/notes/n");
        await Assert.That(created.Content.Headers.ContentLocation).IsNull();
        foreach (var path in new[] { "/teams/g", "/teams/g/notes", "/teams/g/notes/n", "/teams/g/notes/n/meta",
            "/teams/g/notes/n/versions", "/teams/g/notes/n/versions/1" })
        {
            using var get = await host.Client.GetAsync(path);
            await Assert.That(get.StatusCode).IsEqualTo(HttpStatusCode.OK);
            await Assert.That(get.Content.Headers.ContentLocation).IsNull();
            using var options = await host.Client.SendAsync(new(HttpMethod.Options, path));
            await Assert.That(options.StatusCode).IsEqualTo(HttpStatusCode.OK);
            await Assert.That(options.Content.Headers.Allow.Contains("OPTIONS")).IsTrue();
        }

        using var equivalent = await host.Client.GetAsync("/teams/g/notes/n$details");
        await Assert.That(equivalent.Content.Headers.ContentLocation).IsNull();
        await Assert.That(RegistryJson.Parse(await equivalent.Content.ReadAsByteArrayAsync()).RootElement.GetProperty("self").GetString())
            .IsEqualTo("https://public.example/registry/teams/g/notes/n");
        using var patch = await host.Client.PatchAsync("/teams/g/files/f", Json("{}"));
        await Assert.That(patch.StatusCode).IsEqualTo(HttpStatusCode.MethodNotAllowed);
        await Assert.That(RegistryJson.Parse(await patch.Content.ReadAsByteArrayAsync()).RootElement.GetProperty("code").GetString())
            .IsEqualTo("view_required");
        using var deleteMeta = await host.Client.DeleteAsync("/teams/g/notes/n/meta");
        await Assert.That(deleteMeta.StatusCode).IsEqualTo(HttpStatusCode.MethodNotAllowed);
        var problem = RegistryJson.Parse(await deleteMeta.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(problem.GetProperty("code").GetString()).IsEqualTo("action_not_supported");
        using var retainedMeta = await host.Client.GetAsync("/teams/g/notes/n/meta");
        await Assert.That(retainedMeta.StatusCode).IsEqualTo(HttpStatusCode.OK);

        using var deleteResource = await host.Client.DeleteAsync("/teams/g/notes/n");
        await Assert.That(deleteResource.StatusCode).IsEqualTo(HttpStatusCode.NoContent);
        using var removedMeta = await host.Client.GetAsync("/teams/g/notes/n/meta");
        await Assert.That(removedMeta.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
    }

    [Test]
    public async Task RawEpochZeroGuardFailsWith400AndNestedFailureHasNoEffects()
    {
        await using var host = await TestHost.StartAsync();
        using var first = await host.Client.PatchAsync("/", Json("""{"epoch":0,"name":"updated"}"""));
        await Assert.That(first.StatusCode).IsEqualTo(HttpStatusCode.OK);
        using var stale = await host.Client.PatchAsync("/", Json("""{"epoch":0,"name":"not written"}"""));
        await Assert.That(stale.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        var problem = RegistryJson.Parse(await stale.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(problem.GetProperty("type").GetString()).IsEqualTo("https://github.com/xregistry/spec/blob/main/core/spec.md#mismatched_epoch");
        await Assert.That(problem.GetProperty("status").GetInt32()).IsEqualTo(400);
        await Assert.That(problem.GetProperty("args").GetProperty("bad_epoch").GetString()).IsEqualTo("0");
        await Assert.That(problem.GetProperty("args").GetProperty("epoch").GetString()).IsEqualTo("1");
        using var nested = await host.Client.PatchAsync("/", Json("""{"teams":{"one":{},"two":{"notallowed":1}}}"""));
        await Assert.That(nested.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        using var root = await host.Client.GetAsync("/");
        var metadata = RegistryJson.Parse(await root.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(metadata.GetProperty("teamscount").GetInt32()).IsEqualTo(0);
        await Assert.That(metadata.GetProperty("name").GetString()).IsEqualTo("updated");
        await Assert.That(metadata.GetProperty("epoch").GetInt32()).IsEqualTo(1);
    }

    [Test]
    [Arguments("application/octet-stream", "eyJhIjoxfQ==")]
    [Arguments("application/json", "/wCAew==")]
    [Arguments("application/json", "")]
    public async Task KestrelPreservesBinaryJsonLookingNonUtf8AndPresentEmptyBodies(string contentType, string base64)
    {
        await using var host = await TestHost.StartAsync();
        using var input = new ByteArrayContent(Convert.FromBase64String(base64));
        input.Headers.ContentType = new MediaTypeHeaderValue(contentType);
        using var created = await host.Client.PutAsync("/teams/g/files/f", input);
        await Assert.That(created.StatusCode).IsEqualTo(HttpStatusCode.Created);
        await Assert.That(created.Content.Headers.ContentType?.MediaType).IsEqualTo(contentType);
        await Assert.That(Convert.ToBase64String(await created.Content.ReadAsByteArrayAsync())).IsEqualTo(base64);
        using var get = await host.Client.GetAsync("/teams/g/files/f");
        await Assert.That(get.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(get.Content.Headers.ContentType?.MediaType).IsEqualTo(contentType);
        await Assert.That(Convert.ToBase64String(await get.Content.ReadAsByteArrayAsync())).IsEqualTo(base64);
        using var inline = await host.Client.GetAsync("/teams/g/files/f$details?inline=file&binary");
        await Assert.That(RegistryJson.Parse(await inline.Content.ReadAsByteArrayAsync()).RootElement.GetProperty("filebase64").GetString()).IsEqualTo(base64);
        using var head = await host.Client.SendAsync(new(HttpMethod.Head, "/teams/g/files/f"));
        await Assert.That(head.Content.Headers.ContentLength).IsEqualTo((long)Convert.FromBase64String(base64).Length);
        await Assert.That((await head.Content.ReadAsByteArrayAsync()).Length).IsEqualTo(0);

        using var versionInput = new ByteArrayContent(Convert.FromBase64String(base64));
        versionInput.Headers.ContentType = new MediaTypeHeaderValue(contentType);
        using var createdVersion = await host.Client.PutAsync("/teams/g/files/f/versions/2", versionInput);
        await Assert.That(createdVersion.StatusCode).IsEqualTo(HttpStatusCode.Created);
        await Assert.That(createdVersion.Content.Headers.ContentType?.MediaType).IsEqualTo(contentType);
        await Assert.That(Convert.ToBase64String(await createdVersion.Content.ReadAsByteArrayAsync())).IsEqualTo(base64);
        using var version = await host.Client.GetAsync("/teams/g/files/f/versions/2");
        await Assert.That(version.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(version.Content.Headers.ContentType?.MediaType).IsEqualTo(contentType);
        await Assert.That(Convert.ToBase64String(await version.Content.ReadAsByteArrayAsync())).IsEqualTo(base64);
        foreach (var response in new[] { created, get, createdVersion, version })
        {
            await Assert.That(response.Headers.Contains("xRegistry-file")).IsFalse();
            await Assert.That(response.Headers.Contains("xRegistry-filebase64")).IsFalse();
        }
    }

    [Test]
    public async Task ScalarAndMapHeadersUseIndependentEscapedWireValues()
    {
        await using var host = await TestHost.StartAsync();
        using var first = new HttpRequestMessage(HttpMethod.Put, "/teams/g/files/f") { Content = new ByteArrayContent([1]) };
        first.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        first.Headers.TryAddWithoutValidation("xRegistry-name", "hello%20%E2%82%AC%0A");
        first.Headers.TryAddWithoutValidation("xRegistry-description", "retained");
        first.Headers.TryAddWithoutValidation("xRegistry-labels.a.b", "one%25two");
        first.Headers.TryAddWithoutValidation("xRegistry-labels.old", "remove");
        first.Headers.TryAddWithoutValidation("xRegistry-isdefault", "invalid but ignored");
        using var created = await host.Client.SendAsync(first);
        await Assert.That(created.StatusCode).IsEqualTo(HttpStatusCode.Created);
        await Assert.That(created.Headers.GetValues("xRegistry-name").Single()).IsEqualTo("hello%20%E2%82%AC%0A");
        await Assert.That(created.Headers.GetValues("xRegistry-labels.a.b").Single()).IsEqualTo("one%25two");
        await Assert.That(created.Headers.GetValues("xRegistry-labels.old").Single()).IsEqualTo("remove");
        await Assert.That(created.Content.Headers.ContentType?.MediaType).IsEqualTo("application/octet-stream");
        await Assert.That(created.Headers.Contains("xRegistry-contenttype")).IsFalse();
        using var next = new HttpRequestMessage(HttpMethod.Put, "/teams/g/files/f") { Content = new ByteArrayContent([]) };
        next.Headers.TryAddWithoutValidation("xRegistry-name", "null");
        next.Headers.TryAddWithoutValidation("xRegistry-labels.a.b", "\"quoted%20value\"");
        using var replaced = await host.Client.SendAsync(next);
        await Assert.That(replaced.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(replaced.Headers.Contains("xRegistry-name")).IsFalse();
        await Assert.That(replaced.Headers.Contains("xRegistry-labels.old")).IsFalse();
        await Assert.That(replaced.Headers.GetValues("xRegistry-labels.a.b").Single()).IsEqualTo("quoted%20value");
        await Assert.That(replaced.Content.Headers.ContentType).IsNull();
        using var retained = await host.Client.GetAsync("/teams/g/files/f");
        await Assert.That(retained.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(retained.Headers.GetValues("xRegistry-description").Single()).IsEqualTo("retained");
        await Assert.That(retained.Content.Headers.ContentType).IsNull();
    }

    [Test]
    public async Task AnonymousWritesAndUntrustedIdentityHeadersCannotBypassAuthorization()
    {
        await using var host = await TestHost.StartAsync(authenticated: false);
        using var request = new HttpRequestMessage(HttpMethod.Put, "/teams/g") { Content = Json("{}") };
        request.Headers.TryAddWithoutValidation("x-user", "admin");
        request.Headers.TryAddWithoutValidation("x-roles", "administrator");
        using var denied = await host.Client.SendAsync(request);
        await Assert.That(denied.StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);
        using var modelDenied = await host.Client.PutAsync("/modelsource", Json("{}"));
        await Assert.That(modelDenied.StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);
        using var root = await host.Client.GetAsync("/");
        await Assert.That(root.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(RegistryJson.Parse(await root.Content.ReadAsByteArrayAsync()).RootElement.GetProperty("teamscount").GetInt32()).IsEqualTo(0);
    }

    [Test]
    public async Task InvalidJsonInvalidHeadersAndOversizeBodiesReturnErrorsNotEmptySuccess()
    {
        await using var host = await TestHost.StartAsync(limits: new() { MaxDocumentBytes = 3 });
        using var malformed = await host.Client.PutAsync("/teams/g", Json("{"));
        await Assert.That(malformed.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        await Assert.That(RegistryJson.Parse(await malformed.Content.ReadAsByteArrayAsync()).RootElement.GetProperty("code").GetString()).IsEqualTo("parsing_data");
        using var request = new HttpRequestMessage(HttpMethod.Put, "/teams/g/files/f") { Content = new ByteArrayContent([1]) };
        request.Headers.TryAddWithoutValidation("xRegistry-name", "%C0%A0");
        using var header = await host.Client.SendAsync(request);
        await Assert.That(header.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        await Assert.That(RegistryJson.Parse(await header.Content.ReadAsByteArrayAsync()).RootElement.GetProperty("code").GetString()).IsEqualTo("header_error");
        using var oversized = await host.Client.PutAsync("/teams/g/files/f", new ByteArrayContent([1, 2, 3, 4]));
        await Assert.That(oversized.StatusCode).IsEqualTo(HttpStatusCode.RequestEntityTooLarge);
        using var root = await host.Client.GetAsync("/");
        await Assert.That(RegistryJson.Parse(await root.Content.ReadAsByteArrayAsync()).RootElement.GetProperty("teamscount").GetInt32()).IsEqualTo(0);
    }

    [Test]
    public async Task EveryNestedAndModelMutationRequiresTheHostPolicy()
    {
        await using var host = await TestHost.StartAsync(policy: new DenyPolicy());
        using var nested = await host.Client.PatchAsync("/", Json("""{"teams":{"allowed":{},"blocked":{}}}"""));
        await Assert.That(nested.StatusCode).IsEqualTo(HttpStatusCode.Forbidden);
        using var model = await host.Client.PutAsync("/modelsource", Json("{}"));
        await Assert.That(model.StatusCode).IsEqualTo(HttpStatusCode.Forbidden);
        using var inlinedModel = await host.Client.PatchAsync("/", Json("""{"modelsource":{}}"""));
        await Assert.That(inlinedModel.StatusCode).IsEqualTo(HttpStatusCode.Forbidden);
        using var root = await host.Client.GetAsync("/");
        await Assert.That(RegistryJson.Parse(await root.Content.ReadAsByteArrayAsync()).RootElement.GetProperty("teamscount").GetInt32()).IsEqualTo(0);
    }

    [Test]
    [Arguments("not a media type")]
    [Arguments("text/*")]
    [Arguments("text/plain; charset")]
    [Arguments("text/plain; charset=utf-8; CHARSET=utf-16")]
    public async Task MalformedContentTypesAreRejectedBeforeMetadataOrBinaryPublication(string contentType)
    {
        await using var host = await TestHost.StartAsync();
        using var response = await host.Client.PutAsync("/teams/g/files/f?inline=*",
            new StringContent("body", Encoding.UTF8, "text/plain"));
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Created);
        using var metadataPatch = await host.Client.PatchAsync("/teams/g/files/f$details",
            Json(new JsonObject { ["contenttype"] = contentType }.ToJsonString()));
        await Assert.That(metadataPatch.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        var metadataError = RegistryJson.Parse(await metadataPatch.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(metadataError.GetProperty("code").GetString()).IsEqualTo("invalid_attribute");
        await Assert.That(metadataError.GetProperty("args").GetProperty("name").GetString()).IsEqualTo("contenttype");
        using var invalid = new HttpRequestMessage(HttpMethod.Put, "/teams/g/files/f") { Content = new ByteArrayContent([4, 5]) };
        invalid.Content.Headers.TryAddWithoutValidation("Content-Type", contentType);
        using var rejected = await host.Client.SendAsync(invalid);
        await Assert.That(rejected.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        await Assert.That(RegistryJson.Parse(await rejected.Content.ReadAsByteArrayAsync()).RootElement.GetProperty("code").GetString()).IsEqualTo("header_error");
        using var details = await host.Client.GetAsync("/teams/g/files/f$details?inline=file&binary");
        var retained = RegistryJson.Parse(await details.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(retained.GetProperty("contenttype").GetString()).IsEqualTo("text/plain; charset=utf-8");
        await Assert.That(retained.GetProperty("filebase64").GetString()).IsEqualTo("Ym9keQ==");
    }

    [Test]
    public async Task UnknownCommitOutcomeIsAnExplicit503WithoutSuccessfulEntityResponse()
    {
        await using var host = await TestHost.StartAsync(persistence: new UnknownCommitPersistence());
        using var response = await host.Client.PutAsync("/teams/g", Json("{}"));
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.ServiceUnavailable);
        await Assert.That(response.Headers.GetValues("xRegistry-commit-outcome").Single()).IsEqualTo("unknown");
        await Assert.That(response.Headers.Location).IsNull();
        await Assert.That(RegistryJson.Parse(await response.Content.ReadAsByteArrayAsync()).RootElement.GetProperty("code").GetString()).IsEqualTo("commit_outcome_unknown");
    }

    [Test]
    public async Task DisconnectedPartialBodyCancelsWithoutCreatingParents()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var aborted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var host = await TestHost.StartAsync(started: context =>
        {
            if (context.Request.Method == "PUT")
            {
                context.RequestAborted.Register(() => aborted.TrySetResult());
                started.TrySetResult();
            }
        }, completedAsync: async context =>
        {
            if (context.Request.Method == "PUT")
            {
                // Kestrel can retire the cancellation token when the application pipeline returns.
                await aborted.Task.WaitAsync(TimeSpan.FromSeconds(5));
                completed.TrySetResult();
            }
        });
        using (var socket = new TcpClient())
        {
            await socket.ConnectAsync(IPAddress.Loopback, host.Client.BaseAddress!.Port);
            await socket.GetStream().WriteAsync(Encoding.ASCII.GetBytes(
                "PUT /teams/g/files/f HTTP/1.1\r\nHost: localhost\r\nContent-Length: 10\r\nConnection: close\r\n\r\nx"));
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            // A send half-close permits a response; reset the connection to simulate disconnection.
            socket.Client.LingerState = new LingerOption(true, 0);
            socket.Client.Close();
        }
        await aborted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await completed.Task.WaitAsync(TimeSpan.FromSeconds(10));

        using var root = await host.Client.GetAsync("/");
        await Assert.That(RegistryJson.Parse(await root.Content.ReadAsByteArrayAsync()).RootElement.GetProperty("teamscount").GetInt32()).IsEqualTo(0);
    }

    [Test]
    public async Task SlowRequestBodyExpiresWithinConfiguredLifetimeWithoutPublishing()
    {
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var host = await TestHost.StartAsync(httpOptions: new() { RequestTimeout = TimeSpan.FromSeconds(1) },
            completed: context =>
            {
                if (context.Request.Method == "PUT")
                {
                    completed.TrySetResult();
                }
            });
        using var socket = new TcpClient();
        await socket.ConnectAsync(IPAddress.Loopback, host.Client.BaseAddress!.Port);
        var stream = socket.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes(
            "PUT /teams/g/files/f HTTP/1.1\r\nHost: localhost\r\nContent-Length: 10\r\nConnection: close\r\n\r\nx"));
        await completed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var buffer = new byte[8192];
        using var readTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var read = await stream.ReadAsync(buffer, readTimeout.Token);
        await Assert.That(Encoding.ASCII.GetString(buffer, 0, read).StartsWith("HTTP/1.1 408", StringComparison.Ordinal)).IsTrue();
        using var root = await host.Client.GetAsync("/");
        await Assert.That(root.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(RegistryJson.Parse(await root.Content.ReadAsByteArrayAsync()).RootElement.GetProperty("teamscount").GetInt32()).IsEqualTo(0);
    }

    internal static async Task<PublicationOpenedSnapshot> CreateOpenedSnapshot() =>
        (await CreateProjectionPublication()).Snapshot;

    internal static async Task<PublicationOpenedSnapshot> CreateOpenedSnapshot(
        string registryJson, string documentVersion, byte[] documentBytes) =>
        (await CreateProjectionPublication(registryJson: registryJson, documentVersion: documentVersion,
            documentBytes: documentBytes)).Snapshot;

    private static async Task<(PublicationOpenedSnapshot Snapshot, PublicationReadClient Publisher)> CreateProjectionPublication(
        string? repeatedSourcesCase = null, Func<PublicationVersionReference, bool>? canReadVersion = null,
        string? documentVersion = null, string registryJson = """{"registryid":"captured"}""",
        string? additionalDocumentVersion = null, string documentContent = "projected", byte[]? documentBytes = null)
    {
        var access = new PublicationRegistryAccess("http", "https://publisher.example.test",
            new Dictionary<string, string>(StringComparer.Ordinal));
        var registryBytes = Encoding.UTF8.GetBytes(registryJson);
        var registryDescriptor = CreateDescriptor(access,
            "/publications/team/objects/registry/versions/content", registryBytes);
        var manifest = new JsonObject
        {
            ["format"] = "xregistry-publication/1",
            ["scope"] = "urn:example:http-projection",
            ["capture"] = "assembled",
            ["completeness"] = "offline-complete",
            ["registry"] = DescriptorJson(registryDescriptor),
            ["documents"] = new JsonArray()
        };
        var objects = new Dictionary<string, byte[]> { [registryDescriptor.Reference.Version] = registryBytes };
        AddDocument(documentVersion, "document");
        AddDocument(additionalDocumentVersion, "document-2");

        void AddDocument(string? version, string objectId)
        {
            if (version is null) { return; }
            var bytes = documentBytes ?? Encoding.UTF8.GetBytes(documentContent);
            var descriptor = CreateDescriptor(access, $"/publications/team/objects/{objectId}/versions/content", bytes);
            objects.Add(descriptor.Reference.Version, bytes);
            ((JsonArray)manifest["documents"]!).Add((JsonNode)new JsonObject
            {
                ["viewVersion"] = version,
                ["originRegistry"] = access.Endpoint,
                ["originVersion"] = version,
                ["base"] = access.Endpoint,
                ["content"] = DescriptorJson(descriptor)
            });
        }
        PublicationSnapshotSource[] sources = [];
        if (repeatedSourcesCase is not null)
        {
            var sourceDigest = Convert.ToHexString(SHA256.HashData(registryBytes)).ToLowerInvariant();
            var selection = new PublicationSnapshotSource(access, CreateDescriptor(access,
                $"/publications/source/snapshots/{sourceDigest}/versions/manifest", registryBytes));
            sources = [repeatedSourcesCase switch
            {
                "different" => selection with { Registry = access with { Endpoint = "https://different.example.test" } },
                "different-size" => selection with { Snapshot = selection.Snapshot with { Size = selection.Snapshot.Size + 1 } },
                _ => selection
            }];
            if (repeatedSourcesCase != "missing")
            {
                var composition = PublicationComposition.Encode([selection], registryDescriptor, registryDescriptor);
                var descriptor = CreateDescriptor(access, "/publications/team/objects/composition/versions/content", composition);
                manifest["extensions"] = new JsonObject { [PublicationComposition.ExtensionUri] = DescriptorJson(descriptor) };
                objects.Add(descriptor.Reference.Version, composition);
            }
        }
        var manifestBytes = Encoding.UTF8.GetBytes(manifest.ToJsonString());
        var snapshotId = Convert.ToHexString(SHA256.HashData(manifestBytes)).ToLowerInvariant();
        var snapshotDescriptor = CreateDescriptor(access,
            $"/publications/team/snapshots/{snapshotId}/versions/manifest", manifestBytes);
        var channelMetadata = new PublicationChannelMetadata("urn:example:http-projection", snapshotDescriptor,
            new BigInteger(3));
        objects.Add(snapshotDescriptor.Reference.Version, manifestBytes);
        var binding = new ProjectionPublicationBinding(access, channelMetadata, objects);
        var client = new PublicationReadClient((_, _) =>
            ValueTask.FromResult<IPublicationReadBinding>(binding), canReadVersion: canReadVersion);
        if (repeatedSourcesCase is null)
        {
            return (await client.OpenChannelAsync(access, "/publications/team/channels/stable"), client);
        }
        var wire = JsonNode.Parse(PublicationOpenRecord.Create(channelMetadata.Scope, snapshotDescriptor,
            registryDescriptor, "offline-complete").GetExactBytes())!;
        wire["sources"] = JsonNode.Parse(PublicationComposition.Encode(sources, registryDescriptor, registryDescriptor))!
            ["sources"]!.DeepClone();
        var snapshot = await client.OpenRecordAsync(PublicationOpenRecord.Parse(Encoding.UTF8.GetBytes(wire.ToJsonString())));
        return (snapshot, client);
    }

    private static PublicationByteDescriptor CreateDescriptor(PublicationRegistryAccess access, string version, byte[] bytes) =>
        new(new PublicationVersionReference(access, version),
            "sha256:" + Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(), bytes.Length);

    private static JsonObject DescriptorJson(PublicationByteDescriptor descriptor) => new()
    {
        ["reference"] = new JsonObject
        {
            ["registry"] = new JsonObject
            {
                ["binding"] = descriptor.Reference.Registry.Binding,
                ["endpoint"] = descriptor.Reference.Registry.Endpoint
            },
            ["version"] = descriptor.Reference.Version
        },
        ["digest"] = descriptor.Digest,
        ["size"] = (long)descriptor.Size
    };

    private sealed class ProjectionPublicationBinding(PublicationRegistryAccess access,
        PublicationChannelMetadata metadata, IReadOnlyDictionary<string, byte[]> objects) : IPublicationReadBinding
    {
        public PublicationRegistryAccess Access { get; } = access;

        public ValueTask<PublicationChannelMetadata> ReadChannelMetadataAsync(string channelResource,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(metadata);
        }

        public ValueTask<Stream> OpenVersionDocumentAsync(string version, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult<Stream>(new MemoryStream(objects[version], writable: false));
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static StringContent Json(string value) => new(value, Encoding.UTF8, "application/json");

    internal sealed class TestHost(WebApplication application, HttpClient client, RegistryEngine engine) : IAsyncDisposable
    {
        internal HttpClient Client { get; } = client;
        internal RegistryEngine Engine { get; } = engine;

        internal static async Task<TestHost> StartAsync(bool authenticated = true, IRegistryAuthorizationPolicy? policy = null,
            RegistryLimits? limits = null, IRegistryPersistence? persistence = null, RegistryHttpOptions? httpOptions = null,
            Action<HttpContext>? completed = null, RegistryModel? model = null, IRegistryResourceValidator? resourceValidator = null,
            bool allowCapabilityUpdates = false, IRegistryDocumentReferencePolicy? documentReferencePolicy = null,
            string pathBase = "", IRegistryHostBackend? hostBackend = null, Action<HttpContext>? started = null,
            PublicationOpenedSnapshot? publicationSnapshot = null, Func<HttpContext, Task>? completedAsync = null,
            bool useBoundPublicRoot = false, Action<WebApplication>? configureEndpoints = null,
            Func<Uri, IRegistryHostBackend>? createHostBackend = null)
        {
            var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { EnvironmentName = "Development", Args = [] });
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
            var application = builder.Build();
            if (pathBase.Length != 0)
            {
                application.UsePathBase(pathBase);
            }
            if (started is not null || completed is not null || completedAsync is not null)
            {
                application.Use(async (context, next) =>
                {
                    try
                    {
                        started?.Invoke(context);
                        await next(context);
                    }
                    finally
                    {
                        completed?.Invoke(context);
                        if (completedAsync is not null)
                        {
                            await completedAsync(context);
                        }
                    }
                });
            }

            if (authenticated)
            {
                application.Use(async (context, next) =>
                {
                    context.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "isolated-loopback-test")], "test"));
                    await next(context);
                });
            }

            var publicRoot = new Uri("https://public.example/registry");
            configureEndpoints?.Invoke(application);
            if (useBoundPublicRoot)
            {
                application.Map("/starting", () => Results.StatusCode(StatusCodes.Status503ServiceUnavailable));
                application.UseRouting();
                application.UseEndpoints(static _ => { });
                await application.StartAsync();
                publicRoot = new Uri(application.Urls.Single());
            }
            var engine = new RegistryEngine(new()
            {
                RegistryId = "http-test",
                PublicRoot = publicRoot,
                Model = model ?? RegistryModel.Compile(RegistryJson.Parse("""
                    {"groups":{"teams":{"singular":"team","resources":{
                     "notes":{"singular":"note","hasdocument":false},"files":{"singular":"file","maxversions":2}}}}}
                    """)),
                AllowAnonymousReads = true,
                AllowCapabilityUpdates = allowCapabilityUpdates,
                DocumentReferencePolicy = documentReferencePolicy,
                ResourceValidator = resourceValidator,
                Limits = limits ?? new()
            }, persistence ?? new InMemoryRegistryPersistence(), policy ?? new PermitPolicy());
            hostBackend = createHostBackend?.Invoke(publicRoot) ?? hostBackend;
            if (publicationSnapshot is not null)
            {
                if (hostBackend is not IReadOnlyRegistryHostBackend readOnlyBackend)
                {
                    throw new ArgumentException("The selected projection test backend must expose read-only state.",
                        nameof(hostBackend));
                }
                application.MapPublicationSnapshot(readOnlyBackend, publicationSnapshot, httpOptions);
            }
            else
            {
                application.MapXRegistry(hostBackend ?? engine, httpOptions);
            }
            if (!useBoundPublicRoot) { await application.StartAsync(); }
            var addresses = application.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!;
            return new(application, new HttpClient { BaseAddress = new Uri(addresses.Addresses.Single()) }, engine);
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await application.StopAsync();
            await application.DisposeAsync();
        }
    }

    internal sealed class ReadOnlyProjectionPersistence(IRegistryPersistence inner) : IRegistryPersistence
    {
        public bool IsReadOnly => true;
        public ValueTask<IRegistrySnapshot> ReadSnapshotAsync(CancellationToken cancellationToken = default) =>
            inner.ReadSnapshotAsync(cancellationToken);
        public ValueTask<IRegistryCommit> PrepareAsync(long expectedGeneration, IReadOnlyList<RegistryMutation> mutations,
            CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("The read-only projection must not prepare a write.");
    }

    private sealed class PermitPolicy : IRegistryAuthorizationPolicy
    {
        public ValueTask<bool> AuthorizeAsync(ClaimsPrincipal caller, RegistryAccess access, RegistryPath path,
            CancellationToken cancellationToken = default) => ValueTask.FromResult(true);
    }

    private sealed class DenyPolicy : IRegistryAuthorizationPolicy
    {
        public ValueTask<bool> AuthorizeAsync(ClaimsPrincipal caller, RegistryAccess access, RegistryPath path,
            CancellationToken cancellationToken = default) => ValueTask.FromResult(access != RegistryAccess.UpdateModel &&
                !(path.Kind == RegistryPathKind.Group && path.GroupId?.Value == "blocked"));
    }

    private sealed class TestRegistryHostBackend : IReadOnlyRegistryHostBackend
    {
        internal int AuthorizationCount { get; private set; }
        internal int DescriptionCount { get; private set; }
        internal int ExecutionCount { get; private set; }
        internal int ResponsePreparationCount { get; private set; }
        internal bool Published { get; private set; }
        internal UnauthorizedAccessException? AuthorizationFailure { get; init; }
        internal bool DenyAuthorization { get; init; }
        internal RegistryPathKind? OmittedPath { get; init; }
        internal bool ReadOnly { get; init; }
        public bool IsReadOnly => ReadOnly;
        internal List<IRegistryRequestScope?> RequestScopes { get; } = [];
        public Uri PublicRoot { get; init; } = new("https://public.example/registry");
        public RegistryLimits Limits { get; init; } = new();
        internal IReadOnlyList<RegistryAction> AllowedActions { get; init; } = [RegistryAction.Read];
        internal RegistryJson ResponseMetadata { get; init; } = RegistryJson.Parse("""{"backend":true}""");
        internal RegistryPath? ResponsePath { get; init; }
        internal RegistryDocument? ResponseDocument { get; init; }
        internal Uri? ResponseLocation { get; init; }
        internal RegistryPath? ResponseDocumentVersion { get; init; }
        internal RegistryResourceDefinition? ResponseResource { get; init; }
        internal RegistryResultKind ResponseKind { get; init; } = RegistryResultKind.Success;
        internal string? ResponseCorrelationId { get; init; }

        public ValueTask AuthorizeRequestAsync(RegistryAction action, RegistryPath path, RegistryOperationContext context,
            CancellationToken cancellationToken = default)
        {
            AuthorizationCount++;
            if (AuthorizationFailure is { } failure)
            {
                return ValueTask.FromException(failure);
            }
            if (DenyAuthorization)
            {
                return ValueTask.FromException(new RegistryException(new("forbidden", path.EscapedPath,
                    "The caller is not authorized to read this registry.")));
            }
            return ValueTask.CompletedTask;
        }

        public ValueTask<RegistryPath> ResolvePathAsync(RegistryAction action, string escapedPath,
            RegistryOperationContext context, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(RegistryPath.Parse(escapedPath));

        public async ValueTask<RegistryRouteDescription> DescribeAsync(RegistryAction action, RegistryPath path,
            RegistryOperationContext context, IReadOnlyList<KeyValuePair<string, string?>> parameters,
            CancellationToken cancellationToken = default)
        {
            DescriptionCount++;
            RequestScopes.Add(context.RequestScope);
            await AuthorizeRequestAsync(action, path, context, cancellationToken);
            if (path.Kind == OmittedPath)
            {
                throw new RegistryException(new("api_not_found", path.EscapedPath, "The backend does not implement this API."));
            }
            return new RegistryRouteDescription(path, "custom", ResponseResource, AllowedActions);
        }

        public async ValueTask<RegistryResult> ExecuteAsync(RegistryOperation operation, RegistryOperationContext context,
            CancellationToken cancellationToken = default)
        {
            ExecutionCount++;
            RequestScopes.Add(context.RequestScope);
            await AuthorizeRequestAsync(operation.Action, operation.Path, context, cancellationToken);
            var result = new RegistryResult(ResponseKind, ResponsePath ?? operation.Path,
                ResponseKind == RegistryResultKind.NoContent ? null : ResponseMetadata,
                document: ResponseDocument, isDocument: ResponseDocument is not null || ResponseLocation is not null,
                location: ResponseLocation, resourceDefinition: ResponseResource,
                correlationId: ResponseCorrelationId)
            {
                DocumentVersion = ResponseDocumentVersion
            };
            if (context.PrepareResponseAsync is { } prepare)
            {
                await prepare(result, cancellationToken);
                ResponsePreparationCount++;
            }

            Published = true;
            return result;
        }
    }

    private sealed class TestRequestScope(ClaimsPrincipal caller, Exception? disposalFailure = null) : IRegistryRequestScope
    {
        public ClaimsPrincipal Caller { get; } = caller;
        public int DisposeCount { get; private set; }

        public ValueTask DisposeAsync()
        {
            DisposeCount++;
            return disposalFailure is null
                ? ValueTask.CompletedTask
                : ValueTask.FromException(disposalFailure);
        }
    }

    private sealed class UnknownCommitPersistence : IRegistryPersistence
    {
        private readonly InMemoryRegistryPersistence _inner = new();
        public bool IsReadOnly => false;
        public ValueTask<IRegistrySnapshot> ReadSnapshotAsync(CancellationToken cancellationToken = default) => _inner.ReadSnapshotAsync(cancellationToken);
        public async ValueTask<IRegistryCommit> PrepareAsync(long expectedGeneration, IReadOnlyList<RegistryMutation> mutations,
            CancellationToken cancellationToken = default) =>
            new UnknownCommit(await _inner.PrepareAsync(expectedGeneration, mutations, cancellationToken));

        private sealed class UnknownCommit(IRegistryCommit inner) : IRegistryCommit
        {
            public ValueTask<long> CommitAsync(CancellationToken cancellationToken = default) =>
                throw new RegistryCommitOutcomeUnknownException("Injected uncertain publication.");
            public void Dispose() => inner.Dispose();
        }
    }
}
