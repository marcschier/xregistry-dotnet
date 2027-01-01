// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text;
using System.Text.Json.Nodes;
using TUnit.Assertions;
using TUnit.Core;
using static XRegistry.Server.Tests.EngineTests;
using static XRegistry.Server.Tests.LifecycleTests;

namespace XRegistry.Server.Tests;

public class DocumentTests
{
    private const string XmlModel = """
        {"groups":{"teams":{"singular":"team","resources":{
          "files":{"singular":"file","typemap":{"application/wsdl+xml":"string","text/xml":"string"}}}}}}
        """;

    [Test]
    public async Task EachRetainedVersionOwnsItsMetadataAndDocumentUntilTheResourceIsRemoved()
    {
        const string resource = "/teams/g/files/f";
        const string versions = resource + "/versions";
        var engine = Create("""
            {"groups":{"teams":{"singular":"team","resources":{"files":{"singular":"file","maxversions":3}}}}}
            """);
        await Send(engine, RegistryAction.Replace, versions + "/v1$details",
            """{"name":"first","contenttype":"application/octet-stream","filebase64":"AP8="}""");
        await Send(engine, RegistryAction.Replace, versions + "/v2$details",
            """{"name":"second","contenttype":"application/octet-stream","filebase64":"AQI="}""");
        await CheckVersion(versions + "/v1", "v1", "first", "00FF");
        await CheckVersion(versions + "/v2", "v2", "second", "0102");

        await Send(engine, RegistryAction.Patch, resource + "/meta", """{"defaultversionid":"v1"}""");
        await CheckVersion(resource, "v1", "first", "00FF");
        await Send(engine, RegistryAction.Patch, versions + "/v2$details", """{"name":"updated second"}""");
        await CheckVersion(resource, "v1", "first", "00FF");
        await CheckVersion(versions + "/v2", "v2", "updated second", "0102");

        await Send(engine, RegistryAction.Delete, versions);
        await ExpectCode(() => Send(engine, RegistryAction.Read, resource), "not_found");
        var group = (await Send(engine, RegistryAction.Read, "/teams/g")).Metadata!.RootElement;
        await Assert.That(group.GetProperty("filescount").GetInt32()).IsZero();

        async Task CheckVersion(string path, string version, string name, string expectedBytes)
        {
            var raw = await Send(engine, RegistryAction.Read, path);
            await Assert.That(raw.Metadata!.RootElement.GetProperty("versionid").GetString()).IsEqualTo(version);
            await Assert.That(raw.Metadata.RootElement.GetProperty("name").GetString()).IsEqualTo(name);
            using var input = raw.Document!.OpenRead();
            using var bytes = new MemoryStream();
            await input.CopyToAsync(bytes);
            await Assert.That(Convert.ToHexString(bytes.ToArray())).IsEqualTo(expectedBytes);
        }
    }

    [Test]
    [Arguments("application/wsdl+xml", "iso-8859-1", "iso-8859-1", false)]
    [Arguments("application/wsdl+xml; charset=iso-8859-1", "iso-8859-1", "utf-8", false)]
    [Arguments("text/xml; charset=utf-8", "utf-16BE", "iso-8859-1", true)]
    [Arguments("application/wsdl+xml; charset=unknown-encoding", "utf-16", "iso-8859-1", true)]
    public async Task InlineXmlUsesEncodingPrecedenceWithoutChangingRawBytes(
        string contentType, string actualCharset, string declaredCharset, bool bom)
    {
        var engine = Create(XmlModel);
        var text = "<?xml version=\"1.0\" encoding=\"" + declaredCharset + "\"?><document>caf\u00e9</document>";
        var encoding = Encoding.GetEncoding(actualCharset);
        var bytes = (bom ? encoding.GetPreamble() : Array.Empty<byte>()).Concat(encoding.GetBytes(text)).ToArray();
        using var document = new MemoryStream(bytes);
        await engine.ExecuteAsync(new(RegistryAction.Replace, RegistryPath.Parse("/teams/g/files/f"))
        {
            Document = document,
            ContentType = contentType
        }, Writer());

        var inline = await Send(engine, RegistryAction.Read, "/teams/g/files/f$details", null,
            new KeyValuePair<string, string?>("inline", "file"));
        await Assert.That(inline.Metadata!.RootElement.GetProperty("file").GetString()).IsEqualTo(text);
        var binary = await Send(engine, RegistryAction.Read, "/teams/g/files/f$details", null,
            new KeyValuePair<string, string?>("inline", "file"), new KeyValuePair<string, string?>("binary", null));
        await Assert.That(binary.Metadata!.RootElement.GetProperty("filebase64").GetString())
            .IsEqualTo(Convert.ToBase64String(bytes));
        var raw = await Send(engine, RegistryAction.Read, "/teams/g/files/f");
        using var actual = new MemoryStream();
        using var stream = raw.Document!.OpenRead();
        await stream.CopyToAsync(actual);
        await Assert.That(actual.ToArray().SequenceEqual(bytes)).IsTrue();
    }

