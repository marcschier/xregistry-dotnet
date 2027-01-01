// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text;
using System.Text.Json;
using TUnit.Assertions;
using TUnit.Core;

namespace XRegistry.Federation.Tests;

public sealed class MqttNativeRequestTests
{
    [Test]
    [Arguments("read/", "{}", "/", null, false)]
    [Arguments("model/read", """{"body":null}""", "/", "model", false)]
    [Arguments("document/read/gs/%67/rs/r", """{"body":{}}""", "/gs/%67/rs/r", null, true)]
    [Arguments("read/discovery/main", "", "/discovery/main", null, false)]
    public async Task RoutingRetainsTheExactTargetAndOmitsEmptyArguments(string route, string body, string target,
        string? surface, bool document)
    {
        var request = MqttNativeRequest.Decode("site/Line%2F1", "site/Line%2F1/" + route, Encoding.UTF8.GetBytes(body), new());
        await Assert.That(request.AuthoredTarget).IsEqualTo(target);
        await Assert.That(request.Surface).IsEqualTo(surface);
        await Assert.That(request.DocumentView).IsEqualTo(document);
        await Assert.That(request.Body.ValueKind).IsEqualTo(JsonValueKind.Undefined);
    }

    [Test]
    public async Task NativeTopicLimitCountsTheCompleteUtf8RouteWithoutReencodingTheTarget()
    {
        const string suffix = "/read/gs/g/rs/%41/versions/v";
        var prefix = "\u00e9/" + new string('a', ushort.MaxValue - 3 - suffix.Length);
        var target = "/gs/g/rs/%41/versions/v";
        var exact = MqttNativeRequest.Topic(prefix, "read", target, null, false);
        await Assert.That(exact).IsEqualTo(prefix + suffix);
        await Assert.That(Encoding.UTF8.GetByteCount(exact)).IsEqualTo(ushort.MaxValue);
        var failure = await Assert.That(() => MqttNativeRequest.Topic(prefix, "read", target + "1", null, false))
            .Throws<RegistryException>();
        await Assert.That(failure!.Diagnostic.Code).IsEqualTo("bad_request");
    }

    [Test]
    [Arguments("read/gs/.", "malformed_xid")]
    [Arguments("read/gs/..", "malformed_xid")]
    [Arguments("read/gs/g#fragment", "malformed_xid")]
    [Arguments("read/gs/g$doc", "malformed_xid")]
    [Arguments("read/gs/g?doc", "malformed_xid")]
    [Arguments("read/gs/g/", "malformed_xid")]
    [Arguments("read//gs", "malformed_xid")]
    [Arguments("model/read/", "bad_request")]
    [Arguments("document/", "bad_request")]
    [Arguments("process/gs/g", "unsupported_operation")]
    public async Task NativeTopicsRejectMisplacedServiceTargetsAndHttpSuffixes(string route, string code)
    {
        var failure = await Assert.That(() => MqttNativeRequest.Decode("site", "site/" + route, [], new()))
            .Throws<RegistryException>();
        await Assert.That(failure!.Diagnostic.Code).IsEqualTo(code);
    }

