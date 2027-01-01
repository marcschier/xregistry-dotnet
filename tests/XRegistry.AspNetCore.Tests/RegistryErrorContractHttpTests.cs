// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using TUnit.Assertions;
using TUnit.Core;
using XRegistry.Http;
using XRegistry.Models;
using XRegistry.Server;

namespace XRegistry.AspNetCore.Tests;

public class RegistryErrorContractHttpTests
{
    [Test]
    public async Task WotDocumentSelfAndShortSelfUrlsReturnDocumentBytes()
    {
        var model = XRegistry.Models.BuiltInRegistryModels.Compile(XRegistry.Models.RegistryModelKind.Wot);
        await using var host = await HttpTests.TestHost.StartAsync(model: model, allowCapabilityUpdates: true,
            httpOptions: new() { MountPath = "/registry" });
        using var enabled = await host.Client.PatchAsync("/registry/capabilities",
            new StringContent("""{"shortself":true}""", Encoding.UTF8, "application/json"));
        await Assert.That(enabled.StatusCode).IsEqualTo(HttpStatusCode.OK);

        const string resourcePath = "/registry/thingmodelgroups/g/thingmodels/t";
        const string document = """
            {"@context":["https://www.w3.org/2022/wot/td/v1.1",
              {"tm":"https://www.w3.org/2019/wot/tm#"}],
             "@type":"tm:ThingModel","id":"urn:example:tm-url","title":"URL test",
             "version":{"model":"1.2.3"},
             "links":[{"rel":"tm:extends","href":"https://missing.example/models/base"}]}
            """;
        using var create = new HttpRequestMessage(HttpMethod.Put, resourcePath)
        {
            Content = new ByteArrayContent(Encoding.UTF8.GetBytes(document))
        };
        create.Content.Headers.ContentType = new("application/tm+json");
        create.Headers.Add("xRegistry-wotid", "urn:example:tm-url");
        using var created = await host.Client.SendAsync(create);
        await Assert.That(created.StatusCode).IsEqualTo(HttpStatusCode.Created)
            .Because(await created.Content.ReadAsStringAsync());

        const string versionPath = resourcePath + "/versions/1.2.3";
        using var metadataResponse = await host.Client.GetAsync(versionPath + "$details");
        await Assert.That(metadataResponse.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var metadata = RegistryJson.Parse(await metadataResponse.Content.ReadAsByteArrayAsync()).RootElement;
        var self = new Uri(metadata.GetProperty("self").GetString()!);
        var shortSelf = new Uri(metadata.GetProperty("shortself").GetString()!);
        await Assert.That(metadata.GetProperty("versionid").GetString()).IsEqualTo("1.2.3");
        await Assert.That(self.AbsolutePath.EndsWith("/versions/1.2.3$details", StringComparison.Ordinal)).IsTrue();
        await Assert.That(shortSelf.AbsolutePath.Contains('$', StringComparison.Ordinal)).IsFalse();

        using var metadataBySelf = await host.Client.GetAsync(self.AbsolutePath);
        await Assert.That(metadataBySelf.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var metadataBySelfBody = RegistryJson.Parse(await metadataBySelf.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(metadataBySelfBody.GetProperty("versionid").GetString()).IsEqualTo("1.2.3");

        using var documentBySelf = await host.Client.GetAsync(self.AbsolutePath[..^"$details".Length]);
        using var documentByShortSelf = await host.Client.GetAsync(shortSelf.AbsolutePath);
        await Assert.That(documentBySelf.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(documentByShortSelf.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var expectedBytes = Encoding.UTF8.GetBytes(document);
        await Assert.That((await documentBySelf.Content.ReadAsByteArrayAsync()).SequenceEqual(expectedBytes)).IsTrue();
        await Assert.That((await documentByShortSelf.Content.ReadAsByteArrayAsync()).SequenceEqual(expectedBytes)).IsTrue();
    }

    [Test]
    [Arguments("1.2.3", "/versions/1.2.4", "mismatched_id")]
    [Arguments("1.2.3+build.7", "", "invalid_attribute")]
    public async Task WotAssignmentDiagnosticsUseCoreHttpErrors(string authoredVersion, string suffix, string expectedCode)
    {
        var model = XRegistry.Models.BuiltInRegistryModels.Compile(XRegistry.Models.RegistryModelKind.Wot);
        var target = model.Groups.Values.SelectMany(group => group.Resources.Values
            .Select(resource => (Group: group, Resource: resource)))
            .Single(item => item.Resource.Singular == "thingdescription");
        var path = $"/{target.Group.Plural}/group/{target.Resource.Plural}/rejected";
        await using var host = await HttpTests.TestHost.StartAsync(model: model);
        using var content = new StringContent(
            $$$"""{"id":"urn:example:td","version":{"instance":"{{{authoredVersion}}}"}}""",
            Encoding.UTF8, "application/json");
        using var request = new HttpRequestMessage(HttpMethod.Put, path + suffix) { Content = content };
        request.Headers.Add("xRegistry-wotid", "urn:example:td");
        using var response = await host.Client.SendAsync(request);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        var problem = RegistryJson.Parse(await response.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(problem.GetProperty("code").GetString()).IsEqualTo(expectedCode);
        await Assert.That(problem.GetProperty("type").GetString())
            .IsEqualTo("https://github.com/xregistry/spec/blob/main/core/spec.md#" + expectedCode);
        using var missing = await host.Client.GetAsync(path + "$details");
        await Assert.That(missing.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
    }

    [Test]
    [Arguments("DELETE", "/", null, 405, "action_not_supported", "spec.md",
        "The specified action (DELETE) is not supported for: /.", "/", """{"action":"DELETE"}""")]
    [Arguments("TRACE", "/", null, 405, "action_not_supported", "spec.md",
        "The specified action (TRACE) is not supported for: /.", "/", """{"action":"TRACE"}""")]
    [Arguments("GET", "/unknown", null, 400, "unknown_group_type", "spec.md",
        "An unknown Group type (unknown) was specified in \"/unknown\".", "/unknown", """{"name":"unknown"}""")]
    [Arguments("PUT", "/unknown/g", "{}", 400, "unknown_group_type", "spec.md",
        "An unknown Group type (unknown) was specified in \"/unknown/g\".", "/unknown/g", """{"name":"unknown"}""")]
    [Arguments("GET", "/teams/g/unknown", null, 400, "unknown_resource_type", "spec.md",
        "An unknown Resource type (unknown) was specified for Group type \"teams\".", "/teams/g/unknown", """{"group":"teams","name":"unknown"}""")]
    [Arguments("PUT", "/teams/g/unknown/r$details", "{}", 400, "unknown_resource_type", "spec.md",
        "An unknown Resource type (unknown) was specified for Group type \"teams\".", "/teams/g/unknown/r", """{"group":"teams","name":"unknown"}""")]
    [Arguments("GET", "/model/extra", null, 404, "api_not_found", "http.md",
        "The specified API is not supported: /model/extra.", "/model/extra", "{}")]
    [Arguments("PATCH", "/teams/g/files/f", null, 405, "view_required", "http.md",
        "A $ view indicator suffix is needed when using PATCH for the entity: /teams/g/files/f.", "/teams/g/files/f", "{}")]
    [Arguments("PUT", "/teams/g", null, 400, "missing_body", "http.md",
        "For \"/teams/g\", the request is missing an HTTP body - try '{}'.", "/teams/g", "{}")]
    [Arguments("PUT", "/teams/g", """{"unknown":1}""", 400, "unknown_attribute", "spec.md",
        "An unknown attribute (unknown) was specified for \"/teams/g\".", "/teams/g", """{"name":"unknown"}""")]
    [Arguments("PUT", "/teams/g", """{"name":"one","name":"two"}""", 400, "parsing_data", "spec.md",
        "There was an error parsing \"/teams/g\": Duplicate JSON object members are not allowed.", "/teams/g",
        """{"error_detail":"Duplicate JSON object members are not allowed"}""")]
    [Arguments("GET", "/teams?collections", null, 400, "bad_flag", "spec.md",
        "The specified flag (collections) is not allowed in this context: /teams.", "/teams", """{"flag":"collections"}""")]
    [Arguments("GET", "/teams?filter=", null, 400, "bad_filter", "spec.md",
        "For \"/teams\", an error was found in \"filter\" value (): A filter expression is required.", "/teams",
        """{"value":"","error_detail":"A filter expression is required"}""")]
    [Arguments("GET", "/teams?sort=", null, 400, "bad_sort", "spec.md",
        "For \"/teams\", an error was found in \"sort\" value (): A sort projection is required.", "/teams",
        """{"value":"","error_detail":"A sort projection is required"}""")]
    [Arguments("GET", "/teams?limit=0", null, 400, "bad_flag", "spec.md",
        "The specified flag (limit) is not allowed in this context: /teams.", "/teams", """{"flag":"limit"}""")]
    [Arguments("GET", "/?limit=1", null, 400, "pagination_noncollection", "spec.md",
        "Can't use pagination on a non-collection result set. Query path: /.", "/", "{}")]
    [Arguments("GET", "/?cursor=opaque-arbitrary-token", null, 400, "pagination_noncollection", "spec.md",
        "Can't use pagination on a non-collection result set. Query path: /.", "/", "{}")]
    [Arguments("GET", "/?sort=name", null, 400, "sort_noncollection", "spec.md",
        "Can't sort on a non-collection result set. Query path: /.", "/", "{}")]
    [Arguments("GET", "/?ignore=epoch", null, 400, "bad_ignore", "spec.md",
        "For \"/\", an error was found in \"ignore\" value (epoch): ignore only applies to write operations.", "/",
        """{"value":"epoch","error_detail":"ignore only applies to write operations"}""")]
    [Arguments("GET", "/?inline=missing", null, 400, "bad_inline", "spec.md",
        "For \"/\", an error was found in \"inline\" value (missing): An inline path is unknown or is not an inlineable attribute.", "/",
        """{"value":"missing","error_detail":"An inline path is unknown or is not an inlineable attribute"}""")]
    [Arguments("GET", "/?inline=name", null, 400, "bad_inline", "spec.md",
        "For \"/\", an error was found in \"inline\" value (name): The named attribute is not inlineable.", "/",
        """{"value":"name","error_detail":"The named attribute is not inlineable"}""")]
    [Arguments("GET", "/?inline=teams.name", null, 400, "bad_inline", "spec.md",
        "For \"/\", an error was found in \"inline\" value (teams.name): The named attribute is not inlineable.", "/",
        """{"value":"teams.name","error_detail":"The named attribute is not inlineable"}""")]
    [Arguments("GET", "/$unknown", null, 400, "bad_view", "spec.md",
        "Unknown view (unknown) was specified for \"/$unknown\".", "/$unknown", """{"view":"unknown"}""")]
    [Arguments("GET", "/model$details", null, 400, "bad_view", "spec.md",
        "Unknown view (details) was specified for \"/model$details\".", "/model$details", """{"view":"details"}""")]
    [Arguments("GET", "/teams/-bad", null, 400, "malformed_id", "spec.md",
        "For \"https://public.example/registry/teams/-bad\", the specified ID value (-bad) is malformed: The identifier does not satisfy the Core ID grammar.",
        "https://public.example/registry/teams/-bad", """{"id":"-bad","error_detail":"The identifier does not satisfy the Core ID grammar"}""")]
    [Arguments("PUT", "/modelsource", """{"attributes":{"field":{"type":"string","default":"x"}}}""", 400, "model_required_true", "spec.md",
        "Model attribute \"field\" needs to have a \"required\" value of \"true\" since a default value is provided.", "/model", """{"name":"field"}""")]
    [Arguments("PUT", "/modelsource", """{"attributes":{"field":{"type":"array","item":{"type":"string"},"default":[]}}}""", 400, "model_scalar_default", "spec.md",
        "Model attribute \"field\" is not allowed to have a default value since it is not a scalar.", "/model", """{"name":"field"}""")]
    public async Task RouteBodyAndFlagErrorsUseIndependentFrozenWireVectors(string method, string path, string? content,
        int status, string code, string document, string title, string subject, string arguments)
    {
        await using var host = await HttpTests.TestHost.StartAsync(allowCapabilityUpdates: true);
        await EnablePagination(host);
        using var request = new HttpRequestMessage(new HttpMethod(method), path);
        if (content is not null)
        {
            request.Content = new StringContent(content, Encoding.UTF8, "application/json");
        }

        using var response = await host.Client.SendAsync(request);
        await AssertProblem(response, status, code, document, title, subject, arguments);
        await Assert.That(response.Headers.Contains("xRegistry-xregcorrelationid")).IsFalse();
        if (status == 405)
        {
            await Assert.That(string.Join(", ", response.Content.Headers.Allow))
                .IsEqualTo(path == "/" ? "GET, HEAD, OPTIONS, PUT, PATCH, POST" : "GET, HEAD, OPTIONS, PUT, POST, DELETE");
        }
    }

    [Test]
    [Arguments("limit=1", "bad_flag")]
    [Arguments("cursor=opaque-arbitrary-token", "bad_cursor")]
    public async Task WriteOperationsKeepPaginationFlagsAsOperationErrors(string query, string code)
    {
        await using var host = await HttpTests.TestHost.StartAsync(allowCapabilityUpdates: true);
        await EnablePagination(host);
        using var request = new HttpRequestMessage(HttpMethod.Put, "/teams/g?" + query)
        {
            Content = new StringContent("{}", Encoding.UTF8, "application/json")
        };
        using var response = await host.Client.SendAsync(request);

        if (code == "bad_flag")
        {
            await AssertProblem(response, 400, "bad_flag", "spec.md",
                "The specified flag (limit) is not allowed in this context: /teams/g.", "/teams/g",
                """{"flag":"limit"}""");
        }
        else
        {
            await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
            await Assert.That(response.Content.Headers.ContentType?.ToString()).IsEqualTo("application/json; charset=utf-8");
            var problem = RegistryJson.Parse(await response.Content.ReadAsByteArrayAsync()).RootElement;
            await Assert.That(problem.GetProperty("type").GetString()).IsEqualTo("urn:xregistry-dotnet:problem:bad_cursor");
            await Assert.That(problem.GetProperty("code").GetString()).IsEqualTo("bad_cursor");
            await Assert.That(problem.GetProperty("title").GetString())
                .IsEqualTo("The requested page cursor is not valid for this request.");
            await Assert.That(problem.GetProperty("subject").GetString()).IsEqualTo("/teams/g");
            await Assert.That(problem.GetProperty("status").GetInt32()).IsEqualTo(400);
            await Assert.That(problem.TryGetProperty("args", out _)).IsFalse();
        }

        await Assert.That(response.Headers.Contains("xRegistry-xregcorrelationid")).IsFalse();
    }

    [Test]
    public async Task NoncollectionPaginationErrorsAlsoApplyToHeadWithoutAResponseBody()
    {
        await using var host = await HttpTests.TestHost.StartAsync(allowCapabilityUpdates: true);
        await EnablePagination(host);
        using var response = await host.Client.SendAsync(new(HttpMethod.Head, "/?limit=1"));

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        await Assert.That(response.Headers.Contains("xRegistry-xregcorrelationid")).IsFalse();
        await Assert.That(await response.Content.ReadAsByteArrayAsync()).IsEmpty();
    }

    [Test]
    public async Task DisabledPaginationAndInlineFlagsIgnoreTheirQueryValues()
    {
        await using var host = await HttpTests.TestHost.StartAsync(allowCapabilityUpdates: true);
        using var changed = await host.Client.PatchAsync("/capabilities",
            new StringContent("""{"flags":["filter"],"pagination":false}""", Encoding.UTF8, "application/json"));
        await Assert.That(changed.StatusCode).IsEqualTo(HttpStatusCode.OK);

        using var baselineResponse = await host.Client.GetAsync("/");
        await Assert.That(baselineResponse.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var baseline = await baselineResponse.Content.ReadAsStringAsync();
        foreach (var query in new[] { "limit=1", "limit=not-a-number", "inline=missing", "inline=name" })
        {
            using var response = await host.Client.GetAsync("/?" + query);
            await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
            await Assert.That(await response.Content.ReadAsStringAsync()).IsEqualTo(baseline);
        }
    }

    [Test]
    [Arguments("%C0%A0")]
    [Arguments("%ff")]
    [Arguments("%")]
    [Arguments("\"unterminated")]
    public async Task MalformedPercentEncodedHeaderValuesUseTheHttpCatalogAndHeaderName(string value)
    {
        await using var host = await HttpTests.TestHost.StartAsync();
        using var request = new HttpRequestMessage(HttpMethod.Put, "/teams/g/files/f") { Content = new ByteArrayContent([]) };
        request.Headers.TryAddWithoutValidation("xRegistry-name", value);
        using var response = await host.Client.SendAsync(request);
        await AssertProblem(response, 400, "header_error", "http.md",
            "For \"/teams/g/files/f\", there was an error processing HTTP header \"xRegistry-name\": An attribute header has invalid quoting or percent encoding.",
            "/teams/g/files/f", """{"name":"xRegistry-name","error_detail":"An attribute header has invalid quoting or percent encoding"}""");
        using var missing = await host.Client.GetAsync("/teams/g/files/f$details");
        await Assert.That(missing.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
    }

    [Test]
    public async Task ValidHeaderPercentEscapesDecodeOnceAndWrongHeaderIdsAreNotIgnoredAsReadonly()
    {
        await using var host = await HttpTests.TestHost.StartAsync();
        using var request = new HttpRequestMessage(HttpMethod.Put, "/teams/g/files/f") { Content = new ByteArrayContent([]) };
        request.Headers.TryAddWithoutValidation("xRegistry-name", "space%20Euro%20%e2%82%ac%20%252F");
        using var created = await host.Client.SendAsync(request);
        await Assert.That(created.StatusCode).IsEqualTo(HttpStatusCode.Created);
        using var details = await host.Client.GetAsync("/teams/g/files/f$details");
        await Assert.That(RegistryJson.Parse(await details.Content.ReadAsByteArrayAsync()).RootElement.GetProperty("name").GetString())
            .IsEqualTo("space Euro \u20ac %2F");
        using var wrong = new HttpRequestMessage(HttpMethod.Put, "/teams/g/files/f") { Content = new ByteArrayContent([1]) };
        wrong.Headers.TryAddWithoutValidation("xRegistry-fileid", "other");
        using var rejected = await host.Client.SendAsync(wrong);
        await AssertProblem(rejected, 400, "mismatched_id", "spec.md",
            "The specified \"fileid\" value (\"other\") for \"/teams/g/files/f\" needs to be \"f\".",
            "/teams/g/files/f", """{"singular":"file","invalid_id":"\"other\"","expected_id":"f"}""");
        using var unchanged = await host.Client.GetAsync("/teams/g/files/f");
        await Assert.That((await unchanged.Content.ReadAsByteArrayAsync()).Length).IsEqualTo(0);
    }

    [Test]
    public async Task MissingEntityUsesTheFrozenCatalogTitleSubjectAndTrustedRoot()
    {
        await using var host = await HttpTests.TestHost.StartAsync();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/teams/missing");
        request.Headers.Host = "attacker.invalid";
        using var response = await host.Client.SendAsync(request);
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        await Assert.That(response.ReasonPhrase).IsEqualTo("Not Found");
        var body = RegistryJson.Parse(await response.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(body.GetProperty("type").GetString()).IsEqualTo("https://github.com/xregistry/spec/blob/main/core/spec.md#not_found");
        await Assert.That(body.GetProperty("title").GetString()).IsEqualTo("The targeted entity (/teams/missing) cannot be found.");
        await Assert.That(body.GetProperty("subject").GetString()).IsEqualTo("/teams/missing");
        await Assert.That(body.GetProperty("status").GetInt32()).IsEqualTo(404);
        await Assert.That(body.GetProperty("code").GetString()).IsEqualTo("not_found");
        await Assert.That(body.TryGetProperty("args", out _)).IsFalse();
        await Assert.That(response.Headers.GetValues("Link").Single()).IsEqualTo("<https://public.example/registry>;rel=xregistry-root");
        await Assert.That(response.Headers.Contains("xRegistry-txid")).IsFalse();
        await Assert.That(body.TryGetProperty("txid", out _)).IsFalse();
        await Assert.That(body.GetRawText().Contains("attacker.invalid", StringComparison.Ordinal)).IsFalse();
    }

    [Test]
    [Arguments("""{"authentication":false}""", "capability_unknown", "Unknown capability specified: authentication.",
        """{"field":"authentication"}""")]
    [Arguments("""{"flags":["filter","*"]}""", "capability_wildcard", "When \"flags\" includes a value of \"*\" then no other values are allowed.",
        """{"field":"flags"}""")]
    [Arguments("""{"specversions":[]}""", "capability_missing_value", "The \"specversions\" capability needs to contain \"1.0-rc4\".",
        """{"name":"specversions","value":"1.0-rc4"}""")]
    [Arguments("""{"pagination":"false"}""", "capability_value", "Invalid value (false) specified for capability \"pagination\". Allowable values include: false, true.",
        """{"field":"pagination","value":"false","list":"false, true"}""")]
    public async Task MutableCapabilityFailuresUseCatalogFieldsAndDoNotPublish(string input, string code, string title, string args)
    {
        await using var host = await HttpTests.TestHost.StartAsync(allowCapabilityUpdates: true);
        using var rejected = await host.Client.PatchAsync("/capabilities", new StringContent(input, Encoding.UTF8, "application/json"));
        await AssertProblem(rejected, 400, code, "spec.md", title, "/capabilities", args);
        using var root = await host.Client.GetAsync("/");
        await Assert.That(RegistryJson.Parse(await root.Content.ReadAsByteArrayAsync()).RootElement.GetProperty("epoch").GetInt32()).IsEqualTo(0);
        await Assert.That(rejected.Headers.Contains("xRegistry-xregcorrelationid")).IsFalse();
    }

    [Test]
    public async Task DisabledMetadataIsNotAnAbsentEntityAndUnsupportedApiIsDistinct()
    {
        await using var host = await HttpTests.TestHost.StartAsync(allowCapabilityUpdates: true);
        using var changed = await host.Client.PatchAsync("/capabilities", new StringContent("""
            {"available":{"capabilities":{"mutable":true},"entities":{"mutable":true},"model":{"mutable":false}}}
            """, Encoding.UTF8, "application/json"));
        await Assert.That(changed.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(changed.Headers.Contains("xRegistry-txid")).IsTrue();
        using var disabled = await host.Client.GetAsync("/modelsource");
        await AssertProblem(disabled, 400, "not_available", "spec.md", "The requested data (modelsource) is not available.", "modelsource", "{}");
        using var unsupported = await host.Client.GetAsync("/modelsource/extension");
        await AssertProblem(unsupported, 404, "api_not_found", "http.md", "The specified API is not supported: /modelsource/extension.",
            "/modelsource/extension", "{}");
    }

    [Test]
    public async Task ResponseSizeFailureUses406WhileOversizedRequestsStayQualified413()
    {
        var store = new InMemoryRegistryPersistence();
        var engine = new RegistryEngine(new()
        {
            RegistryId = "sizes",
            PublicRoot = new Uri("https://public.example/registry"),
            Model = RegistryModel.Compile(RegistryJson.Parse("""{"groups":{"teams":{"singular":"team"}}}"""))
        }, store, new Permit());
        var caller = new RegistryOperationContext(new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", "fixture")], "test")));
        await engine.ExecuteAsync(new(RegistryAction.Replace, RegistryPath.Parse("/teams/g"))
        {
            Metadata = RegistryJson.Parse("{\"description\":\"" + new string('a', 512) + "\"}")
        }, caller);
        await using var host = await HttpTests.TestHost.StartAsync(persistence: store, limits: new() { MaxResponseBytes = 128 });
        using var response = await host.Client.GetAsync("/teams/g");
        await AssertProblem(response, 406, "too_large", "spec.md",
            "For \"/teams/g\", the size of the response is too large to return in a single response.", "/teams/g", "{}");

        await using var small = await HttpTests.TestHost.StartAsync(limits: new() { MaxDocumentBytes = 1 });
        using var rejected = await small.Client.PutAsync("/teams/g/files/f", new ByteArrayContent([1, 2]));
        await Assert.That(rejected.StatusCode).IsEqualTo(HttpStatusCode.RequestEntityTooLarge);
        var problem = RegistryJson.Parse(await rejected.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(problem.GetProperty("code").GetString()).IsEqualTo("request_too_large");
        await Assert.That(problem.GetProperty("type").GetString()).IsEqualTo("urn:xregistry-dotnet:problem:request_too_large");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task OversizedInlineDocumentUses406WithoutReturningPartialMetadata(bool binary)
    {
        var store = new InMemoryRegistryPersistence();
        const string documentPath = "/teams/g/files/f";
        const string metadataPath = documentPath + "$details";
        await using (var writer = await HttpTests.TestHost.StartAsync(persistence: store))
        {
            using var document = new StringContent("{\"data\":\"" + new string('x', 2048) + "\"}",
                Encoding.UTF8, "application/json");
            using var created = await writer.Client.PutAsync(documentPath, document);
            await Assert.That(created.StatusCode).IsEqualTo(HttpStatusCode.Created);
        }

        await using var bounded = await HttpTests.TestHost.StartAsync(persistence: store, limits: new() { MaxResponseBytes = 1024 });
        using var rejected = await bounded.Client.GetAsync(metadataPath + (binary ? "?inline=file&binary" : "?inline=file"));
        await AssertProblem(rejected, 406, "too_large", "spec.md",
            $"For \"{metadataPath}\", the size of the response is too large to return in a single response.", metadataPath, "{}");

        using var metadata = await bounded.Client.GetAsync(metadataPath);
        await Assert.That(metadata.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var body = RegistryJson.Parse(await metadata.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(body.GetProperty("fileid").GetString()).IsEqualTo("f");
        await Assert.That(body.TryGetProperty("file", out _)).IsFalse();
        await Assert.That(body.TryGetProperty("filebase64", out _)).IsFalse();
    }

    [Test]
    [Arguments("...")]
    [Arguments("   ")]
    [Arguments("token=private")]
    public async Task UnusableGenericExplanationGetsANonemptyTitleAndMatchingArgument(string explanation)
    {
        await using var host = await HttpTests.TestHost.StartAsync(policy: new GenericErrorPolicy(explanation));
        using var response = await host.Client.GetAsync("/teams");
        await AssertProblem(response, 400, "bad_request", "spec.md",
            "Additional error details were withheld by the registry.", "/teams",
            """{"error_detail":"Additional error details were withheld by the registry"}""");
    }

    [Test]
    public async Task HostPolicyErrorsCannotDiscloseExceptionUrlsOrCredentials()
    {
        await using var host = await HttpTests.TestHost.StartAsync(policy: new SensitivePolicy());
        using var response = await host.Client.GetAsync("/");
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        var body = RegistryJson.Parse(await response.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(body.GetProperty("type").GetString()).IsEqualTo("urn:xregistry-dotnet:problem:policy_rejected");
        await Assert.That(body.GetProperty("title").GetString()).IsEqualTo("The host rejected the request.");
        await Assert.That(body.GetProperty("subject").GetString()).IsEqualTo("/");
        await Assert.That(body.GetRawText().Contains("private.invalid", StringComparison.Ordinal)).IsFalse();
        await Assert.That(body.GetRawText().Contains("credential-value", StringComparison.Ordinal)).IsFalse();
    }

    [Test]
    public async Task MissingRequiredErrorArgumentsProduceAnExplicitInfrastructureProblemNotAMalformedStandardError()
    {
        await using var host = await HttpTests.TestHost.StartAsync(policy: new IncompleteErrorPolicy());
        using var response = await host.Client.GetAsync("/");
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.InternalServerError);
        await Assert.That(response.Content.Headers.ContentType?.ToString()).IsEqualTo("application/json; charset=utf-8");
        var body = RegistryJson.Parse(await response.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(body.GetProperty("type").GetString()).IsEqualTo("urn:xregistry-dotnet:problem:error_contract");
        await Assert.That(body.GetProperty("title").GetString()).IsEqualTo("The registry could not safely represent the error response.");
        await Assert.That(body.GetProperty("code").GetString()).IsEqualTo("error_contract");
        await Assert.That(body.TryGetProperty("args", out _)).IsFalse();
        await Assert.That(response.Headers.GetValues("Link").Single()).IsEqualTo("<https://public.example/registry>;rel=xregistry-root");
    }

    [Test]
    public async Task RequiredVersionFieldsAndUnknownDefaultIdsUseVersionAndResourceSubjectsRespectively()
    {
        var model = RegistryModel.Compile(RegistryJson.Parse("""
            {"groups":{"teams":{"singular":"team","resources":{"notes":{"singular":"note","hasdocument":false,
              "attributes":{"field":{"type":"string","required":true}}}}}}}
            """));
        await using var host = await HttpTests.TestHost.StartAsync(model: model);
        using var required = await host.Client.PutAsync("/teams/g/notes/n", new StringContent("{}", Encoding.UTF8, "application/json"));
        await AssertProblem(required, 400, "required_attribute_missing", "spec.md",
            "One or more mandatory attributes for \"/teams/g/notes/n/versions/1\" are missing: field.",
            "/teams/g/notes/n/versions/1", """{"list":"field"}""");
        using var created = await host.Client.PutAsync("/teams/g/notes/n", new StringContent("""{"field":"ok"}""", Encoding.UTF8, "application/json"));
        await Assert.That(created.StatusCode).IsEqualTo(HttpStatusCode.Created);
        using var unknown = await host.Client.PatchAsync("/teams/g/notes/n/meta",
            new StringContent("""{"defaultversionid":"absent"}""", Encoding.UTF8, "application/json"));
        await AssertProblem(unknown, 400, "unknown_id", "spec.md",
            "While processing \"/teams/g/notes/n\", the \"version\" with a \"versionid\" value of \"absent\" cannot be found.",
            "/teams/g/notes/n", """{"singular":"version","id":"absent"}""");
    }

    [Test]
    public async Task MissingVersionTargetAndMissingAncestorHaveDifferentCoreSubjects()
    {
        await using var host = await HttpTests.TestHost.StartAsync();
        const string resource = "/teams/g/notes/n";
        const string version = resource + "/versions/2";
        const string missing = resource + "/versions/absent";
        using var created = await host.Client.PutAsync(resource,
            new StringContent("""{"versions":{"1":{"name":"root"},"2":{"name":"retained"}}}""",
                Encoding.UTF8, "application/json"));
        await Assert.That(created.StatusCode).IsEqualTo(HttpStatusCode.Created);

        using var query = await host.Client.GetAsync(missing);
        await AssertProblem(query, 404, "not_found", "spec.md",
            $"The targeted entity ({missing}) cannot be found.", missing, "{}");

        using var rejected = await host.Client.PatchAsync(version,
            new StringContent("""{"ancestorid":"absent","name":"must not persist"}""", Encoding.UTF8, "application/json"));
        await AssertProblem(rejected, 400, "unknown_id", "spec.md",
            $"While processing \"{resource}\", the \"version\" with a \"versionid\" value of \"absent\" cannot be found.",
            resource, """{"singular":"version","id":"absent"}""");
        using var retained = await host.Client.GetAsync(version);
        await Assert.That(retained.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var metadata = RegistryJson.Parse(await retained.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(metadata.GetProperty("ancestorid").GetString()).IsEqualTo("1");
        await Assert.That(metadata.GetProperty("name").GetString()).IsEqualTo("retained");
    }

    [Test]
    [Arguments("not a media type")]
    [Arguments("application/json; charset=utf-8; CHARSET=utf-16")]
    [Arguments("application/*")]
    public async Task ResponseHeaderPreparationFailureRejectsTheWholeWriteWithoutACorrelationOrPartialState(string contentType)
    {
        await using var host = await HttpTests.TestHost.StartAsync();
        using var request = new HttpRequestMessage(HttpMethod.Put, "/teams/g/files/f")
        {
            Content = new ByteArrayContent([1, 2, 3])
        };
        request.Content.Headers.TryAddWithoutValidation("Content-Type", contentType);
        using var response = await host.Client.SendAsync(request);
        await AssertProblem(response, 400, "header_error", "http.md",
            "For \"/teams/g/files/f\", there was an error processing HTTP header \"Content-Type\": The Document Content-Type cannot be represented as an HTTP media type.",
            "/teams/g/files/f", """{"name":"Content-Type","error_detail":"The Document Content-Type cannot be represented as an HTTP media type"}""");
        await Assert.That(response.Headers.Contains("xRegistry-xregcorrelationid")).IsFalse();
        using var root = await host.Client.GetAsync("/");
        var metadata = RegistryJson.Parse(await root.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(metadata.GetProperty("teamscount").GetInt32()).IsEqualTo(0);
        await Assert.That(metadata.GetProperty("epoch").GetInt32()).IsEqualTo(0);
    }

    [Test]
    public async Task InvalidWotDocumentContentTypeIsRejectedBeforeDocumentParsing()
    {
        await using var host = await HttpTests.TestHost.StartAsync(model: WotRegistryProfiles.Compile(WotVersionProfile.SemVer));
        const string path = "/thingmodelgroups/g/thingmodels/m";
        const string detail = "The Document Content-Type cannot be represented as an HTTP media type";
        using var request = new HttpRequestMessage(HttpMethod.Put, path) { Content = new ByteArrayContent("{"u8.ToArray()) };
        request.Content.Headers.TryAddWithoutValidation("Content-Type", "application/*");
        using var response = await host.Client.SendAsync(request);
        await AssertProblem(response, 400, "header_error", "http.md",
            $"For \"{path}\", there was an error processing HTTP header \"Content-Type\": {detail}.",
            path, """{"name":"Content-Type","error_detail":"The Document Content-Type cannot be represented as an HTTP media type"}""");
        await Assert.That(response.Headers.Contains("xRegistry-xregcorrelationid")).IsFalse();
    }

    [Test]
    [Arguments("/teams/g")]
    [Arguments("/teams/g/files/f$details")]
    [Arguments("/teams/g/files/f/versions/1$details")]
    public async Task MetadataBodyRequestsRejectExtraRegistryHeadersWithTheExactHeaderName(string path)
    {
        await using var host = await HttpTests.TestHost.StartAsync();
        using var request = new HttpRequestMessage(HttpMethod.Put, path)
        {
            Content = new StringContent("{}", Encoding.UTF8, "application/json")
        };
        request.Headers.TryAddWithoutValidation("xRegistry-name", "extra");
        using var response = await host.Client.SendAsync(request);
        await AssertProblem(response, 400, "extra_xregistry_header", "http.md",
            $"For \"{path}\", xRegistry HTTP header \"xRegistry-name\" is not allowed on this request: Metadata-body requests must not contain xRegistry headers.",
            path, """{"name":"xRegistry-name","error_detail":"Metadata-body requests must not contain xRegistry headers"}""");
    }

    [Test]
    [Arguments("xRegistry-file")]
    [Arguments("xRegistry-filebase64")]
    public async Task DocumentBodyRequestsRejectInlineDocumentHeaders(string name)
    {
        await using var host = await HttpTests.TestHost.StartAsync();
        const string path = "/teams/g/files/f";
        using var request = new HttpRequestMessage(HttpMethod.Put, path) { Content = new ByteArrayContent([42]) };
        request.Headers.TryAddWithoutValidation(name, "AA==");
        using var rejected = await host.Client.SendAsync(request);
        await Assert.That(rejected.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        var problem = RegistryJson.Parse(await rejected.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(problem.GetProperty("code").GetString()).IsEqualTo("extra_xregistry_header");
        await Assert.That(problem.GetProperty("args").GetProperty("name").GetString()).IsEqualTo(name);
        using var missing = await host.Client.GetAsync(path);
        await Assert.That(missing.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
    }

    [Test]
    public async Task DocumentUrlRejectsBodyBytesAndWithoutUrlAnEmptyBodyReplacesTheDocument()
    {
        await using var host = await HttpTests.TestHost.StartAsync(documentReferencePolicy: new ReferencePolicy());
        const string path = "/teams/g/files/f";
        using var seed = await host.Client.PutAsync(path, new ByteArrayContent([1, 2, 3]));
        await Assert.That(seed.StatusCode).IsEqualTo(HttpStatusCode.Created);

        using var request = new HttpRequestMessage(HttpMethod.Put, path) { Content = new ByteArrayContent([42]) };
        request.Headers.TryAddWithoutValidation("xRegistry-fileurl", "https://documents.example/item");
        using var rejected = await host.Client.SendAsync(request);
        await Assert.That(rejected.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        var problem = RegistryJson.Parse(await rejected.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(problem.GetProperty("code").GetString()).IsEqualTo("bad_request");
        await AssertProblem(rejected, 400, "bad_request", "spec.md",
            "A non-null Document URL requires an empty HTTP body.", path,
            """{"error_detail":"A non-null Document URL requires an empty HTTP body"}""");
        using var retained = await host.Client.GetAsync(path);
        await Assert.That(Convert.ToHexString(await retained.Content.ReadAsByteArrayAsync())).IsEqualTo("010203");

        using var replaced = await host.Client.PutAsync(path, new ByteArrayContent([]));
        await Assert.That(replaced.StatusCode).IsEqualTo(HttpStatusCode.OK);
        using var empty = await host.Client.GetAsync(path);
        await Assert.That(empty.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(await empty.Content.ReadAsByteArrayAsync()).IsEmpty();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task DocumentUrlUses303AndAnEmptyBodyWithHostPolicyRatherThanProxyFetching(bool exactVersion)
    {
        var policy = new ReferencePolicy();
        await using var host = await HttpTests.TestHost.StartAsync(documentReferencePolicy: policy);
        using var created = await host.Client.PutAsync("/teams/g/files/f$details",
            new StringContent("""{"contenttype":"text/plain","fileurl":"https://documents.example/item"}""", Encoding.UTF8, "application/json"));
        await Assert.That(created.StatusCode).IsEqualTo(HttpStatusCode.Created);
        using var handler = new HttpClientHandler { AllowAutoRedirect = false };
        using var client = new HttpClient(handler) { BaseAddress = host.Client.BaseAddress };
        var path = exactVersion ? "/teams/g/files/f/versions/1" : "/teams/g/files/f";
        using var response = await client.GetAsync(path);
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.SeeOther);
        await Assert.That(response.Headers.Location!.AbsoluteUri).IsEqualTo("https://documents.example/item");
        await Assert.That(RegistryHeaderEncoding.Decode(response.Headers.GetValues("xRegistry-fileurl").Single()))
            .IsEqualTo(response.Headers.Location.AbsoluteUri);
        await Assert.That((await response.Content.ReadAsByteArrayAsync()).Length).IsEqualTo(0);
        await Assert.That(response.Headers.GetValues("xRegistry-fileid").Single()).IsEqualTo("f");
        await Assert.That(response.Headers.GetValues("xRegistry-versionid").Single()).IsEqualTo("1");
        await Assert.That(RegistryHeaderEncoding.Decode(response.Headers.GetValues("xRegistry-self").Single()))
            .IsEqualTo("https://public.example/registry" + path);
        await Assert.That(RegistryHeaderEncoding.Decode(response.Headers.GetValues("xRegistry-detailsurl").Single()))
            .IsEqualTo("https://public.example/registry" + path + "$details");
        await Assert.That(response.Headers.Contains("xRegistry-versionsurl")).IsEqualTo(!exactVersion);
        await Assert.That(response.Content.Headers.ContentDisposition!.DispositionType).IsEqualTo("attachment");
        await Assert.That(response.Content.Headers.ContentDisposition!.FileName!.Trim('"')).IsEqualTo("f");
        await Assert.That(policy.Calls).IsGreaterThanOrEqualTo(2);
    }

    [Test]
    public async Task DocumentUrlCreationReturnsResourceLocationAndNewVersionIdentity()
    {
        var policy = new ReferencePolicy();
        await using var host = await HttpTests.TestHost.StartAsync(documentReferencePolicy: policy);
        using var handler = new HttpClientHandler { AllowAutoRedirect = false };
        using var client = new HttpClient(handler) { BaseAddress = host.Client.BaseAddress };
        using var request = new HttpRequestMessage(HttpMethod.Put, "/teams/g/files/f")
        {
            Content = new ByteArrayContent([])
        };
        request.Headers.TryAddWithoutValidation("xRegistry-fileurl", "https://documents.example/item");

        using var response = await client.SendAsync(request);
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Created);
        await Assert.That(response.Headers.Location!.AbsoluteUri).IsEqualTo("https://public.example/registry/teams/g/files/f");
        await Assert.That(response.Content.Headers.ContentLocation!.AbsoluteUri)
            .IsEqualTo("https://public.example/registry/teams/g/files/f/versions/1");
        await Assert.That(RegistryHeaderEncoding.Decode(response.Headers.GetValues("xRegistry-self").Single()))
            .IsEqualTo(response.Headers.Location.AbsoluteUri);
        foreach (var locator in new[] { "xRegistry-fileurl", "xRegistry-documenturl" })
        {
            await Assert.That(RegistryHeaderEncoding.Decode(response.Headers.GetValues(locator).Single()))
                .IsEqualTo("https://documents.example/item");
        }
        await Assert.That(response.Content.Headers.ContentDisposition!.FileName!.Trim('"')).IsEqualTo("f");
        await Assert.That((await response.Content.ReadAsByteArrayAsync()).Length).IsEqualTo(0);

        using var metadata = await client.GetAsync("/teams/g/files/f/versions/1$details");
        await Assert.That(metadata.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var self = RegistryJson.Parse(await metadata.Content.ReadAsByteArrayAsync()).RootElement.GetProperty("self").GetString();
        await Assert.That(self).IsEqualTo(response.Content.Headers.ContentLocation!.AbsoluteUri + "$details");
    }

    [Test]
    public async Task DocumentUrlResourcePostReturnsCreatedVersionWithoutRedirect()
    {
        var policy = new ReferencePolicy();
        await using var host = await HttpTests.TestHost.StartAsync(documentReferencePolicy: policy);
        using var handler = new HttpClientHandler { AllowAutoRedirect = false };
        using var client = new HttpClient(handler) { BaseAddress = host.Client.BaseAddress };
        using var request = new HttpRequestMessage(HttpMethod.Post, "/teams/g/files/f")
        {
            Content = new ByteArrayContent([])
        };
        request.Headers.TryAddWithoutValidation("xRegistry-versionid", "v1");
        request.Headers.TryAddWithoutValidation("xRegistry-fileurl", "https://documents.example/item");

        using var response = await client.SendAsync(request);
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Created);
        await Assert.That(response.Headers.Location!.AbsoluteUri).IsEqualTo("https://public.example/registry/teams/g/files/f/versions/v1");
        await Assert.That(response.Content.Headers.ContentLocation!.AbsoluteUri)
            .IsEqualTo(response.Headers.Location.AbsoluteUri);
        await Assert.That(RegistryHeaderEncoding.Decode(response.Headers.GetValues("xRegistry-self").Single()))
            .IsEqualTo(response.Headers.Location.AbsoluteUri);
        await Assert.That(response.Headers.GetValues("xRegistry-documenturl").Single()).IsEqualTo("https://documents.example/item");
        await Assert.That(response.Content.Headers.ContentDisposition!.FileName!.Trim('"')).IsEqualTo("f");
        await Assert.That(await response.Content.ReadAsByteArrayAsync()).IsEmpty();
    }

    [Test]
    public async Task ReadonlyMetaUses400AndIdentifiesMetaBeforeReadingOrMutatingStorage()
    {
        var persistence = new ReadonlyPersistence();
        await using var host = await HttpTests.TestHost.StartAsync(persistence: persistence);
        using var response = await host.Client.PatchAsync("/teams/g/notes/n/meta",
            new StringContent("{}", Encoding.UTF8, "application/json"));
        await AssertProblem(response, 400, "readonly", "spec.md",
            "Updating a read-only entity (/teams/g/notes/n/meta) is not allowed.", "/teams/g/notes/n/meta", "{}");
        await Assert.That(persistence.Calls).IsEqualTo(0);
    }

    [Test]
    public async Task MalformedTypedXidsUseTheXidCatalogWithoutASecondUriDecode()
    {
        var model = RegistryModel.Compile(RegistryJson.Parse("""
            {"attributes":{"ref":{"type":"xid","target":"/teams"}},"groups":{"teams":{"singular":"team"}}}
            """));
        await using var host = await HttpTests.TestHost.StartAsync(model: model);
        using var response = await host.Client.PatchAsync("/",
            new StringContent("""{"ref":"/teams/a%252F"}""", Encoding.UTF8, "application/json"));
        await AssertProblem(response, 400, "malformed_xid", "spec.md",
            "For \"https://public.example/registry\", the specified XID value (/teams/a%252F) is malformed: The attribute has the wrong scalar type or is outside its allowed enumeration.",
            "https://public.example/registry",
            """{"xid":"/teams/a%252F","error_detail":"The attribute has the wrong scalar type or is outside its allowed enumeration"}""");
        using var unchanged = await host.Client.GetAsync("/");
        await Assert.That(RegistryJson.Parse(await unchanged.Content.ReadAsByteArrayAsync()).RootElement.GetProperty("epoch").GetInt32()).IsEqualTo(0);
    }

    [Test]
    [Arguments("teams/id", "malformed_xid")]
    [Arguments("/unknown/id", "malformed_xid")]
    [Arguments("/teams/id/unknown/resource", "malformed_xid")]
    [Arguments("/teams/id", "invalid_attribute")]
    public async Task InvalidTypedXidsUseMalformedXidWhileValidTargetMismatchRemainsInvalidAttribute(
        string xid, string expectedCode)
    {
        var model = RegistryModel.Compile(RegistryJson.Parse("""
            {"attributes":{"ref":{"type":"xid","target":"/teams/notes"}},
             "groups":{"teams":{"singular":"team","resources":{"notes":{"singular":"note"}}}}}
            """));
        await using var host = await HttpTests.TestHost.StartAsync(model: model);
        using var response = await host.Client.PatchAsync("/",
            new StringContent("{\"ref\":\"" + xid + "\"}", Encoding.UTF8, "application/json"));

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        var problem = RegistryJson.Parse(await response.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(problem.GetProperty("code").GetString()).IsEqualTo(expectedCode);
        if (expectedCode == "malformed_xid")
        {
            await Assert.That(problem.GetProperty("args").GetProperty("xid").GetString()).IsEqualTo(xid);
        }

        using var unchanged = await host.Client.GetAsync("/");
        await Assert.That(RegistryJson.Parse(await unchanged.Content.ReadAsByteArrayAsync()).RootElement
            .GetProperty("epoch").GetInt32()).IsEqualTo(0);
    }

    [Test]
    public async Task DeclaredTypedXidCanPointToAnAbsentResourceAndKeepsItsCase()
    {
        var model = RegistryModel.Compile(RegistryJson.Parse("""
            {"attributes":{"ref":{"type":"xid","target":"/teams/notes"}},
             "groups":{"teams":{"singular":"team","resources":{"notes":{"singular":"note"}}}}}
            """));
        await using var host = await HttpTests.TestHost.StartAsync(model: model);
        const string xid = "/teams/Group/notes/Missing";
        using var updated = await host.Client.PatchAsync("/",
            new StringContent($$"""{"ref":"{{xid}}"}""", Encoding.UTF8, "application/json"));
        updated.EnsureSuccessStatusCode();

        using var stored = await host.Client.GetAsync("/");
        stored.EnsureSuccessStatusCode();
        var metadata = RegistryJson.Parse(await stored.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(metadata.GetProperty("ref").GetString()).IsEqualTo(xid);
        using var absent = await host.Client.GetAsync(xid);
        await Assert.That(absent.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
    }

    [Test]
    public async Task MetadataBodyReadFailureReturnsParsingDataWithoutExecutingTheWrite()
    {
        await using var host = await HttpTests.TestHost.StartAsync(started: context =>
        {
            if (context.Request.Method == "PATCH")
            {
                context.Request.Body = new FailingMetadataBody();
            }
        });
        const string path = "/teams/g";
        using var created = await host.Client.PutAsync(path,
            new StringContent("""{"name":"retained"}""", Encoding.UTF8, "application/json"));
        created.EnsureSuccessStatusCode();
        var before = await host.Client.GetStringAsync(path);

        using var rejected = await host.Client.PatchAsync(path,
            new StringContent("""{"name":"not written"}""", Encoding.UTF8, "application/json"));
        await Assert.That(rejected.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        var problem = RegistryJson.Parse(await rejected.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(problem.GetProperty("code").GetString()).IsEqualTo("parsing_data");
        await Assert.That((await rejected.Content.ReadAsStringAsync()).Contains("private fixture detail",
            StringComparison.Ordinal)).IsFalse();
        await Assert.That(await host.Client.GetStringAsync(path)).IsEqualTo(before);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ReadInfrastructureFailuresUseDataRetrievalErrorWithoutLeakingStorageDetails(bool corruptSnapshot)
    {
        await using var host = await HttpTests.TestHost.StartAsync(persistence: new FailingReadPersistence(corruptSnapshot));
        using var response = await host.Client.GetAsync("/");
        await AssertProblem(response, 500, "data_retrieval_error", "spec.md",
            "The server was unable to retrieve all of the requested data.", "/", "{}");
        await Assert.That((await response.Content.ReadAsStringAsync()).Contains("credential-value", StringComparison.Ordinal)).IsFalse();
    }

    [Test]
    public async Task ChunkedDocumentOverflowIsAQualifiedRequest413RatherThanAResponse406()
    {
        await using var host = await HttpTests.TestHost.StartAsync(limits: new() { MaxDocumentBytes = 1 });
        using var content = new StreamContent(new NonSeekableBody([1, 2]));
        using var response = await host.Client.PutAsync("/teams/g/files/f", content);
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.RequestEntityTooLarge);
        await Assert.That(RegistryJson.Parse(await response.Content.ReadAsByteArrayAsync()).RootElement.GetProperty("code").GetString())
            .IsEqualTo("request_too_large");
        using var unchanged = await host.Client.GetAsync("/");
        await Assert.That(RegistryJson.Parse(await unchanged.Content.ReadAsByteArrayAsync()).RootElement.GetProperty("teamscount").GetInt32()).IsEqualTo(0);
    }

    [Test]
    public async Task ProcessingQuotaFailureIsQualifiedRatherThanMisusingTheResponseSizeCatalog()
    {
        await using var host = await HttpTests.TestHost.StartAsync(limits: new() { MaxEntityOperations = 3 });
        using var response = await host.Client.PutAsync("/teams/g", new StringContent("{}", Encoding.UTF8, "application/json"));
        await Assert.That((int)response.StatusCode).IsEqualTo(422);
        var body = RegistryJson.Parse(await response.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(body.GetProperty("type").GetString()).IsEqualTo("urn:xregistry-dotnet:problem:operation_limit");
        await Assert.That(body.GetProperty("code").GetString()).IsEqualTo("operation_limit");
        await Assert.That(body.GetProperty("title").GetString()).IsEqualTo("The operation exceeds the host's finite processing or persistence budget.");
        await Assert.That(response.Headers.Contains("xRegistry-xregcorrelationid")).IsFalse();
    }

    internal static async Task AssertProblem(HttpResponseMessage response, int status, string code, string document,
        string title, string subject, string arguments)
    {
        await Assert.That((int)response.StatusCode).IsEqualTo(status);
        await Assert.That(response.Content.Headers.ContentType!.MediaType).IsEqualTo("application/json");
        await Assert.That(response.Content.Headers.ContentType.CharSet).IsEqualTo("utf-8");
        var body = RegistryJson.Parse(await response.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(body.GetProperty("type").GetString()).IsEqualTo("https://github.com/xregistry/spec/blob/main/core/" + document + "#" + code);
        await Assert.That(body.GetProperty("code").GetString()).IsEqualTo(code);
        await Assert.That(body.GetProperty("title").GetString()).IsEqualTo(title);
        await Assert.That(body.GetProperty("subject").GetString()).IsEqualTo(subject);
        await Assert.That(body.GetProperty("status").GetInt32()).IsEqualTo(status);
        var expected = RegistryJson.Parse(arguments).RootElement;
        var actual = body.TryGetProperty("args", out var values) ? values.EnumerateObject().Select(Pair).ToArray() : [];
        await Assert.That(actual).IsEquivalentTo(expected.EnumerateObject().Select(Pair).ToArray(), StringComparer.Ordinal);
        await Assert.That(response.Headers.GetValues("Link").Single()).IsEqualTo("<https://public.example/registry>;rel=xregistry-root");
        static string Pair(JsonProperty property) => property.Name + "=" + property.Value.GetString();
    }

    private static async Task EnablePagination(HttpTests.TestHost host)
    {
        using var response = await host.Client.PatchAsync("/capabilities",
            new StringContent("""{"pagination":true}""", Encoding.UTF8, "application/json"));
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
    }

    private sealed class Permit : IRegistryAuthorizationPolicy
    {
        public ValueTask<bool> AuthorizeAsync(ClaimsPrincipal caller, RegistryAccess access, RegistryPath path,
            CancellationToken cancellationToken = default) => ValueTask.FromResult(true);
    }

    private sealed class GenericErrorPolicy(string explanation) : IRegistryAuthorizationPolicy
    {
        public ValueTask<bool> AuthorizeAsync(ClaimsPrincipal caller, RegistryAccess access, RegistryPath path,
            CancellationToken cancellationToken = default) =>
            throw new RegistryException(new("bad_request", path.EscapedPath, explanation));
    }

    private sealed class SensitivePolicy : IRegistryAuthorizationPolicy
    {
        public ValueTask<bool> AuthorizeAsync(ClaimsPrincipal caller, RegistryAccess access, RegistryPath path,
            CancellationToken cancellationToken = default) =>
            throw new RegistryException(new("policy_rejected", "https://private.invalid/internal",
                "Authorization failed for https://private.invalid/?token=credential-value"));
    }

    private sealed class IncompleteErrorPolicy : IRegistryAuthorizationPolicy
    {
        public ValueTask<bool> AuthorizeAsync(ClaimsPrincipal caller, RegistryAccess access, RegistryPath path,
            CancellationToken cancellationToken = default) =>
            throw new RegistryException(new("invalid_attribute", "/", "A policy omitted the mandatory name argument."));
    }

    private sealed class ReferencePolicy : IRegistryDocumentReferencePolicy
    {
        internal int Calls { get; private set; }
        public ValueTask AuthorizeAsync(ClaimsPrincipal caller, Uri reference, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Calls++;
            if (reference.AbsoluteUri != "https://documents.example/item")
            {
                throw new RegistryException(new("forbidden", "/", "The Document location is not authorized."));
            }

            return ValueTask.CompletedTask;
        }
    }

    private sealed class ReadonlyPersistence : IRegistryPersistence
    {
        internal int Calls { get; private set; }
        public bool IsReadOnly => true;
        public ValueTask<IRegistrySnapshot> ReadSnapshotAsync(CancellationToken cancellationToken = default)
        {
            Calls++;
            throw new InvalidOperationException("Readonly write rejection must precede storage access.");
        }

        public ValueTask<IRegistryCommit> PrepareAsync(long expectedGeneration, IReadOnlyList<RegistryMutation> mutations,
            CancellationToken cancellationToken = default)
        {
            Calls++;
            throw new InvalidOperationException("Readonly writes must never prepare storage.");
        }
    }

    private sealed class FailingReadPersistence(bool corruptSnapshot) : IRegistryPersistence
    {
        public bool IsReadOnly => false;
        public ValueTask<IRegistrySnapshot> ReadSnapshotAsync(CancellationToken cancellationToken = default) =>
            throw (corruptSnapshot
                ? new InvalidDataException("Storage failed at https://private.invalid/?token=credential-value")
                : new IOException("Storage failed at https://private.invalid/?token=credential-value"));
        public ValueTask<IRegistryCommit> PrepareAsync(long expectedGeneration, IReadOnlyList<RegistryMutation> mutations,
            CancellationToken cancellationToken = default) => throw new InvalidOperationException("No write is expected.");
    }

    private sealed class NonSeekableBody(byte[] bytes) : MemoryStream(bytes)
    {
        public override bool CanSeek => false;
    }

    private sealed class FailingMetadataBody : MemoryStream
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.FromException<int>(new IOException("private fixture detail"));
    }
}
