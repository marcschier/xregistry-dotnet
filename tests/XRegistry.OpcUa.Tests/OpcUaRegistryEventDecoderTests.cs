// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using Opc.Ua;
using TUnit.Assertions;
using TUnit.Core;
using XRegistry.Bindings.OpcUa;
using XRegistry.Federation;

namespace XRegistry.OpcUa.Tests;

public class OpcUaRegistryEventDecoderTests
{
    private static readonly NodeId s_resourceUpdated = new(5101u, 2);
    private static readonly NodeId s_groupCreated = new(5102u, 2);
    private static readonly NodeId s_resourceDeleted = new(5103u, 2);
    private static readonly NodeId s_modelUpdated = new(5104u, 2);
    private static readonly NodeId s_groupDeprecated = new(5105u, 2);
    private static readonly NodeId s_resourceDeprecated = new(5106u, 2);
    private static readonly NodeId s_groupUndeprecated = new(5107u, 2);
    private static readonly NodeId s_resourceUndeprecated = new(5108u, 2);
    private static readonly NodeId s_unknown = new(5199u, 2);
    private static readonly string[] s_changed = ["description", "name"];
    private static readonly string[] s_singleChanged = ["name"];
    private static readonly string[] s_duplicateChanged = ["name", "name"];

    [Test]
    [Arguments("name,description", true)]
    [Arguments("description,name", true)]
    [Arguments("description,meta.name", false)]
    [Arguments(null, false)]
    public async Task ClientSelectsChangedNamesLocallyWithoutAssumingArrayOrder(string? changed, bool expected)
    {
        var decoder = Decoder((s_resourceUpdated, "io.xregistry.resource.updated"));
        var notification = Notification(s_resourceUpdated, "/teams/g/files/f", eventId: [1],
            epoch: 1u, metaEpoch: 2u, changed: changed?.Split(','));
        await Assert.That(decoder.TryDecode(notification, out var decoded)).IsTrue();
        await Assert.That(decoded!.Changed?.Contains("name", StringComparer.Ordinal) == true).IsEqualTo(expected);
    }

    [Test]
    [Arguments(null)]
    [Arguments("Case-Sensitive:7")]
    public async Task CloudEventUsesBothTransactionFieldsOrNeither(string? transaction)
    {
        var decoder = Decoder((s_resourceUpdated, "io.xregistry.resource.updated"));
        var notification = Notification(s_resourceUpdated, "/teams/g/files/f", [255, 251],
            epoch: 42u, metaEpoch: 9u, changed: s_changed, txId: transaction);
        await Assert.That(decoder.TryDecode(notification, out var decoded)).IsTrue();
        var envelope = decoded!.ToCloudEvent().RootElement;
        var data = envelope.GetProperty("data");
        await Assert.That(envelope.GetProperty("id").GetString()).IsEqualTo("//s=");
        await Assert.That(envelope.GetProperty("source").GetString()).IsEqualTo("https://registry.example.test");
        await Assert.That(data.GetProperty("xid").GetString()).IsEqualTo("/teams/g/files/f");
        await Assert.That(data.GetProperty("epoch").GetUInt32()).IsEqualTo(42u);
        await Assert.That(data.GetProperty("meta.epoch").GetUInt32()).IsEqualTo(9u);
        await Assert.That(data.GetProperty("changed").GetArrayLength()).IsEqualTo(2);
        await Assert.That(envelope.TryGetProperty("xregtxid", out var extension)).IsEqualTo(transaction is not null);
        await Assert.That(data.TryGetProperty("txid", out var payload)).IsEqualTo(transaction is not null);
        if (transaction is not null)
        {
            await Assert.That(extension.GetString()).IsEqualTo(transaction);
            await Assert.That(payload.GetString()).IsEqualTo(transaction);
        }
    }

