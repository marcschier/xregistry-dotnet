// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text;
using Opc.Ua;
using TUnit.Assertions;
using TUnit.Core;
using XRegistry.Bindings.OpcUa;
using XRegistry.Federation;

namespace XRegistry.OpcUa.Tests;

public class OpcUaFederationTargetTests
{
    [Test]
    public async Task PortableExternalIdentityDecodesOnlyUriFieldsOnceBeforeExactComparison()
    {
        var identity = OpcUaExternalNodeId.ParsePortable(
            "svu=urn%3APlant%3BA;nsu=urn:Line%3Bpart%252F;s=pump;ns=2;%3B", "urn:source");
        await Assert.That(identity.ServerApplicationUri).IsEqualTo("urn:Plant;A");
        await Assert.That(identity.NamespaceUri).IsEqualTo("urn:Line;part%2F");
        var table = new NamespaceTable([Namespaces.OpcUa, "urn:Line;part/", "urn:Line;part%2F"]);
        var local = identity.MapToLocalNodeId("urn:Plant;A", table);
        await Assert.That(local).IsEqualTo(new NodeId("pump;ns=2;%3B", 2));
        await Check.Error(() => identity.MapToLocalNodeId("urn:plant;A", table), FederationErrorCode.PolicyDenied);
        await Check.Error(() => identity.MapToLocalNodeId("urn:Plant;A",
            new NamespaceTable([Namespaces.OpcUa, "urn:Line;part%2f"])), FederationErrorCode.NotFound);
    }

    [Test]
    public async Task PortableExternalIdentityRetainsIdentifierKindsAndSourceContext()
    {
        const string application = "urn:plant:reader";
        var table = new NamespaceTable([Namespaces.OpcUa, "urn:line"]);
        var numeric = OpcUaExternalNodeId.ParsePortable("i=85", application);
        await Assert.That(numeric.MapToLocalNodeId(application, table)).IsEqualTo(new NodeId(85u));
        var guid = OpcUaExternalNodeId.ParsePortable("svu=urn:plant:reader;nsu=urn:line;g=72962b91-fa75-4ae6-8d28-b404dc7daf63");
        await Assert.That(guid.MapToLocalNodeId(application, table))
            .IsEqualTo(new NodeId(Guid.Parse("72962b91-fa75-4ae6-8d28-b404dc7daf63"), 1));
        var bytes = OpcUaExternalNodeId.ParsePortable("nsu=urn:line;b=AP8=", application);
        await Assert.That(bytes.MapToLocalNodeId(application, table))
            .IsEqualTo(new NodeId(ByteString.From(new byte[] { 0, 255 }), 1));
    }

    [Test]
    [Arguments("nsu=urn:line;s=pump")]
    [Arguments("svr=1;nsu=urn:line;s=pump")]
    [Arguments("svu=urn:plant;ns=1;s=pump")]
    [Arguments("svu=urn:plant;svu=urn:other;i=85")]
    [Arguments("svu=;i=85")]
    [Arguments("svu=relative;i=85")]
    [Arguments("svu=urn:plant%ZZ;i=85")]
    [Arguments("svu=urn:plant;nsu=urn:line%ZZ;i=85")]
    [Arguments("svu=urn:plant;i=0")]
    public async Task PortableExternalIdentityRejectsMissingContextAndStoredIndexes(string input)
    {
        await Check.Error(() => OpcUaExternalNodeId.ParsePortable(input), FederationErrorCode.InvalidPackage);
    }

    [Test]
    public async Task PortableRegistryRootMapsItsNamespaceUriToTheConnectedServer()
    {
        var target = Target("""{"registryroot":"nsu=urn%3Axregistry;s=Registry"}""");
        var namespaceUris = new NamespaceTable([
            "http://opcfoundation.org/UA/",
            "urn:xregistry",
        ]);

        var root = target.ResolveRegistryRoot(namespaceUris);

        await Assert.That(root.NamespaceIndex).IsEqualTo((ushort)1);
        await Assert.That(root.TryGetValue(out string? identifier)).IsTrue();
        await Assert.That(identifier).IsEqualTo("Registry");
        await Assert.That(target.RegistryRoot).IsEqualTo("nsu=urn%3Axregistry;s=Registry");
        await Assert.That(target.Endpoint).IsEqualTo("opc.tcp://registry.example.test:4840");
    }

