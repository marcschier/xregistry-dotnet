// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Opc.Ua;
using TUnit.Assertions;
using TUnit.Core;
using XRegistry.Bindings.OpcUa;
using XRegistry.Federation;

namespace XRegistry.OpcUa.Tests;

public sealed class OpcUaDeploymentMethodCodecTests
{
    [Test]
    public async Task NativeSenderJournalRecoversOnlyTheSameRegistryAndGrantWithoutResendingCommit()
    {
        var directory = Directory.CreateTempSubdirectory("xregistry-ua-sender-journal-");
        try
        {
            const string grant = "grant-generation";
            var source = RegistryPath.Parse("/gs/g/rs/r/versions/source");
            var target = RegistryPath.Parse("/gs/g/rs/r/versions/target");
            var identity = OpcUaDeploymentSender.DestinationIdentity("opc.tcp://server.test", "urn:server:test", "nsu=urn:registry;s=A");
            var other = OpcUaDeploymentSender.DestinationIdentity("opc.tcp://server.test", "urn:server:test", "nsu=urn:registry;s=B");
            var journal = new HttpsDeploymentJournal(directory.FullName);
            var stage = new HttpsDeploymentReply.Stage("stage", target, DeploymentMode.Create, null, 0, 4,
                DateTimeOffset.UtcNow.AddMinutes(1));
            var mapping = HttpsDeploymentMapping.FromCapturedVersion("mapping", source, target,
                new Dictionary<string, JsonElement>(), null, null, _ => ValueTask.FromResult(true),
                continuityVerified: true, independentlyNew: true);
            var requests = new List<DeploymentRequest>();
            var committed = false;
            using (var first = Open())
            {
                var result = (await first.RunAsync([mapping])).Items.Single();
                await Assert.That(result.Status).IsEqualTo(HttpsDeploymentSyncStatus.Unresolved);
            }
            await Assert.That((await journal.FindAttemptsAsync(other, grant, target, 4, CancellationToken.None)).Count).IsEqualTo(0);
            var attempt = (await journal.FindAttemptsAsync(identity, grant, target, 4, CancellationToken.None)).Single();
            await Assert.That(attempt.Stage).IsEqualTo(stage.Id);
            requests.Clear();
            using var reopened = Open();
            var recovered = (await reopened.RunAsync([mapping])).Items.Single();
            await Assert.That(recovered.Status).IsEqualTo(HttpsDeploymentSyncStatus.Converged);
            await Assert.That(recovered.Write).IsNull();
            await Assert.That(requests[1] is DeploymentRequest.Abort abort && abort.Stage == stage.Id &&
                abort.Target.ToXid() == target.ToXid()).IsTrue();
            await Assert.That(requests[2] is DeploymentRequest.InspectTarget inspection &&
                inspection.Target.ToXid() == target.ToXid()).IsTrue();
            await Assert.That(requests.OfType<DeploymentRequest.Commit>().Count()).IsEqualTo(0);
            await Assert.That(await journal.HasRecoveryInspectionAsync(attempt, CancellationToken.None)).IsTrue();

            HttpsDeploymentSender Open() => new(() => new(identity, Call, new(), 4, TimeSpan.FromSeconds(10)),
                directory.FullName, grant, static (_, left, right) => left.GetRawText() == right.GetRawText());

            async ValueTask<HttpsDeploymentReply> Call(DeploymentRequest request, RegistryJsonLimits limits, int chunkBytes,
                HttpsDeploymentReply.Stage? attempted, Func<CancellationToken, ValueTask>? beforeCommit, CancellationToken token)
            {
                requests.Add(request);
                _ = OpcUaDeploymentMethodCodec.Encode(request, limits, chunkBytes);
                switch (request)
                {
                    case DeploymentRequest.Limits:
                        return new HttpsDeploymentReply.Limits(16, 4, 4096, 16, 1, 60, 10);
                    case DeploymentRequest.InspectTarget:
                        return new HttpsDeploymentReply.Inspection(target, committed ? "version_present" : "version_absent",
                            committed ? null : DeploymentMode.Create, [], [], committed ? new Dictionary<string, JsonElement>() : null,
                            null, false, committed ? null : "token", committed ? null : stage.Expires, committed ? null : "marker");
                    case DeploymentRequest.Begin:
                        return stage;
                    case DeploymentRequest.Abort:
                        return new HttpsDeploymentReply.Aborted(false);
                    case DeploymentRequest.Commit:
                        await beforeCommit!(token);
                        var recorded = (await journal.FindAttemptsAsync(identity, grant, target, 4, token)).Single();
                        await Assert.That(recorded.Stage).IsEqualTo(stage.Id);
                        committed = true;
                        throw new NativeDeploymentCommitUnknownException(attempted!, new IOException("Fixture lost the Call response."));
                    default:
                        throw new InvalidOperationException("Unexpected attempt in the journal recovery fixture.");
                }
            }
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Test]
    public async Task AppendUsesARealUaByteStringAndUnsignedOffset()
    {
        var (method, arguments) = OpcUaDeploymentMethodCodec.Encode(
            new DeploymentRequest.Append("stage", ulong.MaxValue, new byte[] { 0xff, 0x00 }), new(), 2);
        await Assert.That(method).IsEqualTo("Append");
        await Assert.That(arguments[0].TryGetValue(out string? stage)).IsTrue();
        await Assert.That(stage).IsEqualTo("stage");
        await Assert.That(arguments[1].TryGetValue(out ulong offset)).IsTrue();
        await Assert.That(offset).IsEqualTo(ulong.MaxValue);
        await Assert.That(arguments[2].TryGetValue(out ByteString chunk)).IsTrue();
        await Assert.That(Convert.ToHexString(chunk.ToArray())).IsEqualTo("FF00");
    }

    [Test]
    public async Task InspectTargetUsesAOneDimensionalUaStringArrayEvenWhenEmpty()
    {
        var target = RegistryPath.Parse("/gs/g/rs/r/versions/v1");
        var (method, arguments) = OpcUaDeploymentMethodCodec.Encode(new DeploymentRequest.InspectTarget(target, []), new(), 1);
        await Assert.That(method).IsEqualTo("InspectTarget");
        await Assert.That(arguments[0].TryGetValue(out string? xid)).IsTrue();
        await Assert.That(xid).IsEqualTo(target.ToXid());
        await Assert.That(arguments[1].TypeInfo.BuiltInType).IsEqualTo(BuiltInType.String);
        await Assert.That(arguments[1].TypeInfo.ValueRank).IsEqualTo(ValueRanks.OneDimension);
        await Assert.That(arguments[1].IsEmptyArray).IsTrue();
    }

    [Test]
    public async Task CallRejectionAndWrongVariantKindsNeverSupplyAnOperationResult()
    {
        var request = new DeploymentRequest.Append("stage", 0, new byte[] { 1 });
        const string result = """{"error":{"code":"offset_mismatch","nextOffset":"2"}}""";
        Variant[] output = [new Variant(StatusCodes.BadInvalidState), new Variant(result)];
        var decoded = (HttpsDeploymentReply.Error)OpcUaDeploymentMethodCodec.Decode(request, StatusCodes.Good, output, new());
        await Assert.That(decoded.Code).IsEqualTo("offset_mismatch");
        await Assert.That(decoded.NextOffset).IsEqualTo(2UL);

        var denied = await Assert.That(() =>
            OpcUaDeploymentMethodCodec.Decode(request, StatusCodes.BadUserAccessDenied, output, new())).Throws<FederationException>();
        await Assert.That(denied!.Code).IsEqualTo(FederationErrorCode.Unavailable);
        foreach (var malformed in new Variant[][]
        {
            [new Variant((uint)StatusCodes.BadInvalidState), new Variant(result)],
            [new Variant(StatusCodes.BadInvalidState)],
            [new Variant(StatusCodes.BadInvalidState), new Variant(result), new Variant(result)]
        })
        {
            var error = await Assert.That(() => OpcUaDeploymentMethodCodec.Decode(request, StatusCodes.Good, malformed, new()))
                .Throws<FederationException>();
            await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        }
    }
}