    [Test]
    [Arguments("""{"operation":"read","target":"invalid","body":null}""", "malformed_xid")]
    [Arguments("""{"operation":"options","target":"invalid","body":{}}""", "malformed_xid")]
    [Arguments("""{"operation":"delete","target":"/gs/g/rs","body":{"a":{"epoch":1}}}""", "misplaced_epoch")]
    [Arguments("""{"operation":"read","target":"invalid","flags":{"limit":5}}""", "bad_request")]
    [Arguments("""{"operation":"read","target":"invalid","flags":{"unknown":true}}""", "bad_request")]
    [Arguments("""{"operation":"read","target":"invalid","flags":{"binary":false}}""", "bad_request")]
    [Arguments("""{"operation":"read","target":"invalid","flags":{"collections":false}}""", "bad_request")]
    [Arguments("""{"operation":"read","target":"invalid","flags":{"doc":false}}""", "bad_request")]
    [Arguments("""{"operation":"read","target":"invalid","page":{}}""", "bad_request")]
    [Arguments("""{"operation":"read","target":"invalid","page":{"cursor":""}}""", "bad_request")]
    [Arguments("""{"operation":"read","target":"invalid","page":{"limit":0}}""", "bad_request")]
    [Arguments("""{"operation":"read","target":"invalid","page":{"limit":-1}}""", "bad_request")]
    [Arguments("""{"operation":"read","target":"invalid","page":{"limit":1.0}}""", "bad_request")]
    [Arguments("""{"operation":"read","target":"invalid","page":{"limit":1e0}}""", "bad_request")]
    [Arguments("""{"operation":"read","target":"invalid","page":{"limit":"10"}}""", "bad_request")]
    [Arguments("""{"operation":"read","target":"invalid","page":{"limit":18446744073709551616}}""", "bad_request")]
    [Arguments("""{"operation":"read","target":"invalid","page":{"limit":1,"cursor":"cursor"}}""", "bad_request")]
    [Arguments("""{"operation":"read","target":"invalid","page":{"limit":1}}""", "malformed_xid")]
    [Arguments("""{"operation":"read","target":"/gs/g/rs/r$details"}""", "malformed_xid")]
    [Arguments("""{"operation":"read","target":"/model"}""", "malformed_xid")]
    [Arguments("""{"operation":"read","target":"/gs/g","surface":"model"}""", "bad_request")]
    [Arguments("""{"operation":"delete","target":"/gs/g","view":"document"}""", "bad_request")]
    [Arguments("""{"operation":"delete","target":"/gs/g","body":{}}""", "bad_request")]
    [Arguments("""{"operation":"delete","target":"/gs/g","body":null}""", "bad_request")]
    [Arguments("""{"operation":"delete","target":"/gs","page":{"cursor":"x"}}""", "bad_request")]
    [Arguments("""{"operation":"read","target":"/gs/g","page":{"cursor":"x"}}""", "pagination_noncollection")]
    [Arguments("""{"operation":"read","target":"/gs/g","flags":{"epoch":3}}""", "bad_flag")]
    [Arguments("""{"operation":"replace","target":"invalid","view":"document","body":{"document":{"base64":"AB=="}}}""", "bad_request")]
    [Arguments("""{"operation":"replace","target":"invalid","view":"document","body":{"document":{"base64":"","url":"https://example.test/a"}}}""", "bad_request")]
    [Arguments("""{"operation":"replace","target":"invalid","view":"document","body":{"document":{"base64":"","contenttype":"text/*"}}}""", "malformed_xid")]
    [Arguments("""{"operation":"replace","target":"invalid","view":"document","body":{"document":{"base64":"","contenttype":null}}}""", "bad_request")]
    [Arguments("""{"operation":"replace","target":"/gs/g/rs/r/versions/v","view":"document","body":{"document":{"base64":"","contenttype":42}}}""", "bad_request")]
    [Arguments("""{"operation":"replace","target":"invalid","view":"document","body":{"document":{"base64":""},"metadata":{"contenttype":"text/plain"}}}""", "malformed_xid")]
    [Arguments("""{"operation":"replace","target":"invalid","view":"document","body":{"document":{"url":"../invalid%XX"}}}""", "bad_request")]
    [Arguments("""{"operation":"replace","target":"invalid","view":"document","body":{"document":{"base64":"AP8="}}}""", "malformed_xid")]
    public async Task BindingShapeErrorsPrecedeTargetAndApplicabilityErrors(string json, string expected)
    {
        var exception = await Assert.That(() => Parse(json)).Throws<RegistryException>();
        await Assert.That(exception!.Diagnostic.Code).IsEqualTo(expected);
    }

    [Test]
    public async Task NativePageRetainsAnExactLimitAndTheOriginalTargetForContinuation()
    {
        const string authored = "/gs/%67/rs";
        var omitted = Parse($$$"""
            {"operation":"read","target":"{{{authored}}}","flags":{"filter":[["name=a","name=b"],["name=c"]]},"page":{"limit":18446744073709551615}}
            """);
        var explicitMetadata = Parse($$$"""
            {"operation":"read","target":"{{{authored}}}","view":"metadata","page":{"cursor":"opaque-token"}}
            """);
        await Assert.That(omitted.AuthoredTarget).IsEqualTo(authored);
        await Assert.That(omitted.Target.Kind).IsEqualTo(RegistryPathKind.ResourceCollection);
        await Assert.That(omitted.Target.GroupId!.Value).IsEqualTo("g");
        await Assert.That(omitted.Page!.Limit).IsEqualTo((ulong?)ulong.MaxValue);
        await Assert.That(omitted.Flags.GetProperty("filter")[0][1].GetString()).IsEqualTo("name=b");
        await Assert.That(omitted.DocumentView).IsEqualTo(explicitMetadata.DocumentView);
        await Assert.That(explicitMetadata.Page!.Cursor).IsEqualTo("opaque-token");
    }

