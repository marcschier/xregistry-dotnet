// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Core;
using XRegistry.Client;

namespace XRegistry.Http.Tests;

public class RegistryHttpLinkTests
{
    [Test]
    public async Task WhipIceServerLinksPreserveTheAuthoredTargetAndDecodeQuotedCredentials()
    {
        var servers = WhipIceServer.Parse([
            """<https://media.example/feature>;rel="urn:ietf:params:whip:example", <stun:media.example>;rel=ice-server""",
            """<turns:[2001:db8::1]:5349?transport=tcp>;rel="ice-server";username="example,user";credential="test\"password" """,
            """<turn:other.example>;rel=ice-server;Anchor="/other/session";username="other-user" """
        ]);
        await Assert.That(servers.Count).IsEqualTo(2);
        await Assert.That(servers[0].Url).IsEqualTo("stun:media.example");
        await Assert.That(servers[0].Credential).IsNull();
        await Assert.That(servers[1].Url).IsEqualTo("turns:[2001:db8::1]:5349?transport=tcp");
        await Assert.That(servers[1].Username).IsEqualTo("example,user");
        await Assert.That(servers[1].Credential).IsEqualTo("test\"password");
        await Assert.That(servers[1].ToString()!.Contains("password", StringComparison.Ordinal)).IsFalse();
    }

    [Test]
    [Arguments("<https://media.example>;rel=ice-server")]
    [Arguments("<turn:relay.example:0>;rel=ice-server")]
    [Arguments("<stun:192.0.2>;rel=ice-server")]
    [Arguments("<turn:[fe80::1%25sample]>;rel=ice-server")]
    [Arguments("<turn:user@relay.example>;rel=ice-server")]
    [Arguments("<stun:media.example?transport=udp>;rel=ice-server")]
    [Arguments("<turn:relay.example?transport=tcp&other=1>;rel=ice-server")]
    [Arguments("""<turn:relay.example>;rel=ice-server;username="example" """)]
    [Arguments("""<turn:relay.example>;rel=ice-server;username="example";credential="test";Credential="test" """)]
    public async Task WhipIceServerLinksRejectInvalidTargetsOrConflictingCredentialFields(string field)
    {
        await Assert.That(() => WhipIceServer.Parse([field])).Throws<InvalidDataException>();
    }

    [Test]
    public async Task DelimitersInsideUriAndQuotedParametersAreNotLinkSeparators()
    {
        var links = RegistryHttpLink.Parse(
        [
            """<page?a=1,2;b=3>;rel="next  last https://example.test/relation";title="part, \"two\"";count=12""",
            "<first>;rel=first, <previous>;rel=prev"
        ]);

        await Assert.That(links.Count).IsEqualTo(3);
        await Assert.That(links[0].Reference).IsEqualTo("page?a=1,2;b=3");
        await Assert.That(links[0].HasRelation("NEXT")).IsTrue();
        await Assert.That(links[0].HasRelation("last")).IsTrue();
        await Assert.That(links[0].Relations[2]).IsEqualTo("https://example.test/relation");
        await Assert.That(links[0].Parameters["TITLE"]).IsEqualTo("part, \"two\"");
        await Assert.That(links[0].Parameters["count"]).IsEqualTo("12");
        await Assert.That(links[2].Reference).IsEqualTo("previous");
    }

    [Test]
    [Arguments("2")]
    [Arguments("002")]
    public async Task RfcFirstRelationParameterWinsAndSameCountCanRepeat(string duplicate)
    {
        var links = RegistryHttpLink.Parse(["<page>;rel=next;rel=prev;count=2;COUNT=" + duplicate]);
        await Assert.That(links[0].HasRelation("next")).IsTrue();
        await Assert.That(links[0].HasRelation("prev")).IsFalse();
        await Assert.That(links[0].Parameters["count"]).IsEqualTo("2");
        await Assert.That(links[0].ParameterEntries[^1].Value).IsEqualTo(duplicate);
    }

