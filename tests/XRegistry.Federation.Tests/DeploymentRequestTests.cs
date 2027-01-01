// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text;
using TUnit.Assertions;
using TUnit.Core;

namespace XRegistry.Federation.Tests;

public sealed class DeploymentRequestTests
{
    private const string Target = "/groups/g/resources/r/versions/v1";
    private const string Digest = "sha256:e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855";

    [Test]
    public async Task OpcUaDeploymentMethodsPreserveNativeArgumentsAndMetadata()
    {
        await Assert.That(DecodeUa("GetLimits", []) is DeploymentRequest.Limits).IsTrue();
        string[] fields = ["name"];
        var target = (DeploymentRequest.InspectTarget)DecodeUa("InspectTarget", [Target, fields]);
        await Assert.That(target.Target.ToXid()).IsEqualTo(Target);
        await Assert.That(target.Fields[0]).IsEqualTo("name");
        var begin = (DeploymentRequest.Begin)DecodeUa("Begin", [Target, "replace", "null"]);
        await Assert.That(begin.Mode).IsEqualTo(DeploymentMode.Replace);
        await Assert.That(begin.Descriptor).IsNull();
        var inspect = (DeploymentRequest.InspectStage)DecodeUa("InspectStage", [Target, ""]);
        await Assert.That(inspect.Stage).IsNull();
        byte[] source = [0xff, 0x00];
        var append = (DeploymentRequest.Append)DecodeUa("Append", ["stage", ulong.MaxValue, source]);
        source[0] = 0;
        await Assert.That(append.Offset).IsEqualTo(ulong.MaxValue);
        await Assert.That(Convert.ToHexString(append.Data.Span)).IsEqualTo("FF00");
        var commit = (DeploymentRequest.Commit)DecodeUa("Commit",
            ["stage", "token", """{"stage":"authored","token":null}"""]);
        await Assert.That(commit.Stage).IsEqualTo("stage");
        await Assert.That(commit.Metadata.GetProperty("stage").GetString()).IsEqualTo("authored");
        await Assert.That(commit.Metadata.GetProperty("token").ValueKind).IsEqualTo(System.Text.Json.JsonValueKind.Null);
        var abort = (DeploymentRequest.Abort)DecodeUa("Abort", [Target, "stage"]);
        await Assert.That(abort.Target.ToXid()).IsEqualTo(Target);
        await Assert.That(abort.Stage).IsEqualTo("stage");
    }

    [Test]
    public async Task OpcUaControlLimitCountsBinaryArgumentsNotAJsonEnvelope()
    {
        const string metadata = """{"x":"é"}""";
        foreach (var (method, arguments, bytes) in new (string, object?[], int)[]
        {
            ("GetLimits", [], 0),
            ("InspectTarget", [Target, Array.Empty<string>()], 4 + Target.Length + 4),
            ("InspectTarget", [Target, new[] { "name", "é" }], 4 + Target.Length + 4 + 4 + 4 + 4 + 2),
            ("Begin", [Target, "create", "null"], 4 + Target.Length + 4 + 6 + 4 + 4),
            ("InspectStage", [Target, ""], 4 + Target.Length + 4),
            ("Append", ["stage", ulong.MaxValue, new byte[] { 0, 1 }], 4 + 5 + 8),
            ("Commit", ["stage", "token", metadata], 4 + 5 + 4 + 5 + 4 + 10),
            ("Abort", [Target, "stage"], 4 + Target.Length + 4 + 5)
        })
        {
            var exact = new RegistryJsonLimits { MaxBytes = bytes };
            var request = OpcUaDeploymentRequest.Decode(method, arguments, exact, 2);
            var encoded = OpcUaDeploymentRequest.Encode(request, exact, 2);
            await Assert.That(encoded.Method).IsEqualTo(method);
            if (bytes == 0) { continue; }

            var shortByOne = exact with { MaxBytes = bytes - 1 };
            var decode = await Assert.That(() => OpcUaDeploymentRequest.Decode(method, arguments, shortByOne, 2))
                .Throws<RegistryException>();
            await Assert.That(decode!.Diagnostic.Code).IsEqualTo("limit_exceeded");
            var encode = await Assert.That(() => OpcUaDeploymentRequest.Encode(request, shortByOne, 2))
                .Throws<RegistryException>();
            await Assert.That(encode!.Diagnostic.Code).IsEqualTo("limit_exceeded");
        }
    }