    [Test]
    public async Task StandardNamespaceMayUseTheBarePortableIdentifier()
    {
        var target = Target("""{"registryroot":"i=85"}""");
        var root = target.ResolveRegistryRoot(new NamespaceTable(["http://opcfoundation.org/UA/"]));

        await Assert.That(root.NamespaceIndex).IsEqualTo((ushort)0);
        await Assert.That(root.TryGetValue(out uint identifier)).IsTrue();
        await Assert.That(identifier).IsEqualTo(85u);
    }

    [Test]
    [Arguments("i=85")]
    [Arguments("s=Registry")]
    [Arguments("g=72962B91-FA75-4AE6-8D28-B404DC7DAF63")]
    [Arguments("b=AQID")]
    [Arguments("nsu=urn%3Axregistry;s=Registry")]
    [Arguments("s=Registry;ns=2;name=value")]
    [Arguments("nsu=urn:example:registry%3Bscope;s=Registry;name=value")]
    [Arguments("b=AQ==")]
    [Arguments("b=AQI=")]
    public async Task PortableNodeIdFormsPassSharedSyntaxAndUaParsing(string registryRoot)
    {
        var target = Target($$"""{"registryroot":"{{registryRoot}}"}""");

        await Assert.That(target.RegistryRoot).IsEqualTo(registryRoot);
    }

    [Test]
    [Arguments("s=")]
    [Arguments("b=")]
    [Arguments("g=00000000-0000-0000-0000-000000000000")]
    [Arguments("g={72962B91-FA75-4AE6-8D28-B404DC7DAF63}")]
    [Arguments("nsu=http://opcfoundation.org/UA/;i=85")]
    [Arguments("nsu=urn:example:bad%ZZ;s=Registry")]
    public async Task NonPortableOrNullRootsAreRejectedBeforeUaResolution(string root)
    {
        await Check.Error(() => Target($$"""{"registryroot":"{{root}}"}"""), FederationErrorCode.InvalidPackage);
    }

    [Test]
    public async Task PortableStringRootRetainsIdentifierDelimitersAndDecodedNamespace()
    {
        var target = Target("""{"registryroot":"nsu=urn:example:registry%3Bscope;s=Registry;ns=2;name=value"}""");
        var root = target.ResolveRegistryRoot(new NamespaceTable([
            "http://opcfoundation.org/UA/", "urn:example:registry;scope"
        ]));
        await Assert.That(root.NamespaceIndex).IsEqualTo((ushort)1);
        await Assert.That(root.TryGetValue(out string? identifier)).IsTrue();
        await Assert.That(identifier).IsEqualTo("Registry;ns=2;name=value");
    }

    [Test]
    public async Task MissingNamespaceIsNotSubstitutedWithNamespaceZero()
    {
        var target = Target("""{"registryroot":"nsu=urn%3Amissing;s=Registry"}""");

        await Check.Error(() => target.ResolveRegistryRoot(
            new NamespaceTable(["http://opcfoundation.org/UA/"])), FederationErrorCode.NotFound);
    }

    [Test]
    public async Task PortableRegistryRootRemapsEachSessionAndRequiresExactNamespaceIdentity()
    {
        var target = Target("""{"registryroot":"nsu=urn:Example:registry;s=SelectedRegistry"}""");
        var firstNamespaces = new NamespaceTable([
            "http://opcfoundation.org/UA/", "urn:Example:registry"
        ]);
        var secondNamespaces = new NamespaceTable([
            "http://opcfoundation.org/UA/", "urn:other:application",
            "urn:other:model", "urn:Example:registry"
        ]);
        var differentCase = new NamespaceTable([
            "http://opcfoundation.org/UA/", "urn:example:registry"
        ]);

        var first = target.ResolveRegistryRoot(firstNamespaces);
        var second = target.ResolveRegistryRoot(secondNamespaces);

        await Assert.That(first).IsEqualTo(new NodeId("SelectedRegistry", 1));
        await Assert.That(second).IsEqualTo(new NodeId("SelectedRegistry", 3));
        await Check.Error(() => target.ResolveRegistryRoot(differentCase), FederationErrorCode.NotFound);
        await Assert.That(firstNamespaces.Count).IsEqualTo(2);
        await Assert.That(secondNamespaces.Count).IsEqualTo(4);
        await Assert.That(differentCase.Count).IsEqualTo(2);
        await Assert.That(target.RegistryRoot).IsEqualTo("nsu=urn:Example:registry;s=SelectedRegistry");
    }