    [Test]
    public async Task ResourceUpdatedDecodesNativeFieldsAndCloudEventIdentity()
    {
        var decoder = Decoder(
            (s_resourceUpdated, "io.xregistry.resource.updated"));
        var time = new DateTimeOffset(2026, 9, 15, 12, 30, 45, TimeSpan.Zero);
        var notification = Notification(s_resourceUpdated, "/teams/g/files/f", eventId: [1, 2, 3],
            sourceUrl: "https://registry.example.test", sourceName: "files/f",
            epoch: 42u, metaEpoch: 9u, changed: s_changed, txId: "interaction-7",
            time: time);

        var found = decoder.TryDecode(notification, out var decoded);

        await Assert.That(found).IsTrue();
        await Assert.That(decoded).IsNotNull();
        await Assert.That(decoded!.Type).IsEqualTo("io.xregistry.resource.updated");
        await Assert.That(decoded.Id).IsEqualTo("AQID");
        await Assert.That(decoded.EventType).IsEqualTo(s_resourceUpdated);
        await Assert.That(decoded.SourceNode).IsEqualTo(new NodeId(87u, 2));
        await Assert.That(decoded.SourceName).IsEqualTo("files/f");
        await Assert.That(decoded.SourceUrl).IsEqualTo("https://registry.example.test");
        await Assert.That(decoded.Subject).IsEqualTo("/teams/g/files/f");
        await Assert.That(decoded.Time).IsEqualTo(time);
        await Assert.That(decoded.Epoch).IsEqualTo(42u);
        await Assert.That(decoded.MetaEpoch).IsEqualTo(9u);
        await Assert.That(decoded.Changed).IsEquivalentTo(["description", "name"], StringComparer.Ordinal);
        await Assert.That(decoded.TxId).IsEqualTo("interaction-7");
    }

    [Test]
    public async Task GroupCreatedAllowsOnlyItsRequiredEpoch()
    {
        var decoder = Decoder((s_groupCreated, "io.xregistry.group.created"));
        var notification = Notification(s_groupCreated, "/teams/g", eventId: [8], epoch: 0u);

        var found = decoder.TryDecode(notification, out var decoded);

        await Assert.That(found).IsTrue();
        await Assert.That(decoded).IsNotNull();
        await Assert.That(decoded!.Epoch).IsEqualTo(0u);
        await Assert.That(decoded.MetaEpoch).IsNull();
        await Assert.That(decoded.Changed).IsNull();
        await Assert.That(decoded.TxId).IsNull();
    }

    [Test]
    public async Task UnknownEventTypeIsIgnored()
    {
        var decoder = Decoder((s_resourceUpdated, "io.xregistry.resource.updated"));
        var notification = Notification(s_unknown, "/invalid", eventId: []);

        var found = decoder.TryDecode(notification, out var decoded);

        await Assert.That(found).IsFalse();
        await Assert.That(decoded).IsNull();
    }

    [Test]
    public async Task NotificationMustContainEverySelectedField()
    {
        var decoder = Decoder((s_resourceUpdated, "io.xregistry.resource.updated"));
        var notification = new EventFieldList
        {
            EventFields = new ArrayOf<Variant>(new[] { new Variant(s_resourceUpdated) })
        };

        await Check.Error(() => decoder.TryDecode(notification, out _), FederationErrorCode.InvalidPackage);
    }

    [Test]
    public async Task EventTypeFieldMustBeANodeId()
    {
        var decoder = Decoder((s_resourceUpdated, "io.xregistry.resource.updated"));
        var notification = Notification(s_resourceUpdated, "/teams/g/files/f", eventId: [1], typeField: new Variant(5u));

        await Check.Error(() => decoder.TryDecode(notification, out _), FederationErrorCode.InvalidPackage);
    }

    [Test]
    public async Task ResourceUpdatedRequiresUInt32EpochAndMetaEpoch()
    {
        var decoder = Decoder((s_resourceUpdated, "io.xregistry.resource.updated"));
        var missingEpoch = Notification(s_resourceUpdated, "/teams/g/files/f", eventId: [1], metaEpoch: 1u);
        var missingMetaEpoch = Notification(s_resourceUpdated, "/teams/g/files/f", eventId: [1], epoch: 1u);
        var wrongEpochType = Notification(s_resourceUpdated, "/teams/g/files/f", eventId: [1],
            epoch: new Variant(1), metaEpoch: 1u);

        await Check.Error(() => decoder.TryDecode(missingEpoch, out _), FederationErrorCode.InvalidPackage);
        await Check.Error(() => decoder.TryDecode(missingMetaEpoch, out _), FederationErrorCode.InvalidPackage);
        await Check.Error(() => decoder.TryDecode(wrongEpochType, out _), FederationErrorCode.InvalidPackage);
    }