    [Test]
    public async Task OpcUaDeploymentMethodsRejectMalformedControlsAndOversizedChunks()
    {
        foreach (var (method, arguments, code) in new (string, object?[], string)[]
        {
            ("Append", ["stage", 1L, new byte[] { 1 }], "invalid_request"),
            ("Append", ["stage", 1UL, new byte[] { 1, 2, 3 }], "limit_exceeded"),
            ("Append", ["stage", 1UL, Array.Empty<byte>()], "invalid_request"),
            ("InspectTarget", [Target, new string[] { "name", "name" }], "invalid_request"),
            ("Begin", [Target, "create", " null "], "invalid_request"),
            ("Commit", ["stage", "token", """{"x":1,"x":2}"""], "invalid_request"),
            ("Commit", ["stage", "token", "{\"name\":\"" + new string('x', 300) + "\"}"], "limit_exceeded"),
            ("Close", [], "unsupported_operation")
        })
        {
            var failure = await Assert.That(() => DecodeUa(method, arguments)).Throws<RegistryException>();
            await Assert.That(failure!.Diagnostic.Code).IsEqualTo(code);
        }
    }

    [Test]
    public async Task OpcUaDeploymentWriterRoundTripsMethodNamesAndKeepsAppendBytesNative()
    {
        var target = RegistryPath.Parse(Target);
        var metadata = RegistryJson.Parse("""{"token":"application","stage":null}""").RootElement;
        var requests = new (DeploymentRequest Request, string Method, int ArgumentCount)[]
        {
            (new DeploymentRequest.Limits(), "GetLimits", 0),
            (new DeploymentRequest.InspectTarget(target, ["name"]), "InspectTarget", 2),
            (new DeploymentRequest.Begin(target, DeploymentMode.Replace, null), "Begin", 3),
            (new DeploymentRequest.InspectStage(target, null), "InspectStage", 2),
            (new DeploymentRequest.Append("stage", ulong.MaxValue, new byte[] { 0xff, 0x00 }), "Append", 3),
            (new DeploymentRequest.Commit("stage", "opaque", metadata), "Commit", 3),
            (new DeploymentRequest.Abort(target, "stage"), "Abort", 2)
        };
        foreach (var (request, method, count) in requests)
        {
            var encoded = OpcUaDeploymentRequest.Encode(request, new() { MaxBytes = 256 }, 2);
            await Assert.That(encoded.Method).IsEqualTo(method);
            await Assert.That(encoded.Arguments.Length).IsEqualTo(count);
            var decoded = DecodeUa(encoded.Method, encoded.Arguments);
            await Assert.That(decoded.GetType()).IsEqualTo(request.GetType());
            switch (request)
            {
                case DeploymentRequest.Begin:
                    await Assert.That((string?)encoded.Arguments[2]).IsEqualTo("null");
                    break;
                case DeploymentRequest.InspectStage:
                    await Assert.That((string?)encoded.Arguments[1]).IsEqualTo("");
                    break;
                case DeploymentRequest.Append append:
                    await Assert.That((ulong)encoded.Arguments[1]!).IsEqualTo(ulong.MaxValue);
                    var chunk = (byte[])encoded.Arguments[2]!;
                    await Assert.That(Convert.ToHexString(chunk)).IsEqualTo("FF00");
                    chunk[0] = 0;
                    await Assert.That(Convert.ToHexString(append.Data.Span)).IsEqualTo("FF00");
                    break;
                case DeploymentRequest.Commit:
                    await Assert.That((string?)encoded.Arguments[2]).IsEqualTo(metadata.GetRawText());
                    break;
            }
        }

        var oversized = new DeploymentRequest.Append("stage", 0, new byte[] { 1, 2, 3 });
        var failure = await Assert.That(() => OpcUaDeploymentRequest.Encode(oversized, new(), 2)).Throws<RegistryException>();
        await Assert.That(failure!.Diagnostic.Code).IsEqualTo("limit_exceeded");
    }

