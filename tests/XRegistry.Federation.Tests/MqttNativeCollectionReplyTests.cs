// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text;
using System.Text.Json;
using TUnit.Assertions;
using TUnit.Core;

namespace XRegistry.Federation.Tests;

public sealed class MqttNativeCollectionReplyTests
{
    [Test]
    [Arguments("a", """[]""")]
    [Arguments("A", """[]""")]
    [Arguments("b", """[{"rel":"self","cursor":"second","offset":2}]""")]
    [Arguments("b", """[{"rel":"self","cursor":"second","count":3}]""")]
    [Arguments("b", """[{"rel":"next","cursor":"second"}]""")]
    public async Task IndividuallyValidPagesCanContradictEarlierMembersOrLinks(string key, string links)
    {
        var initial = MqttNativeRequest.Parse("""{"operation":"read","target":"/gs","page":{"limit":1}}"""u8, new());
        var continuation = MqttNativeRequest.Parse("""{"operation":"read","target":"/gs","page":{"cursor":"second"}}"""u8, new());
        var first = MqttNativeCollectionReply.Parse("""
            {"result":{"value":{"a":{}},"order":["a"],"page":{"links":[{"rel":"next","cursor":"second","count":2,"offset":1}]}}}
            """u8, initial, new());
        var second = MqttNativeCollectionReply.Parse(Encoding.UTF8.GetBytes($$$$"""
            {"result":{"value":{"{{{{key}}}}":{}},"order":["{{{{key}}}}"],"page":{"links":{{{{links}}}}}}}
            """), continuation, new(), continuationLimit: 1);
        var chain = new MqttNativeCollectionReply.PageChain();
        var budget = new FederationReadBudget();
        await Assert.That(chain.Accept(first.Result, budget, default)).IsEqualTo("second");
        await Check.Error(() => chain.Accept(second.Result, budget, default), FederationErrorCode.InconsistentSnapshot);
    }

    [Test]
    public async Task ProducerPagesKeepTheViewPinSeparateFromEachSupplyingRegistry()
    {
        var chain = new MqttNativeCollectionReply.PageChain();
        var budget = new FederationReadBudget();
        foreach (var first in new[] { true, false })
        {
            var page = first ? """{"limit":1}""" : """{"cursor":"second"}""";
            var request = MqttNativeRequest.Parse(Encoding.UTF8.GetBytes(
                $$"""{"operation":"read","target":"/gs/g/rs","page":{{page}} }"""), new());
            var id = first ? "a" : "b";
            var label = first ? "first-source" : "second-source";
            var links = first ? """[{"rel":"next","cursor":"second","offset":1}]""" : "[]";
            var payload = Encoding.UTF8.GetBytes($$$$"""
                {"result":{"value":{"{{{{id}}}}":{}},"order":["{{{{id}}}}"],"page":{"links":{{{{links}}}}},
                 "origin":{"source":"view","selectedxid":"/gs/g/rs","revision":"view-pin"},
                 "memberorigins":{"{{{{id}}}}":{"source":"{{{{label}}}}","revision":"same-spelling",
                 "registryuri":"urn:test:shared","selectedxid":"/sources/{{{{id}}}}/items/item"}}} }
                """);
            var result = MqttNativeCollectionReply.Parse(payload, request, new(), continuationLimit: first ? null : 1UL).Result;
            MqttCatalogOriginExpectation.ValidateIdentities(result, request.Target,
                (_, member) => member is null ? null : "urn:test:shared", true, default);
            await Assert.That(chain.Accept(result, budget, default)).IsEqualTo(first ? "second" : null);
            var origin = result.GetProperty("memberorigins").GetProperty(id);
            await Assert.That(origin.GetProperty("source").GetString()).IsEqualTo(label);
            await Assert.That(origin.GetProperty("selectedxid").GetString()).IsEqualTo($"/sources/{id}/items/item");
        }
    }