    [Test]
    [Arguments("2143", false)]
    [Arguments("2143", true)]
    [Arguments("3412", false)]
    [Arguments("3412", true)]
    public async Task InlineXmlSupportsUnusualUcs4ByteOrdersWithoutChangingRawBytes(string order, bool bom)
    {
        byte[] marked = order == "2143"
            ? [0x00, 0x00, 0xff, 0xfe, 0x00, 0x00, 0x3c, 0x00, 0x00, 0x00, 0x78, 0x00,
                0x00, 0x00, 0x3e, 0x00, 0x00, 0x00, 0xe9, 0x00, 0x00, 0x00, 0x3c, 0x00,
                0x00, 0x00, 0x2f, 0x00, 0x00, 0x00, 0x78, 0x00, 0x00, 0x00, 0x3e, 0x00]
            : [0xfe, 0xff, 0x00, 0x00, 0x00, 0x3c, 0x00, 0x00, 0x00, 0x78, 0x00, 0x00,
                0x00, 0x3e, 0x00, 0x00, 0x00, 0xe9, 0x00, 0x00, 0x00, 0x3c, 0x00, 0x00,
                0x00, 0x2f, 0x00, 0x00, 0x00, 0x78, 0x00, 0x00, 0x00, 0x3e, 0x00, 0x00];
        var bytes = bom ? marked : marked[4..];
        var engine = Create(XmlModel);
        using var document = new MemoryStream(bytes);
        await engine.ExecuteAsync(new(RegistryAction.Replace, RegistryPath.Parse("/teams/g/files/f"))
        {
            Document = document,
            ContentType = bom ? "application/wsdl+xml; charset=unknown-encoding" : "application/wsdl+xml"
        }, Writer());

        var inline = await Send(engine, RegistryAction.Read, "/teams/g/files/f$details", null,
            new KeyValuePair<string, string?>("inline", "file"));
        await Assert.That(inline.Metadata!.RootElement.GetProperty("file").GetString()).IsEqualTo("<x>\u00e9</x>");
        var binary = await Send(engine, RegistryAction.Read, "/teams/g/files/f$details", null,
            new KeyValuePair<string, string?>("inline", "file"), new KeyValuePair<string, string?>("binary", null));
        await Assert.That(binary.Metadata!.RootElement.GetProperty("filebase64").GetString())
            .IsEqualTo(Convert.ToBase64String(bytes));
        var raw = await Send(engine, RegistryAction.Read, "/teams/g/files/f");
        using var actual = new MemoryStream();
        using var stream = raw.Document!.OpenRead();
        await stream.CopyToAsync(actual);
        await Assert.That(actual.ToArray().SequenceEqual(bytes)).IsTrue();
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task InlineXmlKeepsUnsupportedEbcdicOrInvalidUcs4BytesAsExactBase64(bool ebcdic)
    {
        byte[] bytes = ebcdic ? [0x4c, 0x6f, 0xa7, 0x94] : [0x00, 0x00, 0xff, 0xfe, 0x00];
        var engine = Create(XmlModel);
        using var document = new MemoryStream(bytes);
        await engine.ExecuteAsync(new(RegistryAction.Replace, RegistryPath.Parse("/teams/g/files/f"))
        {
            Document = document,
            ContentType = "application/wsdl+xml"
        }, Writer());

        var inline = await Send(engine, RegistryAction.Read, "/teams/g/files/f$details", null,
            new KeyValuePair<string, string?>("inline", "file"));
        await Assert.That(inline.Metadata!.RootElement.GetProperty("filebase64").GetString())
            .IsEqualTo(Convert.ToBase64String(bytes));
        await Assert.That(inline.Metadata.RootElement.TryGetProperty("file", out _)).IsFalse();
    }

    [Test]
    [Arguments("application/wsdl+xml", "iso-8859-1", "iso-8859-1", false)]
    [Arguments("application/wsdl+xml; charset=iso-8859-1", "utf-8", "iso-8859-1", false)]
    [Arguments("application/wsdl+xml", "utf-16", "utf-16", true)]
    public async Task InlineXmlMutationUsesMimeCharsetOrXmlDeclaration(
        string contentType, string declaredCharset, string actualCharset, bool bom)
    {
        var engine = Create(XmlModel);
        var text = "<?xml version=\"1.0\" encoding=\"" + declaredCharset + "\"?><document>caf\u00e9</document>";
        var encoding = Encoding.GetEncoding(actualCharset);
        var expected = (bom ? encoding.GetPreamble() : Array.Empty<byte>()).Concat(encoding.GetBytes(text)).ToArray();
        await Send(engine, RegistryAction.Replace, "/teams/g/files/f$details",
            new JsonObject { ["contenttype"] = contentType, ["file"] = text }.ToJsonString());

        var raw = await Send(engine, RegistryAction.Read, "/teams/g/files/f");
        using var actual = new MemoryStream();
        using var stream = raw.Document!.OpenRead();
        await stream.CopyToAsync(actual);
        await Assert.That(actual.ToArray().SequenceEqual(expected)).IsTrue();
        var inline = await Send(engine, RegistryAction.Read, "/teams/g/files/f$details", null,
            new KeyValuePair<string, string?>("inline", "file"));
        await Assert.That(inline.Metadata!.RootElement.GetProperty("file").GetString()).IsEqualTo(text);
    }

    [Test]
    [Arguments("application/wsdl+xml", "unknown-encoding")]
    [Arguments("application/wsdl+xml", "us-ascii")]
    [Arguments("application/wsdl+xml; charset=unknown-encoding", "utf-8")]
    public async Task InlineXmlMutationRejectsUnavailableOrUnrepresentableEncoding(string contentType, string declaredCharset)
    {
        var engine = Create(XmlModel);
        var text = "<?xml version=\"1.0\" encoding=\"" + declaredCharset + "\"?><document>caf\u00e9</document>";
        await ExpectCode(() => Send(engine, RegistryAction.Replace, "/teams/g/files/f$details",
            new JsonObject { ["contenttype"] = contentType, ["file"] = text }.ToJsonString()), "invalid_attribute");
        await ExpectCode(() => Send(engine, RegistryAction.Read, "/teams/g/files/f"), "not_found");
    }

    [Test]
    public async Task InlineXmlWithInvalidBytesKeepsTheExactBinaryRepresentation()
    {
        var engine = Create(XmlModel);
        byte[] bytes = [.. "<document>"u8, 0xff, .. "</document>"u8];
        using var document = new MemoryStream(bytes);
        await engine.ExecuteAsync(new(RegistryAction.Replace, RegistryPath.Parse("/teams/g/files/f"))
        {
            Document = document,
            ContentType = "application/wsdl+xml"
        }, Writer());

        var inline = await Send(engine, RegistryAction.Read, "/teams/g/files/f$details", null,
            new KeyValuePair<string, string?>("inline", "file"));
        await Assert.That(inline.Metadata!.RootElement.GetProperty("filebase64").GetString())
            .IsEqualTo(Convert.ToBase64String(bytes));
        await Assert.That(inline.Metadata.RootElement.TryGetProperty("file", out _)).IsFalse();
    }

    [Test]
    [Arguments("unknown-encoding")]
    [Arguments("utf-16")]
    public async Task InlineXmlWithAnUnsupportedOrContradictoryDeclarationUsesExactBase64(string declaredCharset)
    {
        var engine = Create(XmlModel);
        var text = "<?xml version=\"1.0\" encoding=\"" + declaredCharset + "\"?><document>text</document>";
        var bytes = Encoding.UTF8.GetBytes(text);
        using var document = new MemoryStream(bytes);
        await engine.ExecuteAsync(new(RegistryAction.Replace, RegistryPath.Parse("/teams/g/files/f"))
        {
            Document = document,
            ContentType = "application/wsdl+xml"
        }, Writer());

        var inline = await Send(engine, RegistryAction.Read, "/teams/g/files/f$details", null,
            new KeyValuePair<string, string?>("inline", "file"));
        await Assert.That(inline.Metadata!.RootElement.GetProperty("filebase64").GetString())
            .IsEqualTo(Convert.ToBase64String(bytes));
        await Assert.That(inline.Metadata.RootElement.TryGetProperty("file", out _)).IsFalse();
    }

    [Test]
    public async Task InlineXmlStringDoesNotRequireTheDocumentToBeWellFormed()
    {
        var engine = Create(XmlModel);
        const string text = "<?xml version=\"invalid\"?><document>caf\u00e9";
        await Send(engine, RegistryAction.Replace, "/teams/g/files/f$details",
            new JsonObject { ["contenttype"] = "application/wsdl+xml", ["file"] = text }.ToJsonString());

        var raw = await Send(engine, RegistryAction.Read, "/teams/g/files/f");
        using var actual = new MemoryStream();
        using var stream = raw.Document!.OpenRead();
        await stream.CopyToAsync(actual);
        await Assert.That(actual.ToArray().SequenceEqual(Encoding.UTF8.GetBytes(text))).IsTrue();
        var inline = await Send(engine, RegistryAction.Read, "/teams/g/files/f$details", null,
            new KeyValuePair<string, string?>("inline", "file"));
        await Assert.That(inline.Metadata!.RootElement.GetProperty("file").GetString()).IsEqualTo(text);
    }

    [Test]
    [Arguments("")]
    [Arguments("1utf-8")]
    [Arguments("utf 8")]
    [Arguments("utf/8")]
    public async Task InlineXmlStringRetainsMalformedEncodingNames(string declaredCharset)
    {
        var engine = Create(XmlModel);
        var text = "<?xml version=\"1.0\" encoding=\"" + declaredCharset + "\"?><document>caf\u00e9</document>";
        await Send(engine, RegistryAction.Replace, "/teams/g/files/f$details",
            new JsonObject { ["contenttype"] = "application/wsdl+xml", ["file"] = text }.ToJsonString());

        var raw = await Send(engine, RegistryAction.Read, "/teams/g/files/f");
        using var actual = new MemoryStream();
        using var stream = raw.Document!.OpenRead();
        await stream.CopyToAsync(actual);
        await Assert.That(actual.ToArray().SequenceEqual(Encoding.UTF8.GetBytes(text))).IsTrue();
        var inline = await Send(engine, RegistryAction.Read, "/teams/g/files/f$details", null,
            new KeyValuePair<string, string?>("inline", "file"));
        await Assert.That(inline.Metadata!.RootElement.GetProperty("file").GetString()).IsEqualTo(text);
    }

    [Test]
    [Arguments("utf-16")]
    [Arguments("utf-16BE")]
    public async Task InlineUnmarkedUtf16XmlRetainsMalformedEncodingNames(string charset)
    {
        const string text = "<?xml version=\"1.0\" encoding=\"1utf-8\"?><document>caf\u00e9</document>";
        var bytes = Encoding.GetEncoding(charset).GetBytes(text);
        var engine = Create(XmlModel);
        using var document = new MemoryStream(bytes);
        await engine.ExecuteAsync(new(RegistryAction.Replace, RegistryPath.Parse("/teams/g/files/f"))
        {
            Document = document,
            ContentType = "application/wsdl+xml"
        }, Writer());

        var inline = await Send(engine, RegistryAction.Read, "/teams/g/files/f$details", null,
            new KeyValuePair<string, string?>("inline", "file"));
        await Assert.That(inline.Metadata!.RootElement.GetProperty("file").GetString()).IsEqualTo(text);
        var raw = await Send(engine, RegistryAction.Read, "/teams/g/files/f");
        using var actual = new MemoryStream();
        using var stream = raw.Document!.OpenRead();
        await stream.CopyToAsync(actual);
        await Assert.That(actual.ToArray().SequenceEqual(bytes)).IsTrue();
    }

    [Test]
    [Arguments("utf-16")]
    [Arguments("utf-16BE")]
    public async Task InlineUnmarkedUtf16XmlDoesNotRequireTheDocumentToBeWellFormed(string charset)
    {
        const string text = "<?xml version=\"invalid\"?><document>caf\u00e9";
        var bytes = Encoding.GetEncoding(charset).GetBytes(text);
        var engine = Create(XmlModel);
        using var document = new MemoryStream(bytes);
        await engine.ExecuteAsync(new(RegistryAction.Replace, RegistryPath.Parse("/teams/g/files/f"))
        {
            Document = document,
            ContentType = "application/wsdl+xml"
        }, Writer());

        var inline = await Send(engine, RegistryAction.Read, "/teams/g/files/f$details", null,
            new KeyValuePair<string, string?>("inline", "file"));
        await Assert.That(inline.Metadata!.RootElement.GetProperty("file").GetString()).IsEqualTo(text);
        var raw = await Send(engine, RegistryAction.Read, "/teams/g/files/f");
        using var actual = new MemoryStream();
        using var stream = raw.Document!.OpenRead();
        await stream.CopyToAsync(actual);
        await Assert.That(actual.ToArray().SequenceEqual(bytes)).IsTrue();
    }

    [Test]
    [Arguments("application/octet-stream", "eyJsb29rcyI6Impzb24ifQ==", "file")]
    [Arguments("application/example", "eyJsb29rcyI6Impzb24ifQ==", "file")]
    [Arguments("application/json", "eyJsb29rcyI6Impzb24ifQ==", "file")]
    [Arguments("application/json", "dHJ1ZQ==", "file")]
    [Arguments("application/json", "NDI=", "file")]
    [Arguments("application/json", "ImEi", "file")]
    [Arguments("application/json", "bnVsbA==", "filebase64")]
    [Arguments("application/json", "Im51bGwi", "file")]
    [Arguments("application/json", "IG51bGwK", "filebase64")]
    [Arguments("text/plain", "aGVsbG8K", "file")]
    [Arguments("application/json", "ew==", "filebase64")]
    [Arguments("application/json", "/wCAew==", "filebase64")]
    [Arguments("text/plain", "/wCAew==", "filebase64")]
    [Arguments("application/json", "", "filebase64")]
    public async Task ExactDocumentsSurviveRawAndInlineViews(string contentType, string base64, string expectedAttribute)
    {
        var engine = Create();
        var bytes = Convert.FromBase64String(base64);
        using var document = new MemoryStream(bytes);
        var created = await engine.ExecuteAsync(new(RegistryAction.Replace, RegistryPath.Parse("/teams/g/files/f"))
        {
            Document = document,
            ContentType = contentType
        }, Writer());
        await Assert.That(created.IsDocument).IsTrue();
        using var echo = created.Document!.OpenRead();
        using var copy = new MemoryStream();
        await echo.CopyToAsync(copy);
        await Assert.That(Convert.ToBase64String(copy.ToArray())).IsEqualTo(base64);
        var stored = await Send(engine, RegistryAction.Read, "/teams/g/files/f");
        using var content = stored.Document!.OpenRead();
        using var body = new MemoryStream();
        await content.CopyToAsync(body);
        await Assert.That(Convert.ToBase64String(body.ToArray())).IsEqualTo(base64);
        var inline = await Send(engine, RegistryAction.Read, "/teams/g/files/f$details", null, new KeyValuePair<string, string?>("inline", "file"));
        await Assert.That(inline.Metadata!.RootElement.TryGetProperty(expectedAttribute, out _)).IsTrue();
        await Assert.That(inline.Metadata.RootElement.TryGetProperty(expectedAttribute == "file" ? "filebase64" : "file", out _))
            .IsFalse();
        if (expectedAttribute == "filebase64")
        {
            await Assert.That(inline.Metadata.RootElement.GetProperty("filebase64").GetString()).IsEqualTo(base64);
        }
        else if (contentType != "text/plain")
        {
            await Assert.That(inline.Metadata.RootElement.GetProperty("file").GetRawText()).IsEqualTo(Encoding.UTF8.GetString(bytes));
        }
        else
        {
            await Assert.That(inline.Metadata.RootElement.GetProperty("file").GetString()).IsEqualTo("hello\n");
        }

        var binary = await Send(engine, RegistryAction.Read, "/teams/g/files/f$details", null, new("inline", "file"), new("binary", null));
        await Assert.That(binary.Metadata!.RootElement.GetProperty("filebase64").GetString()).IsEqualTo(base64);
    }

    [Test]
    public async Task ExplicitBinaryMappingKeepsJsonDocumentsEncoded()
    {
        var engine = Create("""
            {"groups":{"teams":{"singular":"team","resources":{
              "files":{"singular":"file","typemap":{"application/example":"binary"}}}}}}
            """);
        var bytes = Encoding.UTF8.GetBytes("""{"looks":"json"}""");
        using var document = new MemoryStream(bytes);
        await engine.ExecuteAsync(new(RegistryAction.Replace, RegistryPath.Parse("/teams/g/files/f"))
        {
            Document = document,
            ContentType = "application/example"
        }, Writer());

        var inline = await Send(engine, RegistryAction.Read, "/teams/g/files/f$details", null,
            new KeyValuePair<string, string?>("inline", "file"));

        await Assert.That(inline.Metadata!.RootElement.GetProperty("filebase64").GetString())
            .IsEqualTo(Convert.ToBase64String(bytes));
        await Assert.That(inline.Metadata.RootElement.TryGetProperty("file", out _)).IsFalse();
    }

    [Test]
    [Arguments("application/json")]
    [Arguments("application/example")]
    public async Task InvalidUnicodeJsonUsesExactBase64InInlineViews(string contentType)
    {
        var engine = Create();
        var bytes = Encoding.UTF8.GetBytes("""{"broken":"\ud800"}""");
        using var document = new MemoryStream(bytes);
        await engine.ExecuteAsync(new(RegistryAction.Replace, RegistryPath.Parse("/teams/g/files/f"))
        {
            Document = document,
            ContentType = contentType
        }, Writer());

        var inline = await Send(engine, RegistryAction.Read, "/teams/g/files/f$details", null,
            new KeyValuePair<string, string?>("inline", "file"));

        await Assert.That(inline.Metadata!.RootElement.GetProperty("filebase64").GetString())
            .IsEqualTo(Convert.ToBase64String(bytes));
        await Assert.That(inline.Metadata.RootElement.TryGetProperty("file", out _)).IsFalse();
    }

    [Test]
    [Arguments("utf-8")]
    [Arguments("iso-8859-1")]
    [Arguments("utf-16")]
    [Arguments("utf-32")]
    public async Task InlineTextDocumentHonorsDeclaredCharsetAndPreservesRawBytes(string charset)
    {
        var engine = Create();
        const string text = "quoted \"text\" \u00e9";
        var encoding = charset switch
        {
            "utf-8" => Encoding.UTF8,
            "iso-8859-1" => Encoding.Latin1,
            "utf-16" => Encoding.BigEndianUnicode,
            "utf-32" => new UTF32Encoding(true, true, true),
            _ => throw new ArgumentOutOfRangeException(nameof(charset))
        };
        var bytes = encoding.GetPreamble().Concat(encoding.GetBytes(text)).ToArray();
        using var document = new MemoryStream(bytes);
        await engine.ExecuteAsync(new(RegistryAction.Replace, RegistryPath.Parse("/teams/g/files/f"))
        {
            Document = document,
            ContentType = $"text/plain; charset=\"{charset}\""
        }, Writer());

        var inline = await Send(engine, RegistryAction.Read, "/teams/g/files/f$details", null,
            new KeyValuePair<string, string?>("inline", "file"));
        await Assert.That(inline.Metadata!.RootElement.GetProperty("file").GetString()).IsEqualTo(text);
        var binary = await Send(engine, RegistryAction.Read, "/teams/g/files/f$details", null,
            new KeyValuePair<string, string?>("inline", "file"), new KeyValuePair<string, string?>("binary", null));
        await Assert.That(binary.Metadata!.RootElement.GetProperty("filebase64").GetString())
            .IsEqualTo(Convert.ToBase64String(bytes));
        var raw = await Send(engine, RegistryAction.Read, "/teams/g/files/f");
        using var actual = new MemoryStream();
        using var stream = raw.Document!.OpenRead();
        await stream.CopyToAsync(actual);
        await Assert.That(actual.ToArray().SequenceEqual(bytes)).IsTrue();
    }

    [Test]
    [Arguments("utf-16")]
    [Arguments("utf-32")]
    public async Task InlineTextWithoutByteOrderMarkUsesBigEndian(string charset)
    {
        var engine = Create();
        var encoding = charset == "utf-16" ? Encoding.BigEndianUnicode : new UTF32Encoding(true, true, true);
        var bytes = encoding.GetBytes("text \u00e9");
        using var document = new MemoryStream(bytes);
        await engine.ExecuteAsync(new(RegistryAction.Replace, RegistryPath.Parse("/teams/g/files/f"))
        {
            Document = document,
            ContentType = $"text/plain; charset={charset}"
        }, Writer());

        var inline = await Send(engine, RegistryAction.Read, "/teams/g/files/f$details", null,
            new KeyValuePair<string, string?>("inline", "file"));
        await Assert.That(inline.Metadata!.RootElement.GetProperty("file").GetString()).IsEqualTo("text \u00e9");
    }

    [Test]
    [Arguments("iso-8859-1")]
    [Arguments("utf-16")]
    public async Task InlineTextMutationEncodesUsingDeclaredCharset(string charset)
    {
        var engine = Create();
        const string text = "caf\u00e9";
        var encoding = charset == "iso-8859-1" ? Encoding.Latin1 : Encoding.Unicode;
        var expected = charset == "utf-16"
            ? encoding.GetPreamble().Concat(encoding.GetBytes(text)).ToArray()
            : encoding.GetBytes(text);
        await Send(engine, RegistryAction.Replace, "/teams/g/files/f$details",
            $$"""{"contenttype":"text/plain; charset={{charset}}","file":"caf\u00e9"}""");

        var raw = await Send(engine, RegistryAction.Read, "/teams/g/files/f");
        using var actual = new MemoryStream();
        using var stream = raw.Document!.OpenRead();
        await stream.CopyToAsync(actual);
        await Assert.That(actual.ToArray().SequenceEqual(expected)).IsTrue();
        var inline = await Send(engine, RegistryAction.Read, "/teams/g/files/f$details", null,
            new KeyValuePair<string, string?>("inline", "file"));
        await Assert.That(inline.Metadata!.RootElement.GetProperty("file").GetString()).IsEqualTo(text);
    }

    [Test]
    [Arguments("unknown-encoding", "text")]
    [Arguments("iso-8859-1", "\u65e5")]
    [Arguments("utf-8; charset=iso-8859-1", "text")]
    public async Task InlineTextMutationRejectsUnavailableOrUnrepresentableCharset(string charset, string text)
    {
        var engine = Create();
        await ExpectCode(() => Send(engine, RegistryAction.Replace, "/teams/g/files/f$details",
            $$"""{"contenttype":"text/plain; charset={{charset}}","file":"{{text}}"}"""), "invalid_attribute");
        await ExpectCode(() => Send(engine, RegistryAction.Read, "/teams/g/files/f"), "not_found");
    }

    [Test]
    public async Task InlineTextWithUnknownCharsetUsesExactBase64()
    {
        var engine = Create();
        byte[] bytes = [65, 66, 67];
        using var document = new MemoryStream(bytes);
        await engine.ExecuteAsync(new(RegistryAction.Replace, RegistryPath.Parse("/teams/g/files/f"))
        {
            Document = document,
            ContentType = "text/plain; charset=unknown-encoding"
        }, Writer());

        var inline = await Send(engine, RegistryAction.Read, "/teams/g/files/f$details", null,
            new KeyValuePair<string, string?>("inline", "file"));
        await Assert.That(inline.Metadata!.RootElement.GetProperty("filebase64").GetString())
            .IsEqualTo(Convert.ToBase64String(bytes));
        await Assert.That(inline.Metadata.RootElement.TryGetProperty("file", out _)).IsFalse();
    }

    [Test]
    [Arguments("utf-8")]
    [Arguments("utf-16")]
    public async Task InlineTextMutationPreservesLeadingByteOrderMarkCharacter(string charset)
    {
        var engine = Create();
        await Send(engine, RegistryAction.Replace, "/teams/g/files/f$details",
            $$"""{"contenttype":"text/plain; charset={{charset}}","file":"\ufefftext"}""");

        var inline = await Send(engine, RegistryAction.Read, "/teams/g/files/f$details", null,
            new KeyValuePair<string, string?>("inline", "file"));
        await Assert.That(inline.Metadata!.RootElement.GetProperty("file").GetString()).IsEqualTo("\ufefftext");
        var raw = await Send(engine, RegistryAction.Read, "/teams/g/files/f");
        var encoding = charset == "utf-8" ? Encoding.UTF8 : Encoding.Unicode;
        var expected = encoding.GetPreamble().Concat(encoding.GetBytes("\ufefftext")).ToArray();
        using var actual = new MemoryStream();
        using var stream = raw.Document!.OpenRead();
        await stream.CopyToAsync(actual);
        await Assert.That(actual.ToArray().SequenceEqual(expected)).IsTrue();
    }

    [Test]
    [Arguments("utf-16BE")]
    [Arguments("utf-16LE")]
    [Arguments("utf-32BE")]
    [Arguments("utf-32LE")]
    public async Task InlineTextWithExplicitByteOrderKeepsLeadingCharacterWithoutAddingMarker(string charset)
    {
        var engine = Create();
        await Send(engine, RegistryAction.Replace, "/teams/g/files/f$details",
            $$"""{"contenttype":"text/plain; charset={{charset}}","file":"\ufefftext"}""");

        var inline = await Send(engine, RegistryAction.Read, "/teams/g/files/f$details", null,
            new KeyValuePair<string, string?>("inline", "file"));
        await Assert.That(inline.Metadata!.RootElement.GetProperty("file").GetString()).IsEqualTo("\ufefftext");
        var raw = await Send(engine, RegistryAction.Read, "/teams/g/files/f");
        var expected = Encoding.GetEncoding(charset).GetBytes("\ufefftext");
        using var actual = new MemoryStream();
        using var stream = raw.Document!.OpenRead();
        await stream.CopyToAsync(actual);
        await Assert.That(actual.ToArray().SequenceEqual(expected)).IsTrue();
    }

    [Test]
    public async Task InlineEmptyUtf16TextMutationCreatesAnEmptyDocument()
    {
        var engine = Create();
        await Send(engine, RegistryAction.Replace, "/teams/g/files/f$details",
            """{"contenttype":"text/plain; charset=utf-16","file":""}""");

        var raw = await Send(engine, RegistryAction.Read, "/teams/g/files/f");
        await Assert.That(raw.Document!.Length).IsEqualTo(0);
        var inline = await Send(engine, RegistryAction.Read, "/teams/g/files/f$details", null,
            new KeyValuePair<string, string?>("inline", "file"));
        await Assert.That(inline.Metadata!.RootElement.GetProperty("filebase64").GetString()).IsEqualTo("");
    }

    [Test]
    public async Task BinaryFlagChangesOnlyInlineResourceAndVersionDocumentEncoding()
    {
        var engine = Create();
        var bytes = Encoding.UTF8.GetBytes("""{"looks":"json"}""");
        var base64 = Convert.ToBase64String(bytes);
        using var document = new MemoryStream(bytes);
        await engine.ExecuteAsync(new(RegistryAction.Replace, RegistryPath.Parse("/teams/g/files/f"))
        {
            Document = document,
            ContentType = "application/json"
        }, Writer());

        var group = await Send(engine, RegistryAction.Read, "/teams/g");
        var groupWithBinary = await Send(engine, RegistryAction.Read, "/teams/g", null,
            new KeyValuePair<string, string?>("binary", null));
        await Assert.That(groupWithBinary.Metadata!.RootElement.GetRawText()).IsEqualTo(group.Metadata!.RootElement.GetRawText());

        var resource = await Send(engine, RegistryAction.Read, "/teams/g/files/f$details", null,
            new KeyValuePair<string, string?>("inline", "file"));
        await Assert.That(resource.Metadata!.RootElement.GetProperty("file").GetProperty("looks").GetString()).IsEqualTo("json");
        var binaryResource = await Send(engine, RegistryAction.Read, "/teams/g/files/f$details", null,
            new KeyValuePair<string, string?>("inline", "file"), new KeyValuePair<string, string?>("binary", null));
        await Assert.That(binaryResource.Metadata!.RootElement.GetProperty("filebase64").GetString()).IsEqualTo(base64);
        await Assert.That(binaryResource.Metadata.RootElement.TryGetProperty("file", out _)).IsFalse();

        var versionPath = "/teams/g/files/f/versions/1$details";
        var version = await Send(engine, RegistryAction.Read, versionPath, null,
            new KeyValuePair<string, string?>("inline", "file"));
        await Assert.That(version.Metadata!.RootElement.GetProperty("file").GetProperty("looks").GetString()).IsEqualTo("json");
        var binaryVersion = await Send(engine, RegistryAction.Read, versionPath, null,
            new KeyValuePair<string, string?>("inline", "file"), new KeyValuePair<string, string?>("binary", null));
        await Assert.That(binaryVersion.Metadata!.RootElement.GetProperty("filebase64").GetString()).IsEqualTo(base64);
        await Assert.That(binaryVersion.Metadata.RootElement.TryGetProperty("file", out _)).IsFalse();

        var notInlined = await Send(engine, RegistryAction.Read, "/teams/g/files/f$details", null,
            new KeyValuePair<string, string?>("binary", null));
        await Assert.That(notInlined.Metadata!.RootElement.TryGetProperty("file", out _)).IsFalse();
        await Assert.That(notInlined.Metadata.RootElement.TryGetProperty("filebase64", out _)).IsFalse();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task OversizedInlineDocumentsReportTooLargeWithoutSuppressingMetadata(bool binary)
    {
        var store = new InMemoryRegistryPersistence();
        var writer = Create(persistence: store);
        const string path = "/teams/g/files/f";
        await using var document = new MemoryStream(Encoding.UTF8.GetBytes(
            "{\"large\":\"" + new string('x', 32_768) + "\"}"));
        await writer.ExecuteAsync(new(RegistryAction.Replace, RegistryPath.Parse(path))
        {
            Document = document,
            ContentType = "application/json"
        }, Writer());

        var bounded = Create(persistence: store, limits: new() { MaxResponseBytes = 1024 });
        KeyValuePair<string, string?>[] flags = binary ? [new("inline", "file"), new("binary", null)] : [new("inline", "file")];
        await ExpectCode(() => Send(bounded, RegistryAction.Read, path + "$details", null, flags), "too_large");
        var metadata = await Send(bounded, RegistryAction.Read, path + "$details");
        await Assert.That(metadata.Metadata!.RootElement.GetProperty("versionid").GetString()).IsEqualTo("1");
    }

    [Test]
    [Arguments(false, 0)]
    [Arguments(true, 0)]
    [Arguments(false, 70)]
    [Arguments(true, 70)]
    public async Task PaddedJsonFitsWhenItsInlineRepresentationFits(bool padded, int wrappingArrays)
    {
        var store = new InMemoryRegistryPersistence();
        const string path = "/teams/g/files/f";
        var compact = new string('[', wrappingArrays) + """{"value":"kept","array":[1,true]}""" +
            new string(']', wrappingArrays);
        var source = Encoding.UTF8.GetBytes((padded ? new string(' ', 2048) : " ") + compact + "\n");
        await using var document = new MemoryStream(source);
        var limits = new RegistryLimits { Json = new RegistryJsonLimits { MaxDepth = 96 } };
        var writer = Create(persistence: store, limits: limits);
        await writer.ExecuteAsync(new(RegistryAction.Replace, RegistryPath.Parse(path))
        {
            Document = document,
            ContentType = "application/json"
        }, Writer());

        var flag = new KeyValuePair<string, string?>("inline", "file");
        var unbounded = await Send(writer, RegistryAction.Read, path + "$details", null, flag);
        var expected = unbounded.Metadata!.RootElement.GetRawText();
        var bytes = Encoding.UTF8.GetByteCount(expected);
        await Assert.That(source.Length > bytes).IsEqualTo(padded);
        var bounded = Create(persistence: store, limits: limits with { MaxResponseBytes = bytes });
        var response = await Send(bounded, RegistryAction.Read, path + "$details", null, flag);
        await Assert.That(response.Metadata!.RootElement.GetRawText()).IsEqualTo(expected);
        await Assert.That(response.Metadata.RootElement.GetProperty("file").GetRawText()).IsEqualTo(compact);

        var tooSmall = Create(persistence: store, limits: limits with { MaxResponseBytes = bytes - 1 });
        await ExpectCode(() => Send(tooSmall, RegistryAction.Read, path + "$details", null, flag), "too_large");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task EscapedInlineContentFitsItsExactResponseByteBudget(bool binary)
    {
        var store = new InMemoryRegistryPersistence();
        const string path = "/teams/g/files/f";
        var text = new string('x', 255) + "\U0001F642+\n\"\\";
        var source = binary ? Enumerable.Repeat((byte)0xfb, 193).ToArray() : Encoding.UTF8.GetBytes(text);
        await using var document = new MemoryStream(source);
        var writer = Create(persistence: store);
        await writer.ExecuteAsync(new(RegistryAction.Replace, RegistryPath.Parse(path))
        {
            Document = document,
            ContentType = binary ? "application/octet-stream" : "text/plain; charset=utf-8"
        }, Writer());

        const string version = path + "/versions/1$details";
        KeyValuePair<string, string?>[] flags = binary ? [new("inline", "file"), new("binary", null)] : [new("inline", "file")];
        var expected = (await Send(writer, RegistryAction.Read, version, null, flags)).Metadata!.RootElement;
        if (binary) { await Assert.That(expected.GetProperty("filebase64").GetRawText()).Contains("\\u002B"); }
        var bytes = Encoding.UTF8.GetByteCount(expected.GetRawText());
        var bounded = Create(persistence: store, limits: new() { MaxResponseBytes = bytes });
        var response = await Send(bounded, RegistryAction.Read, version, null, flags);
        await Assert.That(response.Metadata!.RootElement.GetProperty(binary ? "filebase64" : "file").GetString())
            .IsEqualTo(binary ? Convert.ToBase64String(source) : text);
        await Assert.That(response.Metadata.RootElement.GetRawText()).IsEqualTo(expected.GetRawText());

        var tooSmall = Create(persistence: store, limits: new() { MaxResponseBytes = bytes - 1 });
        await ExpectCode(() => Send(tooSmall, RegistryAction.Read, version, null, flags), "too_large");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task DocumentViewSelectsMetadataOnBareDocumentRoutes(bool version)
    {
        var engine = Create();
        const string resource = "/teams/g/files/f";
        await Send(engine, RegistryAction.Replace, resource + "$details",
            """{"name":"only on the Version","filebase64":"AAE="}""");
        var route = version ? resource + "/versions/1" : resource;
        var raw = await Send(engine, RegistryAction.Read, route);
        await Assert.That(raw.IsDocument).IsTrue();

        var view = await Send(engine, RegistryAction.Read, route, null,
            new KeyValuePair<string, string?>("doc", null));
        await Assert.That(view.IsDocument).IsFalse();
        var entity = view.Metadata!.RootElement;
        await Assert.That(entity.GetProperty("self").GetString()).IsEqualTo("#");
        await Assert.That(entity.GetProperty("xid").GetString()).IsEqualTo(route);
        await Assert.That(entity.TryGetProperty("name", out _)).IsEqualTo(version);
        await Assert.That(entity.TryGetProperty("filebase64", out _)).IsFalse();
    }

    [Test]
    public async Task ExportUsesRelativePointersAndNoDefaultProjection()
    {
        var engine = Create();
        await Send(engine, RegistryAction.Replace, "/teams/g/files/f$details", """{"name":"default name","filebase64":"AAE="}""");
        var export = (await Send(engine, RegistryAction.Read, "/export")).Metadata!.RootElement;
        var resource = export.GetProperty("teams").GetProperty("g").GetProperty("files").GetProperty("f");
        await Assert.That(resource.TryGetProperty("name", out _)).IsFalse();
        var resourceSelf = resource.GetProperty("self").GetString()!;
        var resourceXid = resource.GetProperty("xid").GetString()!;
        await Assert.That(resourceSelf).IsEqualTo("#/teams/g/files/f");
        await Assert.That(resourceSelf.EndsWith(resourceXid, StringComparison.Ordinal)).IsTrue();
        await Assert.That(resource.GetProperty("meta").GetProperty("defaultversionurl").GetString()).IsEqualTo("#/teams/g/files/f/versions/1");
        var version = resource.GetProperty("versions").GetProperty("1");
        await Assert.That(version.GetProperty("filebase64").GetString()).IsEqualTo("AAE=");
        var versionSelf = version.GetProperty("self").GetString()!;
        var versionXid = version.GetProperty("xid").GetString()!;
        await Assert.That(versionSelf.EndsWith(versionXid, StringComparison.Ordinal)).IsTrue();
        await Assert.That(export.TryGetProperty("modelsource", out _)).IsTrue();
        await Assert.That(export.TryGetProperty("capabilities", out _)).IsTrue();
    }

    [Test]
    [Arguments(RegistryAction.Replace, true, false, "application/json; charset=utf-8")]
    [Arguments(RegistryAction.Patch, true, false, "text/plain")]
    [Arguments(RegistryAction.Patch, true, true, "text/plain")]
    [Arguments(RegistryAction.Patch, false, false, "application/json; charset=utf-8")]
    [Arguments(RegistryAction.Patch, false, true, "application/json; charset=utf-8")]
    public async Task InlineDocumentWritesSelectContentTypeFromRequestOrRetainedMetadata(
        RegistryAction action, bool hasContentType, bool base64, string expected)
    {
        const string path = "/teams/g/files/f";
        const string details = path + "$details";
        var engine = Create();
        await Send(engine, RegistryAction.Replace, details, hasContentType ? """{"contenttype":"text/plain"}""" : "{}");
        var operation = new RegistryOperation(action, RegistryPath.Parse(details))
        {
            Metadata = RegistryJson.Parse(base64 ? """{"filebase64":"YQ=="}""" : """{"file":"a"}"""),
            ContentType = "application/json; charset=utf-8"
        };
        var written = await engine.ExecuteAsync(operation, Writer());
        await Assert.That(written.Metadata!.RootElement.GetProperty("contenttype").GetString()).IsEqualTo(expected);
        var read = await Send(engine, RegistryAction.Read, details);
        await Assert.That(read.Metadata!.RootElement.GetProperty("contenttype").GetString()).IsEqualTo(expected);
    }

    [Test]
    [Arguments(RegistryAction.Replace, """{"file":null}""")]
    [Arguments(RegistryAction.Patch, """{"filebase64":null}""")]
    [Arguments(RegistryAction.Patch, """{"fileurl":null}""")]
    public async Task MetadataReplacementPreservesDocumentAndNullMakesItPresentEmpty(
        RegistryAction metadataAction, string nullDocument)
    {
        var store = new InMemoryRegistryPersistence();
        var engine = Create(persistence: store);
        await Send(engine, RegistryAction.Replace, "/teams/g/files/f$details",
            """{"filebase64":"/wA=","contenttype":"application/octet-stream"}""");
        await Send(engine, metadataAction, "/teams/g/files/f$details", """{"description":"not the document"}""");
        engine = Create(persistence: store);
        var retained = await Send(engine, RegistryAction.Read, "/teams/g/files/f");
        using (var stream = retained.Document!.OpenRead())
        using (var bytes = new MemoryStream())
        {
            await stream.CopyToAsync(bytes);
            await Assert.That(Convert.ToBase64String(bytes.ToArray())).IsEqualTo("/wA=");
        }

        await Send(engine, RegistryAction.Patch, "/teams/g/files/f$details", nullDocument);
        var empty = await Send(engine, RegistryAction.Read, "/teams/g/files/f");
        await Assert.That(empty.Document).IsNotNull();
        await Assert.That(empty.Document!.Length).IsEqualTo(0);
    }

    [Test]
    [Arguments("""{"file":"updated","contenttype":"text/plain"}""")]
    [Arguments("""{"filebase64":"dXBkYXRlZA=="}""")]
    public async Task DocumentFormsReplaceEachOtherAndConflictsPreserveTheSelectedForm(string localForm)
    {
        const string path = "/teams/g/files/f";
        const string details = path + "$details";
        var store = new InMemoryRegistryPersistence();
        var engine = new RegistryEngine(new()
        {
            RegistryId = "document-forms",
            PublicRoot = new Uri("https://registry.example/catalog"),
            Model = RegistryModel.Compile(RegistryJson.Parse(Model)),
            DocumentReferencePolicy = new ValidationIntegrationTests.ReferencePolicy()
        }, store, new PermitPolicy());
        await Send(engine, RegistryAction.Replace, details, """{"filebase64":"AQI="}""");
        var external = await Send(engine, RegistryAction.Patch, details,
            """{"fileurl":"https://documents.example/source"}""");
        await Assert.That(external.Metadata!.RootElement.GetProperty("fileurl").GetString())
            .IsEqualTo("https://documents.example/source");
        using (var snapshot = await store.ReadSnapshotAsync())
        {
            await Assert.That(snapshot.Find(path + "/versions/1")!.HasDocument).IsFalse();
        }

        await ExpectCode(() => Send(engine, RegistryAction.Patch, details, """{"file":null,"filebase64":null}"""), "one_resource");
        await ExpectCode(() => Send(engine, RegistryAction.Patch, details,
            """{"file":"conflict","fileurl":"https://documents.example/other"}"""), "one_resource");
        await ExpectCode(() => Send(engine, RegistryAction.Patch, details,
            """{"filebase64":"AQI=","fileurl":"https://documents.example/other"}"""), "one_resource");
        var unchanged = (await Send(engine, RegistryAction.Read, details)).Metadata!.RootElement;
        await Assert.That(unchanged.GetRawText()).IsEqualTo(external.Metadata.RootElement.GetRawText());

        const string version = path + "/versions/1";
        await Send(engine, RegistryAction.Patch, version + "$details", """{"description":"metadata only"}""");
        foreach (var flags in new KeyValuePair<string, string?>[][] { [], [new("doc", null), new("inline", "file")] })
        {
            var metadata = (await Send(engine, RegistryAction.Read, version + "$details", null, flags)).Metadata!.RootElement;
            await Assert.That(metadata.GetProperty("description").GetString()).IsEqualTo("metadata only");
            await Assert.That(metadata.GetProperty("fileurl").GetString()).IsEqualTo("https://documents.example/source");
            await Assert.That(metadata.TryGetProperty("file", out _)).IsFalse();
            await Assert.That(metadata.TryGetProperty("filebase64", out _)).IsFalse();
        }

        var replaced = await Send(engine, RegistryAction.Patch, details, localForm);
        await Assert.That(replaced.Metadata!.RootElement.TryGetProperty("fileurl", out _)).IsFalse();
        var binary = (await Send(engine, RegistryAction.Read, version + "$details", null,
            new("inline", "file"), new("binary", null))).Metadata!.RootElement;
        await Assert.That(binary.GetProperty("filebase64").GetString()).IsEqualTo("dXBkYXRlZA==");
        await Assert.That(binary.TryGetProperty("file", out _)).IsFalse();
        await Assert.That(binary.TryGetProperty("fileurl", out _)).IsFalse();
        var raw = await Send(engine, RegistryAction.Read, path);
        using var stream = raw.Document!.OpenRead();
        using var reader = new StreamReader(stream);
        await Assert.That(await reader.ReadToEndAsync()).IsEqualTo("updated");
    }

    [Test]
    [Arguments("""{"file":null}""")]
    [Arguments("""{"filebase64":null}""")]
    [Arguments("""{"fileurl":null}""")]
    public async Task ExplicitNullReplacesAnExternalDocumentWithAnEmptyLocalDocument(string nullDocument)
    {
        const string path = "/teams/g/files/f";
        const string details = path + "$details";
        var engine = new RegistryEngine(new()
        {
            RegistryId = "external-document",
            PublicRoot = new Uri("https://registry.example/catalog"),
            Model = RegistryModel.Compile(RegistryJson.Parse(Model)),
            DocumentReferencePolicy = new ValidationIntegrationTests.ReferencePolicy()
        }, new InMemoryRegistryPersistence(), new PermitPolicy());
        var created = await Send(engine, RegistryAction.Replace, details,
            """{"fileurl":"https://documents.example/source"}""");
        await Assert.That(created.Metadata!.RootElement.GetProperty("fileurl").GetString())
            .IsEqualTo("https://documents.example/source");

        var replaced = await Send(engine, RegistryAction.Patch, details, nullDocument);
        await Assert.That(replaced.Metadata!.RootElement.TryGetProperty("fileurl", out _)).IsFalse();
        var empty = await Send(engine, RegistryAction.Read, path);
        await Assert.That(empty.Document).IsNotNull();
        await Assert.That(empty.Document!.Length).IsEqualTo(0);
    }

    [Test]
    public async Task Base64DocumentUsesDecodedByteLimitAndPreservesTheExistingDocumentOnRejection()
    {
        const string path = "/teams/g/files/f";
        const string details = path + "$details";
        var engine = Create(limits: new() { MaxDocumentBytes = 2 });
        await Send(engine, RegistryAction.Replace, details, """{"filebase64":" /w\tA=\r\n"}""");
        await ExpectCode(() => Send(engine, RegistryAction.Patch, details, """{"filebase64":"AQID"}"""),
            "request_too_large");
        await ExpectCode(() => Send(engine, RegistryAction.Patch, details, """{"filebase64":"AQID????"}"""),
            "invalid_attribute");

        var retained = await Send(engine, RegistryAction.Read, path);
        using var stream = retained.Document!.OpenRead();
        using var bytes = new MemoryStream();
        await stream.CopyToAsync(bytes);
        await Assert.That(Convert.ToBase64String(bytes.ToArray())).IsEqualTo("/wA=");
    }

    [Test]
    public async Task OversizeBodyAndCancellationDoNotPublishImplicitParents()
    {
        var engine = Create(limits: new() { MaxDocumentBytes = 3 });
        using var tooLarge = new MemoryStream(Encoding.UTF8.GetBytes("1234"));
        await ExpectCode(() => engine.ExecuteAsync(new(RegistryAction.Replace, RegistryPath.Parse("/teams/g/files/f"))
        {
            Document = tooLarge
        }, Writer()), "request_too_large");
        using var canceled = new CancellationTokenSource();
        await canceled.CancelAsync();
        await Assert.That(async () => await engine.ExecuteAsync(new(RegistryAction.Replace, RegistryPath.Parse("/teams/g"))
        {
            Metadata = RegistryJson.Parse("{}")
        }, Writer(), canceled.Token)).Throws<OperationCanceledException>();
        await Assert.That((await Send(engine, RegistryAction.Read, "/")).Metadata!.RootElement.GetProperty("teamscount").GetInt32()).IsEqualTo(0);
    }
}
