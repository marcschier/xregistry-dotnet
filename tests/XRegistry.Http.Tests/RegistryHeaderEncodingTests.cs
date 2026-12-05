// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Core;
using XRegistry.Http;

namespace XRegistry.Http.Tests;

public class RegistryHeaderEncodingTests
{
    [Test]
    [Arguments("A", "A", "A")]
    [Arguments("a:b", "a%3Ab", "a%3ab")]
    [Arguments("a%3a", "a%253a", "a%253a")]
    [Arguments("a%3A", "a%253A", "%61%253A")]
    [Arguments("a+.!#$&'*^_`|~-", "a+.!#$&'*^_`|~-", "a%2b.!#$&'*^_`|~-")]
    [Arguments("caf\u00e9", "caf%C3%A9", "caf%c3%a9")]
    [Arguments("cafe\u0301", "cafe%CC%81", "cafe%cc%81")]
    [Arguments("face\U0001f600", "face%F0%9F%98%80", "face%f0%9f%98%80")]
    public async Task MapKeyTokenPreservesSpellingAndDecodesExactlyOnce(string key, string encoded, string received)
    {
        await Assert.That(RegistryHeaderEncoding.EncodeMapKeyToken(key)).IsEqualTo(encoded);
        await Assert.That(RegistryHeaderEncoding.DecodeMapKeyToken(received)).IsEqualTo(key);
    }

    [Test]
    [Arguments("")]
    [Arguments("a:b")]
    [Arguments(" a")]
    [Arguments("a,b")]
    [Arguments("\"a\"")]
    [Arguments("caf\u00e9")]
    [Arguments("%")]
    [Arguments("%GG")]
    [Arguments("%C0%A0")]
    [Arguments("%ED%A0%80")]
    public async Task MapKeyTokenRejectsInvalidFieldSyntaxOrUtf8(string token)
    {
        await Assert.That(() => RegistryHeaderEncoding.DecodeMapKeyToken(token)).Throws<FormatException>();
    }

    [Test]
    public async Task MapKeyTokenEnforcesWireAndDecodedByteLimits()
    {
        await Assert.That(RegistryHeaderEncoding.EncodeMapKeyToken("\u00e9", 6)).IsEqualTo("%C3%A9");
        await Assert.That(() => RegistryHeaderEncoding.EncodeMapKeyToken("\u00e9", 5)).Throws<FormatException>();
        await Assert.That(() => RegistryHeaderEncoding.EncodeMapKeyToken("\uD800")).Throws<FormatException>();
        await Assert.That(() => RegistryHeaderEncoding.EncodeMapKeyToken("")).Throws<FormatException>();
        await Assert.That(RegistryHeaderEncoding.DecodeMapKeyToken("%C3%A9", 2)).IsEqualTo("\u00e9");
        await Assert.That(() => RegistryHeaderEncoding.DecodeMapKeyToken("%C3%A9", 1)).Throws<FormatException>();
        await Assert.That(() => RegistryHeaderEncoding.DecodeMapKeyToken("abc", 2)).Throws<FormatException>();
    }

    [Test]
    [Arguments("", "")]
    [Arguments("plain-._~:@/\\!#$&'()*+,;=?", "plain-._~:@/\\!#$&'()*+%2C;=?")]
    [Arguments("a,b", "a%2Cb")]
    [Arguments("Euro \u20AC \U0001F600", "Euro%20%E2%82%AC%20%F0%9F%98%80")]
    [Arguments("a%22 b\"c", "a%2522%20b%22c")]
    [Arguments("\r\n\0\t", "%0D%0A%00%09")]
    public async Task EncodingMatchesIndependentCanonicalWireValues(string value, string expected)
    {
        await Assert.That(RegistryHeaderEncoding.Encode(value)).IsEqualTo(expected);
    }