    [Test]
    [Arguments("source-a", "pin-2")]
    [Arguments("source-b", "pin-1")]
    public async Task PageChainRejectsChangedCollectionOriginOrPin(string source, string pin)
    {
        var initial = MqttNativeRequest.Parse("""{"operation":"read","target":"/gs","page":{"limit":1}}"""u8, new());
        var continuation = MqttNativeRequest.Parse("""{"operation":"read","target":"/gs","page":{"cursor":"next"}}"""u8, new());
        var first = MqttNativeCollectionReply.Parse("""
            {"result":{"value":{"a":{}},"order":["a"],"page":{"links":[{"rel":"next","cursor":"next"}]},
             "origin":{"source":"source-a","revision":"pin-1","selectedxid":"/gs"}}}
            """u8, initial, new());
        var second = MqttNativeCollectionReply.Parse(Encoding.UTF8.GetBytes($$$$"""
            {"result":{"value":{"b":{}},"order":["b"],"page":{"links":[]},
             "origin":{"source":"{{{{source}}}}","revision":"{{{{pin}}}}","selectedxid":"/gs"}}}
            """), continuation, new(), continuationLimit: 1);
        var chain = new MqttNativeCollectionReply.PageChain();
        var budget = new FederationReadBudget();
        await Assert.That(chain.Accept(first.Result, budget, default)).IsEqualTo("next");
        await Check.Error(() => chain.Accept(second.Result, budget, default), FederationErrorCode.InconsistentSnapshot);
    }

    [Test]
    [Arguments("returned", true)]
    [Arguments("whole-collection", false)]
    [Arguments("other-member", false)]
    [Arguments("missing-returned-member", false)]
    public async Task NativePageOriginsDescribeExactlyTheReturnedSubset(string scenario, bool accepted)
    {
        const string returned = """{"source":"source-a","selectedxid":"/gs/source/rs/a","revision":null}""";
        const string other = """{"source":"source-b","selectedxid":"/gs/source/rs/b","revision":null}""";
        var origins = scenario switch
        {
            "returned" => $$"""{"a":{{returned}} }""",
            "whole-collection" => $$"""{"a":{{returned}},"b":{{other}} }""",
            "other-member" => $$"""{"b":{{other}} }""",
            _ => "{}"
        };
        var request = MqttNativeRequest.Parse("""{"operation":"read","target":"/gs/g/rs","page":{"limit":1}}"""u8, new());
        var payload = Encoding.UTF8.GetBytes($$"""
            {"result":{"value":{"a":{"xid":"/gs/g/rs/a"} },"order":["a"],"memberorigins":{{origins}},
              "page":{"links":[{"rel":"self","cursor":"initial","count":2,"offset":0,"limit":1},
                               {"rel":"next","cursor":"next","count":2,"offset":1,"limit":1}]} } }
            """);

        if (accepted)
        {
            var result = MqttNativeCollectionReply.Parse(payload, request, new()).Result;
            await Assert.That(result.GetProperty("memberorigins").GetProperty("a").GetProperty("selectedxid")
                .GetString()).IsEqualTo("/gs/source/rs/a");
            await Assert.That(result.GetProperty("page").GetProperty("links")[0].GetProperty("count").GetInt32())
                .IsEqualTo(2);
        }
        else
        {
            var failure = await Assert.That(() => MqttNativeCollectionReply.Parse(payload, request, new()))
                .Throws<RegistryException>();
            await Assert.That(failure!.Diagnostic.Code).IsEqualTo("invalid_package");
        }
    }

    [Test]
    [Arguments("self", 18446744073709551614UL, true)]
    [Arguments("self", 18446744073709551615UL, false)]
    [Arguments("last", 18446744073709551614UL, true)]
    [Arguments("last", 18446744073709551615UL, false)]
    public async Task ContinuationRecordPositionsFitWithinAnUnsigned64BitOffset(string relation, ulong offset, bool accepted)
    {
        var json = FormattableString.Invariant($$$"""
            {"result":{"value":{"a":{},"b":{}},"order":["a","b"],"page":{"links":[
                {"rel":"{{{relation}}}","cursor":"current","offset":{{{offset}}} }] } } }
            """);
        var request = MqttNativeRequest.Parse("""{"operation":"read","target":"/gs/g/rs","page":{"cursor":"current"}}"""u8, new());
        MqttNativeCollectionReply Read() => MqttNativeCollectionReply.Parse(Encoding.UTF8.GetBytes(json), request, new(), continuationLimit: 2);
        if (accepted)
        {
            await Assert.That(Read().Result.GetProperty("value").EnumerateObject().Count()).IsEqualTo(2);
        }
        else
        {
            var failure = await Assert.That(() => Read()).Throws<RegistryException>();
            await Assert.That(failure!.Message).Contains("offset range");
        }
    }