    [Test]
    public async Task ResourceDeletedRejectsEpochMetaEpochAndChanged()
    {
        var decoder = Decoder((s_resourceDeleted, "io.xregistry.resource.deleted"));
        var notification = Notification(s_resourceDeleted, "/teams/g/files/f", eventId: [1]);
        var withEpoch = Notification(s_resourceDeleted, "/teams/g/files/f", eventId: [1], epoch: 2u);
        var withZeroEpoch = Notification(s_resourceDeleted, "/teams/g/files/f", eventId: [1], epoch: 0u);
        var withMetaEpoch = Notification(s_resourceDeleted, "/teams/g/files/f", eventId: [1], metaEpoch: 3u);
        var withChanged = Notification(s_resourceDeleted, "/teams/g/files/f", eventId: [1],
            changed: s_singleChanged);

        await Check.Error(() => decoder.TryDecode(withEpoch, out _), FederationErrorCode.InvalidPackage);
        await Check.Error(() => decoder.TryDecode(withZeroEpoch, out _), FederationErrorCode.InvalidPackage);
        await Check.Error(() => decoder.TryDecode(withMetaEpoch, out _), FederationErrorCode.InvalidPackage);
        await Check.Error(() => decoder.TryDecode(withChanged, out _), FederationErrorCode.InvalidPackage);
    }

    [Test]
    public async Task ChangedMustBeAnUniqueStringArray()
    {
        var decoder = Decoder((s_resourceUpdated, "io.xregistry.resource.updated"));
        var wrongType = Notification(s_resourceUpdated, "/teams/g/files/f", eventId: [1],
            epoch: 1u, metaEpoch: 1u, changed: new Variant("name"));
        var duplicate = Notification(s_resourceUpdated, "/teams/g/files/f", eventId: [1],
            epoch: 1u, metaEpoch: 1u, changed: s_duplicateChanged);

        await Check.Error(() => decoder.TryDecode(wrongType, out _), FederationErrorCode.InvalidPackage);
        await Check.Error(() => decoder.TryDecode(duplicate, out _), FederationErrorCode.InvalidPackage);
    }

    [Test]
    public async Task SubjectMustMatchEventEntityAndSourceUrlMustBeAbsolute()
    {
        var decoder = Decoder((s_resourceUpdated, "io.xregistry.resource.updated"));
        var wrongSubject = Notification(s_resourceUpdated, "/teams/g", eventId: [1], epoch: 1u, metaEpoch: 1u);
        var relativeSource = Notification(s_resourceUpdated, "/teams/g/files/f", eventId: [1],
            sourceUrl: "/registry", epoch: 1u, metaEpoch: 1u);
        var localPathSource = Notification(s_resourceUpdated, "/teams/g/files/f", eventId: [1],
            sourceUrl: @"C:\registry", epoch: 1u, metaEpoch: 1u);

        await Check.Error(() => decoder.TryDecode(wrongSubject, out _), FederationErrorCode.InvalidPackage);
        await Check.Error(() => decoder.TryDecode(relativeSource, out _), FederationErrorCode.InvalidPackage);
        await Check.Error(() => decoder.TryDecode(localPathSource, out _), FederationErrorCode.InvalidPackage);
    }

    [Test]
    public async Task RequiredNativeFieldsRejectWrongTypesAndEmptyEventIds()
    {
        var decoder = Decoder((s_resourceUpdated, "io.xregistry.resource.updated"));
        var valid = Notification(s_resourceUpdated, "/teams/g/files/f", eventId: [1], epoch: 1u, metaEpoch: 1u);
        var emptyEventId = Notification(s_resourceUpdated, "/teams/g/files/f", eventId: []);
        var wrongEventId = WithField(valid, 0, new Variant("id"));
        var wrongSourceNode = WithField(valid, 2, new Variant("node"));
        var wrongSourceName = WithField(valid, 3, new Variant(2u));
        var wrongTime = WithField(valid, 4, new Variant("time"));
        var wrongSourceUrl = WithField(valid, 5, new Variant(2u));
        var wrongSubject = WithField(valid, 6, new Variant(2u));

        await Check.Error(() => decoder.TryDecode(emptyEventId, out _), FederationErrorCode.InvalidPackage);
        await Check.Error(() => decoder.TryDecode(wrongEventId, out _), FederationErrorCode.InvalidPackage);
        await Check.Error(() => decoder.TryDecode(wrongSourceNode, out _), FederationErrorCode.InvalidPackage);
        await Check.Error(() => decoder.TryDecode(wrongSourceName, out _), FederationErrorCode.InvalidPackage);
        await Check.Error(() => decoder.TryDecode(wrongTime, out _), FederationErrorCode.InvalidPackage);
        await Check.Error(() => decoder.TryDecode(wrongSourceUrl, out _), FederationErrorCode.InvalidPackage);
        await Check.Error(() => decoder.TryDecode(wrongSubject, out _), FederationErrorCode.InvalidPackage);
    }