    private static DeploymentRequest DecodeUa(string method, IReadOnlyList<object?> inputs) =>
        OpcUaDeploymentRequest.Decode(method, inputs, new() { MaxBytes = 256 }, 2);

    [Test]
    public async Task MqttControlWriterKeepsOperationArgumentsAndTransportIdentitySeparate()
    {
        var target = RegistryPath.Parse(Target);
        var commit = new DeploymentRequest.Commit("transport", "token",
            RegistryJson.Parse("""{"stage":"authored","data":null}""").RootElement);
        var operations = new (DeploymentRequest Request, string Name, string[] Arguments)[]
        {
            (new DeploymentRequest.Limits(), "limits", []),
            (new DeploymentRequest.InspectTarget(target, ["tag"]), "inspectTarget", ["target", "fields"]),
            (new DeploymentRequest.Begin(target, DeploymentMode.Create, new(0, Digest, null)),
                "begin", ["target", "mode", "descriptor"]),
            (new DeploymentRequest.InspectStage(target, null), "inspectStage", ["target"]),
            (new DeploymentRequest.Abort(target, "transport"), "abort", ["target", "stage"]),
            (commit, "commit", ["stage", "token", "metadata"]),
        };
        foreach (var (request, name, arguments) in operations)
        {
            var bytes = MqttDeploymentRequest.Encode(request, new(), 1);
            var root = RegistryJson.Parse(bytes).RootElement;
            await Assert.That(root.GetProperty("operation").GetString()).IsEqualTo(name);
            await Assert.That(root.GetProperty("arguments").EnumerateObject().Select(static item => item.Name)
                .Order(StringComparer.Ordinal).SequenceEqual(arguments.Order(StringComparer.Ordinal))).IsTrue();
            await Assert.That(MqttDeploymentRequest.Decode(bytes, new(), 1).GetType()).IsEqualTo(request.GetType());
        }

        var bytesWithMetadata = MqttDeploymentRequest.Encode(commit, new(), 1);
        var decoded = (DeploymentRequest.Commit)MqttDeploymentRequest.Decode(bytesWithMetadata, new(), 1);
        await Assert.That(decoded.Stage).IsEqualTo("transport");
        await Assert.That(decoded.Metadata.GetRawText()).IsEqualTo(commit.Metadata.GetRawText());
    }

    [Test]
    public async Task MqttControlWriterBoundsExpandedAppendBeforeDispatch()
    {
        var append = new DeploymentRequest.Append("stage", 0, new byte[128]);
        var exact = MqttDeploymentRequest.Encode(append, new(), 128);
        var encoded = MqttDeploymentRequest.Encode(append, new() { MaxBytes = exact.Length }, 128);
        await Assert.That(encoded.SequenceEqual(exact)).IsTrue();
        var wireLimit = await Assert.That(() =>
            MqttDeploymentRequest.Encode(append, new() { MaxBytes = exact.Length - 1 }, 128)).Throws<RegistryException>();
        await Assert.That(wireLimit!.Diagnostic.Code).IsEqualTo("limit_exceeded");
        var chunkLimit = await Assert.That(() => MqttDeploymentRequest.Encode(append, new(), 127)).Throws<RegistryException>();
        await Assert.That(chunkLimit!.Diagnostic.Path).IsEqualTo("/data");
    }