    [Test]
    [Arguments("", "")]
    [Arguments("Euro%20%e2%82%ac%20%f0%9f%98%80", "Euro \u20AC \U0001F600")]
    [Arguments("%41%42%43", "ABC")]
    [Arguments("%2520", "%20")]
    [Arguments("prefix\" a,b%20\"suffix", "prefix a,b suffix")]
    [Arguments(" \tpre\"  a,\tb%22 \" post\t", "pre  a,\tb\"  post")]
    [Arguments("\"a\\b\"", "a\\b")]
    [Arguments("\"a\\%22b\"", "a\\\"b")]
    [Arguments("\"%E2\"%82%AC", "\u20AC")]
    [Arguments("\"a\"suffix", "asuffix")]
    [Arguments("raw\tinner", "raw\tinner")]
    [Arguments("a%2Cb", "a,b")]
    [Arguments("\"\"", "")]
    [Arguments(" \t\"\" \tvalue \t", " \tvalue")]
    [Arguments(" \tvalue \t\"\" \t", "value \t")]
    [Arguments(" \t\"\" \t\"\" \t", " \t")]
    [Arguments("\t \"null\" ", "null")]
    [Arguments("%0D%0A%00%09", "\r\n\0\t")]
    public async Task DecodingHandlesGroupedValuesUtf8AndOnePercentRound(string value, string expected)
    {
        await Assert.That(RegistryHeaderEncoding.Decode(value)).IsEqualTo(expected);
    }

    [Test]
    [Arguments("%")]
    [Arguments("%0")]
    [Arguments("%GG")]
    [Arguments("%C0%A0")]
    [Arguments("%ED%A0%80")]
    [Arguments("%F4%90%80%80")]
    [Arguments("%FF")]
    [Arguments("%E2%82")]
    [Arguments("\"unterminated")]
    [Arguments("raw\"quote")]
    [Arguments("%2\"C\"")]
    [Arguments("a,b")]
    [Arguments("\"a,b\",c")]
    [Arguments("raw\r\nvalue")]
    [Arguments("\u20AC")]
    public async Task InvalidWireValuesAreRejected(string value)
    {
        await Assert.That(() => RegistryHeaderEncoding.Decode(value)).Throws<FormatException>();
    }

    [Test]
    public async Task ListValuesPreserveGroupsWhitespaceEscapesAndFieldOrder()
    {
        var values = RegistryHeaderEncoding.DecodeValues([
            "\t \"  A, %22B%22  \" , x%2Cy ",
            " pre\"  \"post,\t\"\" "
        ]);

        await Assert.That(values.Count).IsEqualTo(4);
        await Assert.That(values[0]).IsEqualTo("  A, \"B\"  ");
        await Assert.That(values[1]).IsEqualTo("x,y");
        await Assert.That(values[2]).IsEqualTo("pre  post");
        await Assert.That(values[3]).IsEqualTo("");
    }

    [Test]
    public async Task ListFieldsAndEmptyValuesKeepTheirCardinality()
    {
        var values = RegistryHeaderEncoding.DecodeValues(["", "", "a,,b"]);
        await Assert.That(values.Count).IsEqualTo(5);
        await Assert.That(values[0]).IsEqualTo("");
        await Assert.That(values[1]).IsEqualTo("");
        await Assert.That(values[2]).IsEqualTo("a");
        await Assert.That(values[3]).IsEqualTo("");
        await Assert.That(values[4]).IsEqualTo("b");
        await Assert.That(RegistryHeaderEncoding.DecodeValues(Array.Empty<string>()).Count).IsEqualTo(0);
        await Assert.That(() => RegistryHeaderEncoding.Decode("a,")).Throws<FormatException>();
        await Assert.That(() => RegistryHeaderEncoding.Decode(",")).Throws<FormatException>();
    }

    [Test]
    public async Task ListBudgetsCountDecodedBytesAndValuesAcrossFields()
    {
        var exact = RegistryHeaderEncoding.DecodeValues(["%E2%82%AC", "a"], maxDecodedBytes: 4, maxValues: 2);
        await Assert.That(exact.Count).IsEqualTo(2);
        await Assert.That(exact[0]).IsEqualTo("\u20AC");
        await Assert.That(exact[1]).IsEqualTo("a");
        await Assert.That(() => RegistryHeaderEncoding.DecodeValues(
            ["%E2%82%AC", "a"], maxDecodedBytes: 3, maxValues: 2)).Throws<FormatException>();
        await Assert.That(() => RegistryHeaderEncoding.DecodeValues(
            ["%E2%82%AC", "a"], maxDecodedBytes: 4, maxValues: 1)).Throws<FormatException>();
        await Assert.That(RegistryHeaderEncoding.DecodeValues(["\"\", "], maxDecodedBytes: 0, maxValues: 2).Count)
            .IsEqualTo(2);
        await Assert.That(() => RegistryHeaderEncoding.DecodeValues(
            ["\"\", ,"], maxDecodedBytes: 0, maxValues: 2)).Throws<FormatException>();
    }