    [Test]
    public async Task PortableRegistryRootPreservesSingleLetterNamespaceScheme()
    {
        var target = Target("""{"registryroot":"nsu=a%3ARegistry;s=Selected"}""");
        var root = target.ResolveRegistryRoot(new NamespaceTable(["http://opcfoundation.org/UA/", "a:Registry"]));
        await Assert.That(root).IsEqualTo(new NodeId("Selected", 1));
        await Assert.That(target.RegistryRoot).IsEqualTo("nsu=a%3ARegistry;s=Selected");
    }

    [Test]
    [Arguments("""{"registryroot":"ns=2;s=Registry"}""")]
    [Arguments("""{"registryroot":"nsu=urn%3Abad%25zz;s=Registry"}""")]
    [Arguments("""{"registryroot":"nsu=urn%3Axregistry;ns=2;s=Registry"}""")]
    [Arguments("""{"registryroot":"svr=1;nsu=urn%3Axregistry;s=Registry"}""")]
    [Arguments("""{"registryroot":"svu=urn%3Aserver;nsu=urn%3Axregistry;s=Registry"}""")]
    [Arguments("""{"registryroot":"i=0"}""")]
    public async Task RegistryRootMustUseNonNullPortableNodeIdForm(string parameters)
    {
        await Check.Error(() => Target(parameters), FederationErrorCode.InvalidPackage);
    }

    [Test]
    public async Task OpcUaParametersAreClosedAndRequireRegistryRoot()
    {
        await Check.Error(() => Target("""{"applicationuri":"urn:example:server"}"""),
            FederationErrorCode.InvalidPackage);
        await Check.Error(() => Target(
            """{"registryroot":"i=85","future":"value"}"""), FederationErrorCode.UnsupportedOperation);
        await Check.Error(() => Target(
            """{"registryroot":"i=85","transportprofileuri":"not a URI"}"""),
            FederationErrorCode.InvalidPackage);
    }

    [Test]
    [Arguments("applicationuri", "\"\"")]
    [Arguments("applicationuri", "\"relative/application\"")]
    [Arguments("applicationuri", "\" urn:example:server \"")]
    [Arguments("applicationuri", "\"https://example.test/%zz\"")]
    [Arguments("applicationuri", "null")]
    [Arguments("applicationuri", "42")]
    [Arguments("transportprofileuri", "\"\"")]
    [Arguments("transportprofileuri", "\"relative/transport\"")]
    [Arguments("transportprofileuri", "\"urn:example:bad profile\"")]
    [Arguments("transportprofileuri", "\"https://@example.test/profile\"")]
    [Arguments("transportprofileuri", "null")]
    [Arguments("transportprofileuri", "true")]
    public async Task PresentOptionalIdentitiesRequireNonemptyAbsoluteUriStrings(string name, string value)
    {
        await Check.Error(() => Target($$"""{"registryroot":"i=85","{{name}}":{{value}}}"""),
            FederationErrorCode.InvalidPackage);
    }

    [Test]
    public async Task OptionalIdentitiesPreserveSingleLetterSchemesAndAuthoredSpelling()
    {
        var target = Target("""{"registryroot":"i=85","applicationuri":"a:Registry","transportprofileuri":"urn:example:Transport"}""");
        await Assert.That(target.ApplicationUri).IsEqualTo("a:Registry");
        await Assert.That(target.TransportProfileUri).IsEqualTo("urn:example:Transport");
    }

    [Test]
    public async Task NativeEndpointMustNotEmbedCredentialsOrHttpQueryState()
    {
        await Check.Error(() => Description("******registry.example.test:4840")
            .Select(new(["opcua"])), FederationErrorCode.InvalidPackage);
        await Check.Error(() => Description("opc.tcp://registry.example.test:4840?x=1")
            .Select(new(["opcua"])), FederationErrorCode.InvalidPackage);
        await Check.Error(() => Description("opc.tcp://registry.example.test:4840?")
            .Select(new(["opcua"])), FederationErrorCode.InvalidPackage);
        await Check.Error(() => Description("opc.tcp://registry.example.test:4840#")
            .Select(new(["opcua"])), FederationErrorCode.InvalidPackage);
    }

    [Test]
    public async Task SelectEndpointRequiresExactAdvertisedOptionalIdentities()
    {
        var target = Target(
            """{"registryroot":"i=85","applicationuri":"urn:example:registry","transportprofileuri":"urn:example:transport"}""");
        var candidate = Endpoint(
            "opc.tcp://registry.example.test:4840",
            "urn:example:registry",
            "urn:example:transport");

        var selected = target.SelectEndpoint([candidate], _ => true,
            profile => profile == "urn:example:transport");

        await Assert.That(ReferenceEquals(selected, candidate)).IsTrue();
        await Assert.That(selected.EndpointUrl).IsEqualTo("opc.tcp://registry.example.test:4840");
        await Assert.That(selected.Server.ApplicationUri).IsEqualTo("urn:example:registry");
        await Assert.That(selected.TransportProfileUri).IsEqualTo("urn:example:transport");
    }