    [Test]
    [Arguments("""{"operation":"read","target":"/gs/g/notes/n","view":"document"}""", "/gs/g/notes/n", false)]
    [Arguments("""{"operation":"read","target":"/gs/g/files/f","view":"document"}""", "/gs/g/files/f", true)]
    [Arguments("""{"operation":"read","target":"/gs/g/files/f"}""", "/gs/g/files/f$details", false)]
    [Arguments("""{"operation":"delete","target":"/gs/g/files/f/versions/v1"}""", "/gs/g/files/f/versions/v1", false)]
    [Arguments("""{"operation":"options","target":"/gs/nonexistent/files/nonexistent"}""", "/gs/nonexistent/files/nonexistent$details", false)]
    [Arguments("""{"operation":"read","target":"/","surface":"discovery"}""", "/.xregistry", false)]
    public async Task NativeAddressComesFromTheModelAndDoesNotLookUpEntities(string json, string expected, bool document)
    {
        var address = Parse(json).ResolveAddress(Model());
        await Assert.That(address.Path.EscapedPath).IsEqualTo(expected);
        await Assert.That(address.IsDocument).IsEqualTo(document);
    }

    [Test]
    [Arguments("""{"operation":"options","target":"/gs/g/notes/n","view":"document"}""", "bad_request")]
    [Arguments("""{"operation":"replace","target":"/gs/g/notes/n","view":"document","body":{"document":{"base64":""}}}""", "bad_request")]
    [Arguments("""{"operation":"options","target":"/unmodeled"}""", "unknown_group_type")]
    [Arguments("""{"operation":"read","target":"/gs/g/unknown/r"}""", "unknown_resource_type")]
    public async Task UnsupportedAddressesAreDistinguishedFromUnknownModelTypes(string json, string expected)
    {
        var request = Parse(json);
        var error = await Assert.That(() => request.ResolveAddress(Model())).Throws<RegistryException>();
        await Assert.That(error!.Diagnostic.Code).IsEqualTo(expected);
    }

    [Test]
    [Arguments("""{"operation":"read","target":"/gs/%67/rs","view":"metadata","page":{"cursor":"opaque"},"flags":{"inline":["meta"],"filter":[["name=a","name=\u0062"]]}}""", true)]
    [Arguments("""{"operation":"read","target":"/gs/g/rs","page":{"cursor":"opaque"},"flags":{"inline":["meta"],"filter":[["name=a","name=b"]]}}""", false)]
    [Arguments("""{"operation":"read","target":"/gs/%67/rs","page":{"cursor":"opaque"},"flags":{"inline":["meta"],"filter":[["name=b","name=a"]]}}""", false)]
    [Arguments("""{"operation":"read","target":"/gs/%67/rs","page":{"cursor":"opaque"},"flags":{"filter":[["name=a","name=b"]]}}""", false)]
    public async Task ContinuationComparesAuthoredTargetAndOrderedDecodedFlags(string json, bool valid)
    {
        var first = Parse("""
            {"operation":"read","target":"/gs/%67/rs","page":{"limit":5},"flags":{"filter":[["name=a","name=b"]],"inline":["meta"]}}
            """);
        await Assert.That(first.MatchesContinuation(Parse(json), new(), CancellationToken.None)).IsEqualTo(valid);
        var noFlags = Parse("""{"operation":"read","target":"/gs","page":{"limit":5}}""");
        var emptyFlags = Parse("""{"operation":"read","target":"/gs","page":{"cursor":"opaque"},"flags":{}}""");
        await Assert.That(noFlags.MatchesContinuation(emptyFlags, new(), CancellationToken.None)).IsTrue();
    }

    private static RegistryModel Model() => RegistryModel.Compile(RegistryJson.Parse("""
        {"groups":{"gs":{"singular":"g","resources":{
            "notes":{"singular":"note","hasdocument":false},"files":{"singular":"file","hasdocument":true}}}}}
        """));

    [Test]
    public async Task ZeroByteDocumentDoesNotBecomeMissingAndCoreMetadataStaysSeparate()
    {
        var request = Parse("""
            {"operation":"replace","target":"/gs/g/rs/r/versions/v1","view":"document",
             "body":{"document":{"base64":"","contenttype":"application/octet-stream"},"metadata":{"epoch":3,"name":null}}}
            """);
        await Assert.That(request.DocumentView).IsTrue();
        await Assert.That(request.Body.GetProperty("document").GetProperty("base64").GetString()).IsEqualTo("");
        await Assert.That(request.Body.GetProperty("metadata").GetProperty("name").ValueKind).IsEqualTo(JsonValueKind.Null);
        await Assert.That(request.Body.GetProperty("metadata").GetProperty("epoch").GetInt32()).IsEqualTo(3);
    }

    [Test]
    public async Task RelativeDocumentReferenceKeepsItsAuthoredSpellingForCorePolicy()
    {
        var request = Parse("""
            {"operation":"replace","target":"/gs/g/rs/r/versions/v1","view":"document",
             "body":{"document":{"url":"../data%2farchive?part=1"}}}
            """);
        await Assert.That(request.Body.GetProperty("document").GetProperty("url").GetString())
            .IsEqualTo("../data%2farchive?part=1");
    }

    private static MqttNativeRequest Parse(string json) => MqttNativeRequest.Parse(Encoding.UTF8.GetBytes(json), new());
}