    [Test]
    [Arguments("YWI=", 2, null)]
    [Arguments("YWI=", 1, "limit_exceeded")]
    [Arguments("YWI", 2, "invalid_request")]
    [Arguments("YWJ=", 2, "invalid_request")]
    [Arguments("YW I=", 2, "invalid_request")]
    [Arguments("_w==", 2, "invalid_request")]
    [Arguments("", 2, "invalid_request")]
    public async Task MqttAppendChecksCanonicalBytesAndDecodedBudget(string data, int maxChunkBytes, string? code)
    {
        var body = $$"""{"stage":"Upload-2","offset":"18446744073709551615","data":"{{data}}"}""";
        if (code is not null)
        {
            var failure = await Assert.That(() => DecodeMqtt("append", body, maxChunkBytes)).Throws<RegistryException>();
            await Assert.That(failure!.Diagnostic.Code).IsEqualTo(code);
            return;
        }
        var decoded = (DeploymentRequest.Append)DecodeMqtt("append", body, maxChunkBytes);
        await Assert.That(decoded.Stage).IsEqualTo("Upload-2");
        await Assert.That(decoded.Offset).IsEqualTo(ulong.MaxValue);
        await Assert.That(Convert.ToHexString(decoded.Data.Span)).IsEqualTo("6162");
    }

    [Test]
    public async Task MqttControlUsesEmbeddedStageAndKeepsCallerMetadataSeparate()
    {
        var commit = (DeploymentRequest.Commit)DecodeMqtt("commit",
            """{"stage":"Transport","token":"Opaque","metadata":{"stage":"authored","profile":"domain"}}""");
        await Assert.That(commit.Stage).IsEqualTo("Transport");
        await Assert.That(commit.Token).IsEqualTo("Opaque");
        await Assert.That(commit.Metadata.GetProperty("stage").GetString()).IsEqualTo("authored");
        await Assert.That(commit.Metadata.GetProperty("profile").GetString()).IsEqualTo("domain");
        var abort = (DeploymentRequest.Abort)DecodeMqtt("abort", $$"""{"target":"{{Target}}","stage":"Transport"}""");
        await Assert.That(abort.Target.ToXid()).IsEqualTo(Target);
        await Assert.That(abort.Stage).IsEqualTo("Transport");
    }

    [Test]
    [Arguments("""{"profile":"xreg-deploy/1","operation":"limits","arguments":{"grant":"other"}}""", "invalid_request")]
    [Arguments("""{"profile":"xreg-deploy/1","operation":"limits","arguments":{},"principal":"other"}""", "invalid_request")]
    [Arguments("""{"profile":"xreg-deploy/1","operation":"limits","arguments":[] }""", "invalid_request")]
    [Arguments("""{"profile":"xreg-deploy/1","operation":"limits","arguments":{},"arguments":{}}""", "invalid_request")]
    [Arguments("""{"profile":"mrpc/1.0","operation":"limits","arguments":{}}""", "invalid_request")]
    [Arguments("""{"profile":"xreg-deploy/1","operation":"unknown","arguments":{}}""", "unsupported_operation")]
    public async Task MqttControlsRejectUnrecognizedProfilesAndNonExactRecords(string body, string code)
    {
        var failure = await Assert.That(() => MqttDeploymentRequest.Decode(Encoding.UTF8.GetBytes(body), new(), 1))
            .Throws<RegistryException>();
        await Assert.That(failure!.Diagnostic.Code).IsEqualTo(code);
    }

