// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Security.Cryptography;
using System.Text;
using XRegistry.Models;
using XRegistry.Server;

namespace XRegistry.Federation;

internal sealed record MqttDeploymentTopics(string BrokerIdentity, string Request, string Reply)
{
    private const string Collection = "$deploy-mqtt-topics";

    internal static string BrokerEndpointIdentity(Uri broker)
    {
        ArgumentNullException.ThrowIfNull(broker);
        if (!CatalogBindingSyntax.IsMqttTlsEndpoint(broker))
        {
            throw new ArgumentException("Expected a credential-free MQTT TLS broker endpoint.", nameof(broker));
        }
        return new UriBuilder("mqtts", broker.IdnHost, broker.Port < 0 ? 8883 : broker.Port).Uri.GetLeftPart(UriPartial.Authority);
    }

    internal void Validate()
    {
        ValidateBroker(BrokerIdentity);
        if (Request == Reply || !CatalogBindingSyntax.IsMqttTopicName(Request) || !CatalogBindingSyntax.IsMqttTopicName(Reply))
        {
            throw new ArgumentException("MQTT deployment needs distinct configured request and reply topic names.");
        }
    }

    internal RegistryMutation[] Reserve(IRegistrySnapshot snapshot, DeploymentStageOwner owner)
    {
        Validate();
        var requestKey = Key(BrokerIdentity, Request);
        var replyKey = Key(BrokerIdentity, Reply);
        if (snapshot.Find(requestKey) is not null || snapshot.Find(replyKey) is not null)
        {
            throw new RegistryException(new("conflict", "/topics", "A deployment topic cannot be assigned to another grant generation."));
        }
        var metadata = RegistryJson.Create(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("broker", BrokerIdentity);
            writer.WriteString("request", Request);
            writer.WriteString("reply", Reply);
            writer.WriteString("registry", owner.Registry);
            writer.WriteString("binding", owner.Binding);
            writer.WriteString("principal", owner.Principal);
            writer.WriteString("grant", owner.GrantId);
            writer.WriteString("generation", owner.GrantGeneration);
            writer.WriteEndObject();
        });
        return [RegistryMutation.PutWithoutDocument(requestKey, metadata), RegistryMutation.PutWithoutDocument(replyKey, metadata)];
    }

    internal static (MqttDeploymentTopics Topics, DeploymentStageOwner Owner)? FindActive(
        IRegistrySnapshot snapshot, string brokerIdentity, string requestTopic)
    {
        ValidateBroker(brokerIdentity);
        if (!CatalogBindingSyntax.IsMqttTopicName(requestTopic) ||
            snapshot.Find(Key(brokerIdentity, requestTopic)) is not { } reservation)
        {
            return null;
        }

        var metadata = reservation.Metadata.RootElement;
        string Text(string field) => metadata.GetProperty(field).GetString() ??
            throw new InvalidDataException("A persisted MQTT deployment topic reservation is incomplete.");
        if (Text("broker") != brokerIdentity || Text("request") != requestTopic)
        {
            return null;
        }
        var reply = Text("reply");
        if (reply == requestTopic || !CatalogBindingSyntax.IsMqttTopicName(reply) ||
            snapshot.Find(Key(brokerIdentity, reply)) is not { } reverse ||
            reverse.Metadata.RootElement.GetRawText() != metadata.GetRawText())
        {
            throw new InvalidDataException("The persisted MQTT deployment topic pair is inconsistent.");
        }

        var owner = new DeploymentStageOwner(Text("registry"), Text("binding"), Text("principal"), Text("grant"), Text("generation"));
        if (DeploymentGrants.ReadGrant(snapshot, owner.GrantId) is not { } grant || grant.Owner != owner ||
            snapshot.Find(ServerJson.Key(grant.Scope.Group)) is null)
        {
            return null;
        }
        return (new(brokerIdentity, requestTopic, reply), owner);
    }

    private static void ValidateBroker(string brokerIdentity)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(brokerIdentity);
        if (brokerIdentity.Length > 256 || brokerIdentity.Any(static ch => ch is < '!' or > '~'))
        {
            throw new ArgumentException("The broker identity must be a bounded, stable ASCII identifier.", nameof(brokerIdentity));
        }
    }

    private static string Key(string broker, string topic) =>
        Collection + "/" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(broker + "\0" + topic)));
}