    [Test]
    public async Task SelectEndpointRejectsApplicationUriMismatch()
    {
        var target = Target(
            """{"registryroot":"i=85","applicationuri":"urn:example:registry","transportprofileuri":"urn:example:transport"}""");
        var candidate = Endpoint(
            "opc.tcp://registry.example.test:4840",
            "urn:other:registry",
            "urn:example:transport");

        await Check.Error(() => target.SelectEndpoint([candidate],
            _ => throw new InvalidOperationException("Mismatched identities must not reach policy."), _ => true),
            FederationErrorCode.IntegrityError);
    }

    [Test]
    public async Task SelectEndpointRejectsTransportProfileUriMismatch()
    {
        var target = Target(
            """{"registryroot":"i=85","applicationuri":"urn:example:registry","transportprofileuri":"urn:example:transport"}""");
        var candidate = Endpoint(
            "opc.tcp://registry.example.test:4840",
            "urn:example:registry",
            "urn:other:transport");

        var wrongApplication = Endpoint("opc.tcp://registry.example.test:4840", "urn:other", "urn:example:transport");
        await Check.Error(() => target.SelectEndpoint([wrongApplication, candidate],
            _ => throw new InvalidOperationException("Mismatched transports must not reach policy."), _ => true),
            FederationErrorCode.UnsupportedOperation);
    }

    [Test]
    public async Task SelectEndpointRejectsCandidatesOutsideCallerPolicy()
    {
        var target = Target("""{"registryroot":"i=85"}""");
        var candidate = Endpoint("opc.tcp://registry.example.test:4840");
        var policyWasApplied = false;

        await Check.Error(() => target.SelectEndpoint([candidate], endpoint =>
        {
            policyWasApplied = true;
            return false;
        }, _ => true), FederationErrorCode.PolicyDenied);

        await Assert.That(policyWasApplied).IsTrue();
    }

    [Test]
    public async Task SelectEndpointReportsNoCandidates()
    {
        var target = Target("""{"registryroot":"i=85"}""");

        await Check.Error(() => target.SelectEndpoint([], _ => true, _ => true), FederationErrorCode.NotFound);
    }

    [Test]
    public async Task SelectEndpointReportsAmbiguousPermittedCandidates()
    {
        var target = Target("""{"registryroot":"i=85"}""");
        var first = Endpoint("opc.tcp://registry.example.test:4840");
        var second = Endpoint("opc.tcp://registry.example.test:4840");

        await Check.Error(() => target.SelectEndpoint([first, second], _ => true, _ => true),
            FederationErrorCode.Ambiguous);
    }

    [Test]
    public async Task SelectEndpointRequiresTheAdvertisedEndpointUrl()
    {
        var target = Target("""{"registryroot":"i=85"}""");
        var otherEndpoint = Endpoint("opc.tcp://other.example.test:4840");

        await Check.Error(() => target.SelectEndpoint([otherEndpoint], _ => true, _ => true),
            FederationErrorCode.NotFound);
    }

    [Test]
    public async Task SelectEndpointRejectsUnsupportedRequestedTransportBeforeEnumeratingCandidates()
    {
        var target = Target("""{"registryroot":"i=85","transportprofileuri":"urn:example:unsupported"}""");
        var profileChecks = new List<string>();
        var candidates = Enumerable.Repeat(0, 1).Select<int, EndpointDescription>(
            _ => throw new InvalidOperationException("Endpoint enumeration must not run."));

        await Check.Error(() => target.SelectEndpoint(candidates,
            _ => throw new InvalidOperationException("Endpoint policy must not run."),
            profile =>
            {
                profileChecks.Add(profile);
                return false;
            }), FederationErrorCode.UnsupportedOperation);

        await Assert.That(profileChecks).IsEquivalentTo(["urn:example:unsupported"], StringComparer.Ordinal);
    }

    [Test]
    public async Task SelectEndpointDoesNotDropUnsupportedRequestedTransportForASupportedCandidate()
    {
        var target = Target("""{"registryroot":"i=85","transportprofileuri":"urn:example:unsupported"}""");
        var candidate = Endpoint("opc.tcp://registry.example.test:4840",
            transportProfileUri: "urn:example:supported");

        await Check.Error(() => target.SelectEndpoint([candidate],
            _ => throw new InvalidOperationException("Endpoint policy must not run."),
            profile => profile == "urn:example:supported"), FederationErrorCode.UnsupportedOperation);
    }