    [Test]
    [Arguments(0, "EventId")]
    [Arguments(1, "EventType")]
    [Arguments(2, "SourceNode")]
    [Arguments(3, "SourceName")]
    [Arguments(4, "Time")]
    [Arguments(5, "SourceUrl")]
    [Arguments(6, "Subject")]
    [Arguments(7, "Epoch")]
    [Arguments(8, "MetaEpoch")]
    [Arguments(9, "Changed")]
    [Arguments(10, "TxId")]
    public async Task EventFieldStatusPreservesItsFieldAndNativeReason(int index, string fieldName)
    {
        var decoder = Decoder((s_resourceUpdated, "io.xregistry.resource.updated"));
        var valid = Notification(s_resourceUpdated, "/teams/g/files/f", eventId: [1], epoch: 1u, metaEpoch: 1u);
        var notification = WithField(valid, index, new Variant(StatusCodes.BadUserAccessDenied));

        var failure = await Assert.ThrowsAsync<FederationException>(() =>
            Task.FromResult(decoder.TryDecode(notification, out _)));

        await Assert.That(failure!.Code).IsEqualTo(index < 2
            ? FederationErrorCode.InvalidPackage : FederationErrorCode.PolicyDenied);
        await Assert.That(failure.Data["OpcUa.EventField"]).IsEqualTo(fieldName);
        await Assert.That(failure.Data["OpcUa.EventFieldIndex"]).IsEqualTo(index);
        await Assert.That(((ServiceResultException)failure.InnerException!).StatusCode)
            .IsEqualTo(StatusCodes.BadUserAccessDenied);
    }

    [Test]
    [Arguments("uncertain")]
    [Arguments("good")]
    public async Task EventFieldStatusDistinguishesUnavailableAndInvalidValues(string severity)
    {
        var decoder = Decoder((s_resourceUpdated, "io.xregistry.resource.updated"));
        var valid = Notification(s_resourceUpdated, "/teams/g/files/f", eventId: [1], epoch: 1u, metaEpoch: 1u);
        var status = severity == "uncertain" ? StatusCodes.Uncertain : StatusCodes.Good;
        var notification = WithField(valid, 9, new Variant(status));

        var failure = await Assert.ThrowsAsync<FederationException>(() =>
            Task.FromResult(decoder.TryDecode(notification, out _)));

        await Assert.That(failure!.Code).IsEqualTo(severity == "uncertain"
            ? FederationErrorCode.Unavailable : FederationErrorCode.InvalidPackage);
        await Assert.That(failure.Data["OpcUa.EventField"]).IsEqualTo("Changed");
        await Assert.That(((ServiceResultException)failure.InnerException!).StatusCode).IsEqualTo(status);
    }

    [Test]
    public async Task UnknownEventTypeIsIgnoredEvenWhenAnotherFieldIsUnavailable()
    {
        var decoder = Decoder((s_resourceUpdated, "io.xregistry.resource.updated"));
        var notification = WithField(Notification(s_unknown, "/invalid", eventId: []),
            3, new Variant(StatusCodes.BadUserAccessDenied));

        var found = decoder.TryDecode(notification, out var decoded);

        await Assert.That(found).IsFalse();
        await Assert.That(decoded).IsNull();
    }

    [Test]
    public async Task ModelUpdatedUsesItsFixedSubjectAndCannotContainChanged()
    {
        var decoder = Decoder((s_modelUpdated, "io.xregistry.model.updated"));
        var valid = Notification(s_modelUpdated, "/model", eventId: [1]);
        var withChanged = Notification(s_modelUpdated, "/model", eventId: [1], changed: s_singleChanged);
        var malformedSubject = Notification(s_modelUpdated, "/model/details", eventId: [1]);
        var malformedPath = Notification(s_modelUpdated, "/teams//files/f", eventId: [1]);

        var found = decoder.TryDecode(valid, out var decoded);

        await Assert.That(found).IsTrue();
        await Assert.That(decoded!.Epoch).IsNull();
        await Check.Error(() => decoder.TryDecode(withChanged, out _), FederationErrorCode.InvalidPackage);
        await Check.Error(() => decoder.TryDecode(malformedSubject, out _), FederationErrorCode.InvalidPackage);
        await Check.Error(() => decoder.TryDecode(malformedPath, out _), FederationErrorCode.InvalidPackage);
    }

    [Test]
    public async Task PresentTxIdMustBeANonemptyString()
    {
        var decoder = Decoder((s_resourceUpdated, "io.xregistry.resource.updated"));
        var notification = Notification(s_resourceUpdated, "/teams/g/files/f", eventId: [1],
            epoch: 1u, metaEpoch: 1u, txId: "");
        var wrongDefaultType = Notification(s_resourceUpdated, "/teams/g/files/f", eventId: [1],
            epoch: 1u, metaEpoch: 1u, txId: new Variant(false));

        await Check.Error(() => decoder.TryDecode(notification, out _), FederationErrorCode.InvalidPackage);
        await Check.Error(() => decoder.TryDecode(wrongDefaultType, out _), FederationErrorCode.InvalidPackage);
    }