    [Test]
    public async Task WhitespaceTrimmingPrecedesDecodedByteLimits()
    {
        await Assert.That(RegistryHeaderEncoding.Decode(" \ta \t", 1)).IsEqualTo("a");
        await Assert.That(RegistryHeaderEncoding.Decode(" a\tb ", 3)).IsEqualTo("a\tb");
        await Assert.That(() => RegistryHeaderEncoding.Decode(" a\tb ", 2)).Throws<FormatException>();
        await Assert.That(RegistryHeaderEncoding.Decode("%20", 1)).IsEqualTo(" ");
        await Assert.That(RegistryHeaderEncoding.Decode("\" \"", 1)).IsEqualTo(" ");
        await Assert.That(() => RegistryHeaderEncoding.Decode("\"\" \"\"", 0)).Throws<FormatException>();
        await Assert.That(() => RegistryHeaderEncoding.Decode("\" \"", 0)).Throws<FormatException>();
        await Assert.That(RegistryHeaderEncoding.Decode(new string(' ', 15), 0)).IsEqualTo("");
        await Assert.That(() => RegistryHeaderEncoding.Decode(new string(' ', 16), 0)).Throws<FormatException>();
    }

    [Test]
    public async Task EncodingRejectsUnpairedSurrogates()
    {
        await Assert.That(() => RegistryHeaderEncoding.Encode("\uD800")).Throws<FormatException>();
        await Assert.That(() => RegistryHeaderEncoding.Encode("\uDC00")).Throws<FormatException>();
    }

    [Test]
    public async Task TryEncodingDistinguishesTheByteLimitFromInvalidUnicode()
    {
        var fits = RegistryHeaderEncoding.TryEncode("a,b", 5, out var encoded);
        await Assert.That(fits).IsTrue();
        await Assert.That(encoded).IsEqualTo("a%2Cb");
        var tooLarge = RegistryHeaderEncoding.TryEncode("a,b", 4, out var rejected);
        await Assert.That(tooLarge).IsFalse();
        await Assert.That(rejected).IsEqualTo("");
        await Assert.That(() => RegistryHeaderEncoding.TryEncode("\uD800", 5, out _)).Throws<FormatException>();
    }

    [Test]
    public async Task LimitsApplyToActualEncodedAndDecodedUtf8Bytes()
    {
        await Assert.That(RegistryHeaderEncoding.Encode("\u20AC", 9)).IsEqualTo("%E2%82%AC");
        await Assert.That(() => RegistryHeaderEncoding.Encode("\u20AC", 8)).Throws<FormatException>();
        await Assert.That(RegistryHeaderEncoding.Encode("a,b", 5)).IsEqualTo("a%2Cb");
        await Assert.That(() => RegistryHeaderEncoding.Encode("a,b", 4)).Throws<FormatException>();
        await Assert.That(RegistryHeaderEncoding.Decode("%E2%82%AC", 3)).IsEqualTo("\u20AC");
        await Assert.That(() => RegistryHeaderEncoding.Decode("%E2%82%AC", 2)).Throws<FormatException>();
        await Assert.That(RegistryHeaderEncoding.Encode("", 0)).IsEqualTo("");
        await Assert.That(RegistryHeaderEncoding.Decode("", 0)).IsEqualTo("");
        await Assert.That(() => RegistryHeaderEncoding.Encode("a", 0)).Throws<FormatException>();
        await Assert.That(() => RegistryHeaderEncoding.Decode("a", 0)).Throws<FormatException>();
    }

    [Test]
    public async Task NegativeLimitsAndNullInputsAreExplicitArgumentErrors()
    {
        await Assert.That(() => RegistryHeaderEncoding.Encode("a", -1)).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => RegistryHeaderEncoding.TryEncode("a", -1, out _)).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => RegistryHeaderEncoding.Decode("a", -1)).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => RegistryHeaderEncoding.Encode(null!)).Throws<ArgumentNullException>();
        await Assert.That(() => RegistryHeaderEncoding.TryEncode(null!, 1, out _)).Throws<ArgumentNullException>();
        await Assert.That(() => RegistryHeaderEncoding.Decode(null!)).Throws<ArgumentNullException>();
        await Assert.That(() => RegistryHeaderEncoding.DecodeValues(null!)).Throws<ArgumentNullException>();
        await Assert.That(() => RegistryHeaderEncoding.DecodeValues([null!])).Throws<ArgumentNullException>();
        await Assert.That(() => RegistryHeaderEncoding.DecodeValues(["a"], maxDecodedBytes: -1)).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => RegistryHeaderEncoding.DecodeValues(["a"], maxValues: 0)).Throws<ArgumentOutOfRangeException>();
    }
}