    [Test]
    public async Task SelectEndpointExcludesUnsupportedProfilesBeforePolicyAndAmbiguityChecks()
    {
        var target = Target("""{"registryroot":"i=85"}""");
        var unsupported = Endpoint("opc.tcp://registry.example.test:4840",
            transportProfileUri: "urn:example:unsupported");
        var supported = Endpoint("opc.tcp://registry.example.test:4840",
            transportProfileUri: "urn:example:custom");
        var policyInputs = new List<EndpointDescription>();

        var selected = target.SelectEndpoint([unsupported, supported], endpoint =>
        {
            policyInputs.Add(endpoint);
            return true;
        }, profile => profile == "urn:example:custom");

        await Assert.That(ReferenceEquals(selected, supported)).IsTrue();
        await Assert.That(policyInputs.Count).IsEqualTo(1);
        await Assert.That(ReferenceEquals(policyInputs[0], supported)).IsTrue();
    }

    [Test]
    [Arguments(null)]
    [Arguments("")]
    [Arguments("urn:example:unsupported")]
    public async Task SelectEndpointReportsUnsupportedMatchingProfilesSeparatelyFromPolicy(string? profile)
    {
        var target = Target("""{"registryroot":"i=85"}""");
        var candidate = Endpoint("opc.tcp://registry.example.test:4840", transportProfileUri: profile);

        await Check.Error(() => target.SelectEndpoint([candidate],
            _ => throw new InvalidOperationException("Endpoint policy must not run."),
            value => value == "urn:example:supported"), FederationErrorCode.UnsupportedOperation);
    }

    [Test]
    public async Task SelectEndpointDoesNotUseASupportedTransportFromAnUnmatchedIdentity()
    {
        var target = Target("""{"registryroot":"i=85","applicationuri":"urn:example:registry"}""");
        var unsupported = Endpoint("opc.tcp://registry.example.test:4840",
            transportProfileUri: "urn:example:unsupported");
        var unrelated = Endpoint("opc.tcp://registry.example.test:4840",
            applicationUri: "urn:other:registry", transportProfileUri: "urn:example:supported");
        var checkedProfiles = new List<string>();

        await Check.Error(() => target.SelectEndpoint([unsupported, unrelated],
            _ => throw new InvalidOperationException("Endpoint policy must not run."),
            profile =>
            {
                checkedProfiles.Add(profile);
                return profile == "urn:example:supported";
            }), FederationErrorCode.UnsupportedOperation);

        await Assert.That(checkedProfiles).IsEquivalentTo(["urn:example:unsupported"], StringComparer.Ordinal);
    }

    [Test]
    public async Task SelectEndpointRejectsNullTransportSupportPolicy()
    {
        var target = Target("""{"registryroot":"i=85"}""");

        var error = await Assert.ThrowsAsync<ArgumentNullException>(() =>
            Task.FromResult(target.SelectEndpoint([], _ => true, null!)));

        await Assert.That(error!.ParamName).IsEqualTo("isSupportedTransportProfile");
    }

    internal static OpcUaFederationTarget Target(string parameters) =>
        OpcUaFederationTarget.FromAdvertisement(Selected(parameters));

    private static CatalogAdvertisement Selected(string parameters) =>
        Description("opc.tcp://registry.example.test:4840", parameters).Select(new(["opcua"]));

    private static CatalogDescription Description(
        string endpoint,
        string parameters = """{"registryroot":"i=85"}""") =>
        CatalogDescription.Parse(Encoding.UTF8.GetBytes($$"""
            {"federationprofiles":[{"binding":"opcua","endpoint":"{{endpoint}}","parameters":{{parameters}}}]}
            """));

    private static EndpointDescription Endpoint(
        string endpointUrl,
        string applicationUri = "urn:example:registry",
        string? transportProfileUri = "urn:example:transport") =>
        new()
        {
            EndpointUrl = endpointUrl,
            Server = new ApplicationDescription { ApplicationUri = applicationUri },
            TransportProfileUri = transportProfileUri,
        };
}

internal static class Check
{
    internal static async Task<FederationException> Error(Action action, FederationErrorCode code)
    {
        var exception = await Assert.That(action).Throws<FederationException>()
            ?? throw new InvalidOperationException("Expected a federation failure.");
        await Assert.That(exception.Code).IsEqualTo(code);
        return exception;
    }
}