    [Test]
    public async Task RepeatedParametersRetainOrderAndValuelessOccurrences()
    {
        var link = RegistryHttpLink.Parse(
            ["""<page>;rel=next;hreflang=en;HREFLANG="de";title="one,two";ext;ext="";ext="a\"b";rel=prev"""])[0];
        var entries = link.ParameterEntries;

        await Assert.That(entries.Count).IsEqualTo(8);
        await Assert.That(entries[0].Key).IsEqualTo("rel");
        await Assert.That(entries[0].Value).IsEqualTo("next");
        await Assert.That(entries[1].Key).IsEqualTo("hreflang");
        await Assert.That(entries[1].Value).IsEqualTo("en");
        await Assert.That(entries[2].Key).IsEqualTo("HREFLANG");
        await Assert.That(entries[2].Value).IsEqualTo("de");
        await Assert.That(entries[3].Value).IsEqualTo("one,two");
        await Assert.That(entries[4].Key).IsEqualTo("ext");
        await Assert.That(entries[4].Value).IsNull();
        await Assert.That(entries[5].Value).IsEqualTo("");
        await Assert.That(entries[6].Value).IsEqualTo("a\"b");
        await Assert.That(entries[7].Value).IsEqualTo("prev");
        await Assert.That(link.Parameters["HREFLANG"]).IsEqualTo("en");
        await Assert.That(link.HasRelation("next")).IsTrue();
        await Assert.That(link.HasRelation("prev")).IsFalse();
        await Assert.That(() => ((IList<KeyValuePair<string, string?>>)entries).Add(new("hreflang", "fr")))
            .Throws<NotSupportedException>();
    }

    [Test]
    public async Task EmptyListElementsAreIgnoredWithoutConsumingTheLinkBudget()
    {
        const string field = ", , \t<a>;rel=next, , <b>;rel=last,,";
        const string emptyField = ", ,";
        var links = RegistryHttpLink.Parse(["", field, emptyField], 2, field.Length + emptyField.Length);

        await Assert.That(links.Count).IsEqualTo(2);
        await Assert.That(links[0].Reference).IsEqualTo("a");
        await Assert.That(links[0].HasRelation("next")).IsTrue();
        await Assert.That(links[1].Reference).IsEqualTo("b");
        await Assert.That(links[1].HasRelation("last")).IsTrue();
        await Assert.That(RegistryHttpLink.Parse([emptyField], 1, emptyField.Length).Count).IsEqualTo(0);
        await Assert.That(() => RegistryHttpLink.Parse([field], 1)).Throws<InvalidDataException>();
        await Assert.That(() => RegistryHttpLink.Parse([field], 2, field.Length - 1)).Throws<InvalidDataException>();
    }

    [Test]
    [Arguments("page;rel=next")]
    [Arguments("<page;rel=next")]
    [Arguments("<page>;rel=\"next")]
    [Arguments("<page>;=next")]
    [Arguments("<page>;rel=")]
    [Arguments("<page>;rel")]
    [Arguments("<page>;rel=\"\"")]
    [Arguments("<page>;rel=\"next\tlast\"")]
    [Arguments("<page>;rel=\" next\"")]
    [Arguments("<page>;rel=\"next bad/relative\"")]
    [Arguments("<page>;rel=\"https://example.test/%ZZ\"")]
    [Arguments("<page>;rel=next garbage")]
    [Arguments("<page>;count=2;count=3")]
    [Arguments("<bad path>;rel=next")]
    [Arguments("<bad\\path>;rel=next")]
    [Arguments("<page?cursor=%ZZ>;rel=next")]
    [Arguments("<page?cursor=%2>;rel=next")]
    [Arguments("<http://[invalid]/page>;rel=next")]
    [Arguments("<page#one#two>;rel=alternate")]
    [Arguments("<page>;title=\"a\r\nb\";rel=next")]
    [Arguments(", , malformed")]
    [Arguments("<page>;rel=next,,trailing")]
    public async Task MalformedLinkSyntaxFailsRatherThanDroppingNavigation(string field)
    {
        await Assert.That(() => RegistryHttpLink.Parse([field])).Throws<InvalidDataException>();
    }

    [Test]
    public async Task LinkAndCharacterBudgetsAcceptBoundaryAndRejectNextValue()
    {
        const string field = "<a>;rel=next";
        var result = RegistryHttpLink.Parse([field], 1, field.Length);
        await Assert.That(result.Count).IsEqualTo(1);
        await Assert.That(() => RegistryHttpLink.Parse([field], 1, field.Length - 1)).Throws<InvalidDataException>();
        await Assert.That(() => RegistryHttpLink.Parse([field, field], 1)).Throws<InvalidDataException>();
    }
}
