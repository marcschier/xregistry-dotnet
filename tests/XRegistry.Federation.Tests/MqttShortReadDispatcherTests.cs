// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Core;

namespace XRegistry.Federation.Tests;

public class MqttShortReadDispatcherTests
{
    private static readonly MqttPublishProperties s_publish = new("registry/request", 1, false, "client/reply",
        Convert.FromHexString("00112233445546778899AABBCCDDEEFF"), 10, "application/json", 1,
        [new("mrpc-version", "mrpc/1.0")]);

    [Test]
    [Arguments("retained", 0)]
    [Arguments("oversized", 1)]
    [Arguments("denied", 1)]
    public async Task UnadmittedDeliveryDoesNotReadOrReply(string scenario, int expectedPolicyCalls)
    {
        var publish = scenario == "retained" ? s_publish with { Retain = true } : s_publish;
        var calls = 0;
        var result = await MqttShortReadDispatcher.DispatchAsync(publish, s_publish.Topic, "not JSON"u8.ToArray(),
            new() { MaxBytes = scenario == "oversized" ? 1 : 1024 }, new(), (_, _) =>
            {
                calls++;
                return ValueTask.FromResult(false);
            }, (_, _) => throw new InvalidOperationException("A rejected request cannot read."), default);

        await Assert.That(result).IsNull();
        await Assert.That(calls).IsEqualTo(expectedPolicyCalls);
    }

    [Test]
    [Arguments(1)]
    [Arguments(256)]
    public async Task ExcessiveRequestNestingIsReportedAsALimitBeforeOperationDispatch(int depth)
    {
        var payload = System.Text.Encoding.UTF8.GetBytes("{\"operation\":\"entity\",\"target\":\"/gs/g\",\"nested\":" +
            new string('[', depth) + "0" + new string(']', depth) + "}");
        var result = await MqttShortReadDispatcher.DispatchAsync(s_publish, s_publish.Topic, payload,
            new() { MaxDepth = depth }, new(), static (_, _) => ValueTask.FromResult(true),
            static (_, _) => throw new InvalidOperationException("An over-depth request cannot read."), default);

        await Assert.That(result!.RootElement.GetProperty("error").GetProperty("code").GetString()).IsEqualTo("limit_exceeded");
    }

    [Test]
    [Arguments(2, "limit_exceeded")]
    [Arguments(3, "unsupported_operation")]
    [Arguments(4, "unsupported_operation")]
    public async Task OperationScanCountsOnlyJsonValuesAgainstTheNodeBudget(int limit, string expected)
    {
        var result = await MqttShortReadDispatcher.DispatchAsync(s_publish, s_publish.Topic,
            """{"target":"/","oper\u0061tion":"read"}"""u8.ToArray(), new() { MaxNodes = limit }, new(),
            static (_, _) => ValueTask.FromResult(true),
            static (_, _) => throw new InvalidOperationException("No short read should run."), default);
        await Assert.That(result!.RootElement.GetProperty("error").GetProperty("code").GetString()).IsEqualTo(expected);
    }

    [Test]
    [Arguments("""{"operation":"read","target":"invalid","body":null}""", "bad_request")]
    [Arguments("""{"operation":"read","target":"invalid"}""", "malformed_xid")]
    [Arguments("""{"operation":"read","target":"/"}""", "unsupported_operation")]
    public async Task ShortReadHostValidatesNativeBindingShapeBeforeReportingUnsupported(string json, string expected)
    {
        var result = await MqttShortReadDispatcher.DispatchAsync(s_publish, s_publish.Topic,
            System.Text.Encoding.UTF8.GetBytes(json), new(), new(), static (_, _) => ValueTask.FromResult(true),
            static (_, _) => throw new InvalidOperationException("The short-read host must not execute a native operation."),
            CancellationToken.None);
        await Assert.That(result!.RootElement.GetProperty("error").GetProperty("code").GetString()).IsEqualTo(expected);
    }

    [Test]
    public async Task OversizedResultBecomesABoundedErrorAfterAuthorizedDispatch()
    {
        var result = await MqttShortReadDispatcher.DispatchAsync(s_publish, s_publish.Topic,
            """{"operation":"entity","target":"/gs/g"}"""u8.ToArray(), new(), new() { MaxBytes = 64 },
            (topic, _) => ValueTask.FromResult(topic == "client/reply"), (request, _) =>
            {
                if (request.Target.EscapedPath != "/gs/g")
                {
                    throw new InvalidOperationException("The handler received the wrong target.");
                }
                return ValueTask.FromResult<(RegistryJson, RegistryResourceDefinition?)>((RegistryJson.Parse("""
                    {"value":{"name":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"},
                     "origin":{"source":"local","selectedxid":"/gs/g","revision":null}}
                    """), null));
            }, default);

        await Assert.That(result!.RootElement.GetProperty("error").GetProperty("code").GetString())
            .IsEqualTo("limit_exceeded");
    }
}