    [Test]
    public async Task MqttDeploymentAdmissionChecksTheConfiguredTopicPairAndProperties()
    {
        const string request = "deploy/grant/request";
        const string reply = "deploy/grant/reply";
        var message = new MqttPublishProperties(request, 1, false, reply,
            new byte[16] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16 }, 1, "application/json", 1, []);
        await Assert.That(MqttDeploymentRequest.IsAdmitted(message, request, reply)).IsTrue();
        foreach (var rejected in new[]
        {
            message with { Topic = "deploy/Grant/request" },
            message with { ResponseTopic = "deploy/other/reply" },
            message with { QualityOfService = 0 },
            message with { Retain = true },
            message with { UserProperties = [new("__protVer", "1.0")] },
            message with { CorrelationData = new byte[15] },
            message with { MessageExpiryInterval = 0 },
            message with { ContentType = "text/plain" },
            message with { PayloadFormatIndicator = 0 }
        })
        {
            await Assert.That(MqttDeploymentRequest.IsAdmitted(rejected, request, reply)).IsFalse();
        }
        await Assert.That(MqttDeploymentRequest.IsAdmitted(message with { ResponseTopic = request }, request, request)).IsFalse();
    }

    private static DeploymentRequest DecodeMqtt(string operation, string arguments, int maxChunkBytes = 1) =>
        MqttDeploymentRequest.Decode(Encoding.UTF8.GetBytes(
            $$$"""{"profile":"xreg-deploy/1","operation":"{{{operation}}}","arguments":{{{arguments}}} }"""), new(), maxChunkBytes);

    [Test]
    public async Task BeginDistinguishesMetadataOnlyFromZeroByteDocument()
    {
        var metadata = (DeploymentRequest.Begin)Decode("begin",
            $$"""{"target":"{{Target}}","mode":"create","descriptor":null}""");
        var empty = (DeploymentRequest.Begin)Decode("begin",
            $$$"""{"target":"{{{Target}}}","mode":"replace","descriptor":{"size":"0","digest":"{{{Digest}}}","contenttype":"text/plain; charset=utf-8"}}""");
        await Assert.That(metadata.Target.ToXid()).IsEqualTo(Target);
        await Assert.That(metadata.Descriptor is null).IsTrue();
        await Assert.That(empty.Mode).IsEqualTo(DeploymentMode.Replace);
        await Assert.That(empty.Descriptor!.Size).IsEqualTo(0UL);
        await Assert.That(empty.Descriptor.Digest).IsEqualTo(Digest);
        await Assert.That(empty.Descriptor.ContentType).IsEqualTo("text/plain; charset=utf-8");
    }

    [Test]
    [Arguments("""{"target":"/groups/g/resources/r/versions/v1","mode":"create"}""")]
    [Arguments("""{"target":"/groups/g/resources/r/versions/v1$details","mode":"create","descriptor":null}""")]
    [Arguments("""{"target":"/groups/g/resources/r","mode":"create","descriptor":null}""")]
    [Arguments("""{"target":"/groups/g/resources/r/versions/v1","mode":"Create","descriptor":null}""")]
    [Arguments("""{"target":"/groups/g/resources/r/versions/v1","mode":"create","descriptor":null,"registry":"https://other.example"}""")]
    public async Task BeginRejectsTargetRedirectionAndDoesNotInferMissingWireValues(string body)
    {
        var error = await Assert.That(() => Decode("begin", body)).Throws<RegistryException>();
        await Assert.That(error!.Diagnostic.Code).IsEqualTo("invalid_request");
    }

    [Test]
    [Arguments("\"00\"", Digest, "null", "/descriptor/size")]
    [Arguments("0", Digest, "null", "/descriptor/size")]
    [Arguments("\"0\"", "sha256:E3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855", "null", "/descriptor/digest")]
    [Arguments("\"0\"", Digest, "\"text/*\"", "/descriptor/contenttype")]
    [Arguments("\"0\"", Digest, "\"text/plain; charset\"", "/descriptor/contenttype")]
    [Arguments("\"0\"", Digest, "\"text/plain; charset=utf-8; CHARSET=utf-16\"", "/descriptor/contenttype")]
    public async Task BeginRejectsNoncanonicalDescriptors(string size, string digest, string mediaType, string path)
    {
        var body = $$$"""
            {"target":"{{{Target}}}","mode":"create","descriptor":{"size":{{{size}}},"digest":"{{{digest}}}","contenttype":{{{mediaType}}} } }
            """;
        var error = await Assert.That(() => Decode("begin", body)).Throws<RegistryException>();
        await Assert.That(error!.Diagnostic.Path).IsEqualTo(path);
        var mqttError = await Assert.That(() => DecodeMqtt("begin", body)).Throws<RegistryException>();
        await Assert.That(mqttError!.Diagnostic.Path).IsEqualTo(path);
    }

    [Test]
    public async Task InspectTargetDistinguishesOmittedFieldsFromAnInvalidRepeatedField()
    {
        var result = (DeploymentRequest.InspectTarget)Decode("inspectTarget", $$"""{"target":"{{Target}}"}""");
        await Assert.That(result.Fields.Count).IsEqualTo(0);
        var empty = (DeploymentRequest.InspectTarget)Decode("inspectTarget", $$"""{"target":"{{Target}}","fields":[]}""");
        await Assert.That(empty.Fields).IsEmpty();
        foreach (var invalid in new[] { "\"\"", "42", "null" })
        {
            var failure = await Assert.That(() => Decode("inspectTarget", $$"""{"target":"{{Target}}","fields":[{{invalid}}]}"""))
                .Throws<RegistryException>();
            await Assert.That(failure!.Diagnostic.Path).IsEqualTo("/fields/0");
        }
        var error = await Assert.That(() => Decode("inspectTarget",
                $$"""{"target":"{{Target}}","fields":["name","name"]}"""))
            .Throws<RegistryException>();
        await Assert.That(error!.Diagnostic.Path).IsEqualTo("/fields/1");
    }

    [Test]
    [Arguments("0", true)]
    [Arguments("18446744073709551615", true)]
    [Arguments("18446744073709551616", false)]
    [Arguments("00", false)]
    [Arguments("+1", false)]
    [Arguments("1e1", false)]
    [Arguments("0/commit", false)]
    public async Task AppendAcceptsOnlyCanonicalUInt64OffsetsAndRetainsRawBytes(string offset, bool valid)
    {
        byte[] raw = [0x00, 0xff, 0x0d, 0x0a];
        if (valid)
        {
            var request = DeploymentRequest.DecodeHttpsAppend("A_b-2", offset, raw, 4);
            raw[0] = 1;
            await Assert.That(request.Data.Span.SequenceEqual(new byte[] { 0x00, 0xff, 0x0d, 0x0a })).IsTrue();
            await Assert.That(request.Offset).IsEqualTo(offset == "0" ? 0UL : ulong.MaxValue);
        }
        else
        {
            var error = await Assert.That(() => DeploymentRequest.DecodeHttpsAppend("A_b-2", offset, raw, 4))
                .Throws<RegistryException>();
            await Assert.That(error!.Diagnostic.Path).IsEqualTo("/offset");
        }
    }

    [Test]
    [Arguments("s", """{"token":"abc","metadata":{"temperature":1,"temperature":2}}""")]
    [Arguments("s", """{"token":"abc","metadata":{},"stage":"elsewhere"}""")]
    [Arguments("s", """{"token":"abc","metadata":null}""")]
    [Arguments("s", """{"token":"a.b","metadata":{}}""")]
    [Arguments("s%2Fcommit", """{"token":"abc","metadata":{}}""")]
    public async Task CommitRejectsMalformedTransportWithoutInterpretingModelMetadata(string stage, string body)
    {
        var error = await Assert.That(() => Decode("commit", body, stage)).Throws<RegistryException>();
        await Assert.That(error!.Diagnostic.Code).IsEqualTo("invalid_request");
    }

    [Test]
    [Arguments(128, 512, null)]
    [Arguments(129, 512, "/stage")]
    [Arguments(128, 513, "/token")]
    [Arguments(0, 1, "/stage")]
    [Arguments(1, 0, "/token")]
    public async Task CommitPreservesOpaqueCaseAtIndependentStageAndTokenBounds(int stageLength, int tokenLength, string? error)
    {
        var stage = new string('A', stageLength);
        var token = new string('b', tokenLength);
        DeploymentRequest.Commit Read() => (DeploymentRequest.Commit)Decode("commit",
            $$$"""{"token":"{{{token}}}","metadata":{}}""", stage);
        if (error is not null)
        {
            var failure = await Assert.That(Read).Throws<RegistryException>();
            await Assert.That(failure!.Diagnostic.Path).IsEqualTo(error);
            return;
        }
        var result = Read();
        await Assert.That(result.Stage).IsEqualTo(stage);
        await Assert.That(result.Token).IsEqualTo(token);
    }

    [Test]
    public async Task CommitPreservesMetadataRatherThanTreatingItAsTransportFields()
    {
        var request = (DeploymentRequest.Commit)Decode("commit",
            """{"token":"opaque_A-29","metadata":{"stage":"authored","value":null}}""", "Stage1");
        await Assert.That(request.Stage).IsEqualTo("Stage1");
        await Assert.That(request.Token).IsEqualTo("opaque_A-29");
        await Assert.That(request.Metadata.GetProperty("stage").GetString()).IsEqualTo("authored");
        await Assert.That(request.Metadata.GetProperty("value").ValueKind).IsEqualTo(System.Text.Json.JsonValueKind.Null);
        var error = await Assert.That(() => DeploymentRequest.DecodeHttpsAppend("Stage1", "0", [1, 2], 1))
            .Throws<RegistryException>();
        await Assert.That(error!.Diagnostic.Code).IsEqualTo("limit_exceeded");
    }

    [Test]
    [Arguments(null, 5, "limit_exceeded", 5)]
    [Arguments(9L, 5, "limit_exceeded", 0)]
    [Arguments(3L, 2, "invalid_request", 2)]
    [Arguments(1L, 2, "invalid_request", 2)]
    public async Task HttpsAppendChecksObservedLengthAndStopsAtOverflow(long? declared, int size, string code, int read)
    {
        using var body = new MemoryStream(new byte[size]);
        var error = await Assert.That(async () => await HttpsDeploymentRequestReader.ReadAsync("POST",
                "/stages/upload-2/chunks", "?offset=0", "application/octet-stream", null, declared, body, new(), 4))
            .Throws<RegistryException>();
        await Assert.That(error!.Diagnostic.Code).IsEqualTo(code);
        await Assert.That(body.Position).IsEqualTo((long)read);
    }

    [Test]
    [Arguments("application/octet-stream", "gzip", "?offset=0", 0)]
    [Arguments("application/json", null, "?offset=0", 0)]
    [Arguments("application/octet-stream", null, "?offset=0&offset=1", 0)]
    [Arguments("application/octet-stream", null, "?offset=0%26offset%3D1", 0)]
    [Arguments("application/octet-stream", null, "?offset=%2530", 0)]
    [Arguments("application/octet-stream", null, "?offset=%30%30", 0)]
    [Arguments("application/octet-stream", null, "?Offset=1", 0)]
    [Arguments("application/octet-stream", null, "?offset=%3", 0)]
    [Arguments("application/octet-stream", null, "?offset=+0", 0)]
    public async Task HttpsAppendRejectsNonRawTransport(string media, string? encoding, string query, int read)
    {
        using var body = new MemoryStream([0xff, 0x00]);
        var error = await Assert.That(async () => await HttpsDeploymentRequestReader.ReadAsync("POST",
                "/stages/upload-2/chunks", query, media, encoding, null, body, new(), 4))
            .Throws<RegistryException>();
        await Assert.That(error!.Diagnostic.Code).IsEqualTo("invalid_request");
        await Assert.That(body.Position).IsEqualTo((long)read);
    }

    [Test]
    [Arguments("?offset=12")]
    [Arguments("?%6Fffset=1%32")]
    public async Task HttpsAppendAcceptsAnUntransformedChunkWithoutDeclaredLength(string query)
    {
        using var body = new MemoryStream([0xff, 0x00]);
        var result = (DeploymentRequest.Append)await HttpsDeploymentRequestReader.ReadAsync("POST",
            "/stages/upload-2/chunks", query, "application/octet-stream", "Identity", null, body, new(), 2);
        await Assert.That(result.Stage).IsEqualTo("upload-2");
        await Assert.That(result.Offset).IsEqualTo(12UL);
        await Assert.That(result.Data.Span.SequenceEqual(new byte[] { 0xff, 0x00 })).IsTrue();
    }

    private static DeploymentRequest Decode(string operation, string body, string? stage = null) =>
        DeploymentRequest.DecodeHttpsControl(operation, Encoding.UTF8.GetBytes(body), new(), stage);
}