    [Test]
    [Arguments(true, 0, true)]
    [Arguments(true, 1, false)]
    [Arguments(false, 1, true)]
    public async Task EmptyPageMayAdvertiseAnOffsetForItsNonemptyContinuation(bool initial, int offset, bool accepted)
    {
        var json = $$"""
            {"result":{"value":{},"order":[],"page":{"links":[
                {"rel":"next","cursor":"opaque","offset":{{offset}},"count":2}]} } }
            """;
        var request = MqttNativeRequest.Parse(initial
            ? """{"operation":"read","target":"/gs/g/rs","page":{"limit":2}}"""u8
            : """{"operation":"read","target":"/gs/g/rs","page":{"cursor":"current"}}"""u8, new());
        MqttNativeCollectionReply Read() => MqttNativeCollectionReply.Parse(Encoding.UTF8.GetBytes(json),
            request, new(), continuationLimit: 2);
        if (accepted)
        {
            await Assert.That(Read().Result.GetProperty("page").GetProperty("links")[0].GetProperty("offset").GetUInt64())
                .IsEqualTo((ulong)offset);
        }
        else
        {
            var failure = await Assert.That(Read).Throws<RegistryException>();
            await Assert.That(failure!.Diagnostic.Code).IsEqualTo("invalid_package");
            await Assert.That(failure.Message).Contains("skips records");
        }
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, true)]
    public async Task KnownPagePositionRejectsAGapInTheNextCursor(bool initial, bool alternateRelation)
    {
        var link = alternateRelation
            ? """{"rel":"next","cursor":"other"},{"rel":"last","cursor":"other","offset":3}"""
            : """{"rel":"next","cursor":"other","offset":3}""";
        var self = initial ? "" : """{"rel":"self","cursor":"current","offset":1},""";
        var json = $$$"""
            {"result":{"value":{"a":{}},"order":["a"],"page":{"links":[{{{self}}}{{{link}}}]}} }
            """;
        var request = MqttNativeRequest.Parse(initial
            ? """{"operation":"read","target":"/gs/g/rs","page":{"limit":2}}"""u8
            : """{"operation":"read","target":"/gs/g/rs","page":{"cursor":"current"}}"""u8, new());
        var failure = await Assert.That(() => MqttNativeCollectionReply.Parse(Encoding.UTF8.GetBytes(json),
            request, new(), continuationLimit: 2)).Throws<RegistryException>();
        await Assert.That(failure!.Diagnostic.Code).IsEqualTo("invalid_package");
        await Assert.That(failure.Message).Contains("skips records");
    }

    [Test]
    [Arguments(0, false, false)]
    [Arguments(1, false, true)]
    [Arguments(2, false, false)]
    [Arguments(1, true, false)]
    [Arguments(2, true, true)]
    public async Task LastCursorOffsetMustAgreeWithTheCurrentPage(int lastOffset, bool hasNext, bool accepted)
    {
        var next = hasNext ? """,{"rel":"next","cursor":"following"}""" : "";
        var json = $$$"""
            {"result":{"value":{"a":{}},"order":["a"],"page":{"links":[
                {"rel":"self","cursor":"current","offset":1},
                {"rel":"last","cursor":"terminal","offset":{{{lastOffset}}}}{{{next}}}
            ]}} }
            """;
        var request = MqttNativeRequest.Parse(
            """{"operation":"read","target":"/gs/g/rs","page":{"cursor":"current"}}"""u8, new());
        MqttNativeCollectionReply Read() => MqttNativeCollectionReply.Parse(Encoding.UTF8.GetBytes(json), request, new(),
            continuationLimit: 2);
        if (accepted)
        {
            await Assert.That(Read().Result.GetProperty("page").GetProperty("links")[1].GetProperty("offset").GetInt32())
                .IsEqualTo(lastOffset);
        }
        else
        {
            var failure = await Assert.That(() => Read()).Throws<RegistryException>();
            await Assert.That(failure!.Diagnostic.Code).IsEqualTo("invalid_package");
            await Assert.That(failure.Message).Contains("last cursor");
        }
    }

    [Test]
    [Arguments(4, true)]
    [Arguments(5, false)]
    public async Task TerminalLastCursorOffsetCanEstablishThePagePosition(int count, bool accepted)
    {
        var request = MqttNativeRequest.Parse(
            """{"operation":"read","target":"/gs/g/rs","page":{"cursor":"current"}}"""u8, new());
        var payload = Encoding.UTF8.GetBytes($$$"""
            {"result":{"value":{"a":{}},"order":["a"],"page":{"links":[
                {"rel":"last","cursor":"terminal","offset":3,"count":{{{count}}} }]} } }
            """);
        MqttNativeCollectionReply Read() => MqttNativeCollectionReply.Parse(payload, request, new(), continuationLimit: 2);
        if (accepted)
        {
            await Assert.That(Read().Result.GetProperty("page").GetProperty("links")[0].GetProperty("count").GetInt32())
                .IsEqualTo(count);
        }
        else
        {
            var failure = await Assert.That(Read).Throws<RegistryException>();
            await Assert.That(failure!.Diagnostic.Code).IsEqualTo("invalid_package");
            await Assert.That(failure.Message).Contains("count and offset");
        }
    }

    [Test]
    [Arguments("next", 1, false)]
    [Arguments("last", 1, false)]
    [Arguments("next", 2, true)]
    [Arguments("last", 2, true)]
    public async Task NavigationOffsetsMustLeaveRoomForAnOffsetlessPage(string relation, int offset, bool accepted)
    {
        var link = $$$"""{"rel":"{{{relation}}}","cursor":"following","offset":{{{offset}}} }""";
        var links = relation == "last" ? """{"rel":"next","cursor":"intermediate"},""" + link : link;
        var payload = Encoding.UTF8.GetBytes($$$"""
            {"result":{"value":{"a":{},"b":{}},"order":["a","b"],"page":{"links":[{{{links}}}] } } }
            """);
        var request = MqttNativeRequest.Parse(
            """{"operation":"read","target":"/gs/g/rs","page":{"cursor":"current"}}"""u8, new());
        MqttNativeCollectionReply Read() => MqttNativeCollectionReply.Parse(payload, request, new(), continuationLimit: 2);
        if (accepted)
        {
            await Assert.That(Read().Result.GetProperty("order").GetArrayLength()).IsEqualTo(2);
        }
        else
        {
            var failure = await Assert.That(Read).Throws<RegistryException>();
            await Assert.That(failure!.Diagnostic.Code).IsEqualTo("invalid_package");
            await Assert.That(failure.Message).Contains(relation + " cursor's offset");
        }
    }

    [Test]
    [Arguments("self")]
    [Arguments("last")]
    public async Task EmptyMqttTerminalPageCannotAdvertiseItsOwnOffset(string relation)
    {
        var json = $$$"""
            {"result":{"value":{},"order":[],"page":{"links":[{"rel":"{{{relation}}}","cursor":"opaque","offset":0}]}} }
            """;
        var request = MqttNativeRequest.Parse(
            """{"operation":"read","target":"/gs/g/rs","page":{"cursor":"current"}}"""u8, new());
        var failure = await Assert.That(() => MqttNativeCollectionReply.Parse(Encoding.UTF8.GetBytes(json),
            request, new(), continuationLimit: 2)).Throws<RegistryException>();
        await Assert.That(failure!.Diagnostic.Code).IsEqualTo("invalid_package");
        await Assert.That(failure.Message).Contains(relation + " offset");
    }

    [Test]
    [Arguments(0, true)]
    [Arguments(1, false)]
    public async Task LastAndSelfLinksForTheSameCursorRequireMatchingOffsets(int lastOffset, bool valid)
    {
        var json = $$$"""
            {"result":{"value":{"a":{}},"order":["a"],"page":{"links":[
                {"rel":"self","cursor":"same","offset":0},
                {"rel":"last","cursor":"same","offset":{{{lastOffset}}} }
            ]}}
            }
            """;
        if (valid)
        {
            await Assert.That(Parse(json).Error.ValueKind).IsEqualTo(JsonValueKind.Undefined);
        }
        else
        {
            var error = await Assert.That(() => Parse(json)).Throws<RegistryException>();
            await Assert.That(error!.Diagnostic.Code).IsEqualTo("invalid_package");
            await Assert.That(error.Message).Contains("same pagination cursor");
        }
    }

    [Test]
    [Arguments("prev", 0, true)]
    [Arguments("prev", 1, false)]
    [Arguments("next", 1, false)]
    [Arguments("next", 2, true)]
    public async Task NavigationOffsetsMustAgreeWithTheCurrentPagePosition(string relation, int position, bool accepted)
    {
        var json = $$$"""
            {"result":{"value":{"a":{}},"order":["a"],"page":{"links":[
                {"rel":"self","cursor":"current","offset":1},
                {"rel":"{{{relation}}}","cursor":"other","offset":{{{position}}} }
            ]}}
            }
            """;
        var request = MqttNativeRequest.Parse(
            """{"operation":"read","target":"/gs/g/rs","page":{"cursor":"current"}}"""u8, new());
        MqttNativeCollectionReply Read() => MqttNativeCollectionReply.Parse(Encoding.UTF8.GetBytes(json), request, new(),
            continuationLimit: 2);
        if (accepted)
        {
            await Assert.That(Read().Error.ValueKind).IsEqualTo(JsonValueKind.Undefined);
        }
        else
        {
            var failure = await Assert.That(() => Read()).Throws<RegistryException>();
            await Assert.That(failure!.Diagnostic.Code).IsEqualTo("invalid_package");
            await Assert.That(failure.Message).Contains("navigation direction");
        }
    }

    [Test]
    [Arguments(0, true)]
    [Arguments(1, false)]
    public async Task FirstLinkOffsetsIdentifyTheStartOfTheSet(int offset, bool accepted)
    {
        var json = $$$"""
            {"result":{"value":{"a":{ }},"order":["a"],"page":{"links":[
                {"rel":"FIRST","cursor":"opaque","offset":{{{offset}}} }
            ]} }
            }
            """;
        if (accepted)
        {
            await Assert.That(Parse(json).Result.GetProperty("page").GetProperty("links")[0].GetProperty("offset").GetUInt64())
                .IsEqualTo(0UL);
        }
        else
        {
            var failure = await Assert.That(() => Parse(json)).Throws<RegistryException>();
            await Assert.That(failure!.Diagnostic.Code).IsEqualTo("invalid_package");
            await Assert.That(failure.Message).Contains("offset must be zero");
        }
    }

    [Test]
    [Arguments(1, true, false)]
    [Arguments(2, true, true)]
    [Arguments(1, false, true)]
    public async Task ContinuationWithoutSelfOffsetCannotAdvertiseNextWhenItContainsTheEntireSet(
        int count, bool hasNext, bool accepted)
    {
        var relation = hasNext ? "next" : "self";
        var json = $$$"""
            {"result":{"value":{"a":{}},"order":["a"],"page":{"links":[
                {"rel":"{{{relation}}}","cursor":"opaque","count":{{{count}}} }
            ]}}
            }
            """;
        var request = MqttNativeRequest.Parse(
            """{"operation":"read","target":"/gs/g/rs","page":{"cursor":"opaque"}}"""u8, new());
        MqttNativeCollectionReply Read() => MqttNativeCollectionReply.Parse(Encoding.UTF8.GetBytes(json), request, new(),
            continuationLimit: 2);
        if (accepted)
        {
            await Assert.That(Read().Result.GetProperty("value").TryGetProperty("a", out _)).IsTrue();
        }
        else
        {
            var failure = await Assert.That(() => Read()).Throws<RegistryException>();
            await Assert.That(failure!.Diagnostic.Code).IsEqualTo("invalid_package");
            await Assert.That(failure.Message).Contains("page links disagree");
        }
    }

    [Test]
    [Arguments("NEXT", true)]
    [Arguments("vendor.page-2", true)]
    [Arguments("https://example.test/relations/window", true)]
    [Arguments("next prev", false)]
    [Arguments("vendor_page", false)]
    [Arguments("/relations/window", false)]
    public async Task PageLinksRequireOneRegisteredNameOrAbsoluteRelationUri(string relation, bool valid)
    {
        var json = """
            {"result":{"value":{},"order":[],"page":{"links":[{"rel":"<rel>","cursor":"opaque"}]}}}
            """.Replace("<rel>", relation, StringComparison.Ordinal);
        if (valid)
        {
            await Assert.That(Parse(json).Result.GetProperty("page").GetProperty("links")[0].GetProperty("rel").GetString())
                .IsEqualTo(relation);
        }
        else
        {
            var error = await Assert.That(() => Parse(json)).Throws<RegistryException>();
            await Assert.That(error!.Diagnostic.Code).IsEqualTo("invalid_package");
            await Assert.That(error.Message).Contains("RFC 8288 relation type");
        }
    }

    [Test]
    public async Task ValidPaginatedResultPreservesReturnedOrderAndOpaqueCursor()
    {
        var result = Parse("""
            {"result":{"value":{"a":{},"b":{}},"order":["b","a"],
              "page":{"links":[{"rel":"self","cursor":"initial","count":3,"offset":0,"limit":2},
                               {"rel":"next","cursor":"x/y?z","count":3,"offset":2,"limit":2}]}}}
            """);
        await Assert.That(result.Error.ValueKind).IsEqualTo(JsonValueKind.Undefined);
        await Assert.That(result.Result.GetProperty("order")[0].GetString()).IsEqualTo("b");
        await Assert.That(result.Result.GetProperty("page").GetProperty("links")[1].GetProperty("cursor").GetString())
            .IsEqualTo("x/y?z");
    }

    [Test]
    [Arguments("""{"result":{"value":{},"order":[]}}""")]
    [Arguments("""{"result":{"value":{},"page":{"links":[]}}}""")]
    [Arguments("""{"result":{"value":{"a":{},"b":{}},"order":["a","a"],"page":{"links":[]}}}""")]
    [Arguments("""{"result":{"value":{"a":{},"A":{}},"order":["a","A"],"page":{"links":[]}}}""")]
    [Arguments("""{"result":{"value":{"a":{}},"order":["A"],"page":{"links":[]}}}""")]
    [Arguments("""{"result":{"value":{"a":{},"b":{},"c":{}},"order":["a","b","c"],"page":{"links":[]}}}""")]
    [Arguments("""{"result":{"value":{"a":{}},"order":["a"],"page":{"links":[{"rel":"self","cursor":"x","count":2}]}}}""")]
    [Arguments("""{"result":{"value":{"a":{}},"order":["a"],"page":{"links":[{"rel":"next","cursor":"x","count":1}]}}}""")]
    [Arguments("""{"result":{"value":{"a":{}},"order":["a"],"page":{"links":[{"rel":"prev","cursor":"x"}]}}}""")]
    [Arguments("""{"result":{"value":{"a":{}},"order":["a"],"page":{"links":[{"rel":"self","cursor":"x"},{"rel":"last","cursor":"x","offset":1}]}}}""")]
    [Arguments("""{"result":{"value":{"a":{}},"order":["a"],"page":{"links":[{"rel":"next","cursor":"x"},{"rel":"first","cursor":"x","offset":0}]}}}""")]
    [Arguments("""{"result":{"value":{"a":{},"b":{}},"order":["a","b"],"page":{"links":[{"rel":"next","cursor":"x","offset":1}]}}}""")]
    [Arguments("""{"result":{"value":{},"order":[],"page":{"links":[{"rel":"self","cursor":"x"},{"rel":"first","cursor":"x","offset":0}]}}}""")]
    [Arguments("""{"result":{"value":{"a":{}},"order":["a"],"page":{"links":[{"rel":"self","cursor":"x","offset":1}]}}}""")]
    [Arguments("""{"result":{"value":{"a":{}},"order":["a"],"page":{"links":[{"rel":"self","cursor":"x","count":1e0}]}}}""")]
    [Arguments("""{"result":{"value":{"a":{}},"order":["a"],"page":{"links":[{"rel":"self","cursor":"x","count":18446744073709551616}]}}}""")]
    [Arguments("""{"result":{"value":{"a":{}},"order":["a"],"page":{"links":[{"rel":"self","cursor":"x","limit":"2"}]}}}""")]
    [Arguments("""{"result":{"value":{"a":{}},"order":["a"],"page":{"links":[{"rel":"self","cursor":"x","offset":-0}]}}}""")]
    [Arguments("""{"result":{"value":{"a":{}},"order":["a"],"page":{"links":[{"rel":"self","cursor":"x","offset":0.0}]}}}""")]
    [Arguments("""{"result":{"value":{"a":{}},"order":["a"],"page":{"links":[{"rel":"self","cursor":"x","limit":3}]}}}""")]
    [Arguments("""{"result":{"value":{},"order":[],"page":{"links":[{"rel":"self","cursor":"x","offset":0}]}}}""")]
    [Arguments("""{"result":{"value":{},"order":[],"page":{"links":[{"rel":"next","cursor":"x","offset":1,"count":1}]}}}""")]
    [Arguments("""{"result":{"value":{},"order":[],"page":{"links":[{"rel":"self","cursor":"x","href":"https://wrong.example"}]}}}""")]
    public async Task InvalidPageOrMemberOrderCannotEstablishApplicationSuccess(string json)
    {
        var error = await Assert.That(() => Parse(json)).Throws<RegistryException>();
        await Assert.That(error!.Diagnostic.Code).IsEqualTo("invalid_package");
    }

    [Test]
    public async Task CollectionErrorsDoNotRequireSuccessPaginationFields()
    {
        var error = Parse("""{"error":{"code":"bad_request","message":"Cursor expired."}}""");
        await Assert.That(error.Error.GetProperty("code").GetString()).IsEqualTo("bad_request");
        await Assert.That(error.Error.GetProperty("message").GetString()).IsEqualTo("Cursor expired.");
        await Assert.That(error.Result.ValueKind).IsEqualTo(JsonValueKind.Undefined);
    }

    [Test]
    [Arguments("/gs/g/rs/%72", true)]
    [Arguments("/gs/g/rs/other", false)]
    public async Task NativeMemberMetadataMatchesTheCollectionKeyNotTheOriginPath(string xid, bool accepted)
    {
        var request = MqttNativeRequest.Parse("""{"operation":"read","target":"/gs/g/rs"}"""u8, new());
        var payload = Encoding.UTF8.GetBytes($$$"""
            {"result":{"value":{"r":{"xid":"{{{xid}}}"}},"memberorigins":{
                "r":{"source":"owner","selectedxid":"/gs/source/rs/upstream","revision":null}} } }
            """);
        if (accepted)
        {
            var reply = MqttNativeCollectionReply.Parse(payload, request, new());
            await Assert.That(reply.Result.GetProperty("memberorigins").GetProperty("r").GetProperty("selectedxid")
                .GetString()).IsEqualTo("/gs/source/rs/upstream");
        }
        else
        {
            var error = await Assert.That(() => MqttNativeCollectionReply.Parse(payload, request, new())).Throws<RegistryException>();
            await Assert.That(error!.Diagnostic.Code).IsEqualTo("invalid_package");
        }
    }

    [Test]
    [Arguments("absent", true)]
    [Arguments("returned", true)]
    [Arguments("submitted", false)]
    [Arguments("unreturned", false)]
    public async Task NativeCollectionMutationOriginsMatchProcessedMembersRatherThanSubmittedMembers(
        string scenario, bool accepted)
    {
        const string returned = """{"source":"source-a","selectedxid":"/gs/source/rs/a","revision":null}""";
        const string unreturned = """{"source":"source-b","selectedxid":"/gs/source/rs/b","revision":null}""";
        var origins = scenario switch
        {
            "returned" => $$$""","memberorigins":{"a":{{{returned}}} }""",
            "submitted" => $$$""","memberorigins":{"a":{{{returned}}},"b":{{{unreturned}}} }""",
            "unreturned" => $$$""","memberorigins":{"b":{{{unreturned}}} }""",
            _ => ""
        };
        var request = MqttNativeRequest.Parse("""
            {"operation":"update","target":"/gs/g/rs","flags":{"doc":true},"body":{"a":{},"b":{}}}
            """u8, new());
        var payload = Encoding.UTF8.GetBytes($$$"""
            {"result":{"value":{"a":{"xid":"/gs/g/rs/a","self":"#/a"}}{{{origins}}} } }
            """);

        if (accepted)
        {
            var result = MqttNativeMutationReply.ParseContainerMutation(payload, request, new()).Result;
            await Assert.That(result.GetProperty("value").EnumerateObject().Single().Name).IsEqualTo("a");
            await Assert.That(result.TryGetProperty("memberorigins", out _)).IsEqualTo(scenario == "returned");
        }
        else
        {
            var failure = await Assert.That(() => MqttNativeMutationReply.ParseContainerMutation(payload, request, new()))
                .Throws<RegistryException>();
            await Assert.That(failure!.Diagnostic.Code).IsEqualTo("invalid_package");
        }
    }

    [Test]
    [Arguments("v1", "v1", true)]
    [Arguments("V1", "V1", false)]
    [Arguments("v1", "V1", false)]
    public async Task NativeVersionCollectionMutationChecksExactMemberAndVersionId(string returnedId, string versionId, bool accepted)
    {
        var request = MqttNativeRequest.Parse("""
            {"operation":"update","target":"/gs/g/rs/r/versions","flags":{"doc":true},"body":{"v1":{}}}
            """u8, new());
        var payload = Encoding.UTF8.GetBytes($$"""
            {"result":{"value":{"{{returnedId}}":{"xid":"/gs/g/rs/r/versions/{{returnedId}}",
              "versionid":"{{versionId}}","self":"#/{{returnedId}}"} } } }
            """);
        if (accepted)
        {
            var reply = MqttNativeMutationReply.ParseContainerMutation(payload, request, new());
            await Assert.That(reply.Result.GetProperty("value").GetProperty("v1").GetProperty("versionid").GetString())
                .IsEqualTo("v1");
        }
        else
        {
            var error = await Assert.That(() => MqttNativeMutationReply.ParseContainerMutation(payload, request, new()))
                .Throws<RegistryException>();
            await Assert.That(error!.Diagnostic.Code).IsEqualTo("invalid_package");
        }
    }

    [Test]
    [Arguments(4, false)]
    [Arguments(5, true)]
    [Arguments(6, true)]
    public async Task LastCursorOffsetCannotPrecedeNextWhenCurrentPageOmitsItsOffset(int lastOffset, bool accepted)
    {
        var payload = Encoding.UTF8.GetBytes($$$"""
            {"result":{"value":{"a":{}},"order":["a"],"page":{"links":[
                {"rel":"next","cursor":"following","offset":5},
                {"rel":"last","cursor":"terminal","offset":{{{lastOffset}}} }
            ] } } }
            """);
        var request = MqttNativeRequest.Parse(
            """{"operation":"read","target":"/gs/g/rs","page":{"cursor":"current"}}"""u8, new());
        MqttNativeCollectionReply Read() => MqttNativeCollectionReply.Parse(payload, request, new(), continuationLimit: 2);
        if (accepted)
        {
            await Assert.That(Read().Result.GetProperty("page").GetProperty("links")[1].GetProperty("offset").GetInt32())
                .IsEqualTo(lastOffset);
        }
        else
        {
            var failure = await Assert.That(Read).Throws<RegistryException>();
            await Assert.That(failure!.Diagnostic.Code).IsEqualTo("invalid_package");
            await Assert.That(failure.Message).Contains("last cursor's offset");
        }
    }

    private static MqttNativeCollectionReply Parse(string json) =>
        MqttNativeCollectionReply.Parse(Encoding.UTF8.GetBytes(json),
            MqttNativeRequest.Parse("""{"operation":"read","target":"/gs/g/rs","page":{"limit":2}}"""u8, new()), new());
}