    [Test]
    [Arguments("io.xregistry.resource.created.extra")]
    [Arguments("io.xregistry.group.deprecation")]
    [Arguments("io.xregistry.resource.deprecation")]
    [Arguments("io.xregistry.group.undeprecated")]
    [Arguments("io.xregistry.resource.undeprecated")]
    public async Task ConstructorRejectsNonCanonicalEventTypes(string type)
    {
        await Assert.That(() => Decoder((s_resourceUpdated, type)))
            .Throws<ArgumentException>();
    }

    [Test]
    [Arguments("group", "/teams/g", false)]
    [Arguments("group", "/teams/g", true)]
    [Arguments("resource", "/teams/g/files/f", false)]
    [Arguments("resource", "/teams/g/files/f", true)]
    public async Task DeprecatedEventUsesTheStandardizedActionName(string entity, string subject, bool removed)
    {
        var deprecatedNode = entity == "group" ? s_groupDeprecated : s_resourceDeprecated;
        var undeprecatedNode = entity == "group" ? s_groupUndeprecated : s_resourceUndeprecated;
        var nodeId = removed ? undeprecatedNode : deprecatedNode;
        var type = $"io.xregistry.{entity}.deprecated";
        var decoder = Decoder((deprecatedNode, type), (undeprecatedNode, type));
        var notification = Notification(nodeId, subject, eventId: [1]);

        var found = decoder.TryDecode(notification, out var decoded);

        await Assert.That(found).IsTrue();
        await Assert.That(decoded!.Type).IsEqualTo(type);
        await Assert.That(decoded.EventType).IsEqualTo(nodeId);
        await Assert.That(decoded.Epoch).IsNull();
        await Assert.That(decoded.MetaEpoch).IsNull();
        await Assert.That(decoded.Changed).IsNull();
        await Check.Error(() => decoder.TryDecode(
            Notification(nodeId, subject, [1], epoch: 1u), out _), FederationErrorCode.InvalidPackage);
        await Check.Error(() => decoder.TryDecode(
            Notification(nodeId, subject, [1], metaEpoch: 1u), out _), FederationErrorCode.InvalidPackage);
        await Check.Error(() => decoder.TryDecode(
            Notification(nodeId, subject, [1], changed: s_singleChanged), out _), FederationErrorCode.InvalidPackage);
    }

    private static OpcUaRegistryEventDecoder Decoder(params (NodeId NodeId, string Type)[] mappings) =>
        new(mappings.ToDictionary(static mapping => mapping.NodeId, static mapping => mapping.Type));

    internal static EventFieldList Notification(NodeId eventType, string subject, byte[] eventId,
        string sourceUrl = "https://registry.example.test", string sourceName = "entity",
        object? epoch = null, object? metaEpoch = null, object? changed = null,
        object? txId = null, DateTimeOffset? time = null, Variant? typeField = null) =>
        new()
        {
            EventFields = new ArrayOf<Variant>(new Variant[]
            {
                new Variant(new ByteString(eventId)),
                typeField ?? new Variant(eventType),
                new Variant(new NodeId(87u, 2)),
                new Variant(sourceName),
                new Variant(new DateTimeUtc(time ?? DateTimeOffset.UnixEpoch)),
                new Variant(sourceUrl),
                new Variant(subject),
                Field(epoch),
                Field(metaEpoch),
                ChangedField(changed),
                Field(txId),
            })
        };

    private static EventFieldList WithField(EventFieldList notification, int index, Variant value)
    {
        var fields = notification.EventFields.ToArray() ?? [];
        fields[index] = value;
        return new EventFieldList { EventFields = new ArrayOf<Variant>(fields) };
    }

    private static Variant Field(object? value) => value switch
    {
        null => default,
        uint number => new Variant(number),
        int number => new Variant(number),
        string text => new Variant(text),
        Variant variant => variant,
        _ => throw new ArgumentException("Unsupported test field type.", nameof(value))
    };

    private static Variant ChangedField(object? value) => value switch
    {
        null => default,
        string[] array => new Variant(new ArrayOf<string>(array)),
        string text => new Variant(text),
        Variant variant => variant,
        _ => throw new ArgumentException("Unsupported test field type.", nameof(value))
    };
}
