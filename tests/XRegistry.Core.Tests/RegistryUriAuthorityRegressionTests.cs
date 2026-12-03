// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using System.Text.Json.Nodes;
using TUnit.Assertions;
using TUnit.Core;

namespace XRegistry.Core.Tests;

public class RegistryUriAuthorityRegressionTests
{
    private const string ScalarError =
        "The attribute has the wrong scalar type or is outside its allowed enumeration.";
    private const string ModelScalarError = "The value does not satisfy the declared scalar type.";
    private const string AnnotationError = "The annotation must be a valid URI reference.";
    private const string IconError = "The annotation must be a valid URI reference and cannot be empty.";

    // These are authored URI-reference expectations, not results from System.Uri.
    private static readonly (string Name, string Value, bool HasScheme)[] s_validReferences =
    [
        ("V1 compressed IPv6", "https://[2001:db8::1]/a", true),
        ("V1 IPv6 network path", "//[::1]/a", false),
        ("V1 unspecified IPv6", "//[::]/a", false),
        ("V1 full IPv6 with retained casing", "https://[2001:0DB8:0000:0000:0000:0000:0000:0001]/a", true),
        ("V1 IPv6 compression replaces one hextet", "//[1:2:3:4:5:6:7::]/a", false),
        ("V2 embedded IPv4", "https://[::ffff:192.0.2.128]/a", true),
        ("V2 embedded IPv4 minimum", "//[::ffff:0.0.0.0]/a", false),
        ("V2 embedded IPv4 maximum", "//[::ffff:255.255.255.255]/a", false),
        ("V3 IPvFuture", "https://[v1.a:~]/a", true),
        ("V3 uppercase IPvFuture marker", "https://[VAf.a]/a", true),
        ("V3 uppercase IPvFuture with punctuation", "https://[Vf.authority:~]/oauth", true),
        ("V3 IPvFuture sub-delimiters", "//[vA.abc-._~!$&'()*+,;=:]/a", false),
        ("V4 encoded components", "https://u%73er@exa%6dple.test/p%2Fq?x=a%20b#f%2Fg", true),
        ("V4 userinfo with encoded at-sign", "https://user:part%40name@exa%6dple.test:443/a", true),
        ("V4 empty userinfo", "https://@example.test/a", true),
        ("V4 empty username with userinfo", "https://:test@example.test/a", true),
        ("V4 encoded reg-name colon", "//host%3A80/a", false),
        ("V4 dotted numeric reg-name", "custom://999.999.999.999/a", true),
        ("V4 leading-zero numeric reg-name", "//192.168.001.001/a", false),
        ("V4 empty relative authority", "//", false),
        ("V4 empty absolute authority", "custom://", true),
        ("V4 generic HTTP scheme with empty authority", "http://", true),
        ("V5 empty reg-name port", "https://example.test:/a", true),
        ("V5 empty IPv6 port", "//[::1]:/a", false),
        ("V5 long numeric port", "https://[::1]:999999999999999999999999999999/a", true),
        ("V5 thousand-digit numeric port", "https://[::1]:" + new string('9', 1024) + "/a", true),
        ("V5 zero port", "http://example.test:0/a", true),
        ("V5 65535 port", "http://example.test:65535/a", true),
        ("V5 65536 port", "http://example.test:65536/a", true),
        ("V6 empty reference", "", false),
        ("V6 empty query", "?", false),
        ("V6 empty fragment", "#", false),
        ("V6 query and fragment", "?q=/a?b#f?x/y", false),
        ("V6 single relative segment", "a", false),
        ("V6 colon after relative segment", "./a:b", false),
        ("V6 scheme without authority", "a:b", true),
        ("V7 network authority and query boundary", "//[::1]?p=a:b/next?x#f/?", false),
        ("V7 path query and fragment boundaries", "https://example.test/p:a?next=//bad:port#frag/?x", true)
    ];

    private static readonly (string Name, string Value)[] s_invalidReferences =
    [
        ("I1 IPv6 nonnumeric port", "//[::1]:port/a"),
        ("I1 reg-name nonnumeric port", "//example.test:port/a"),
        ("I1 multiple port delimiters", "//example.test:80:90/a"),
        ("I1 mixed numeric port", "//example.test:80x/a"),
        ("I1 signed port", "//example.test:+80/a"),
        ("I2 missing closing bracket", "//[::1"),
        ("I2 extra closing bracket", "//[::1]]/a"),
        ("I2 bracket suffix", "//[::1]suffix/a"),
        ("I2 empty brackets", "//[]/a"),
        ("I3 triple IPv6 colon", "//[2001:db8:::1]/a"),
        ("I3 repeated IPv6 compression", "//[1::2::3]/a"),
        ("I3 too few uncompressed hextets", "//[1:2:3:4:5:6:7]/a"),
        ("I3 too many uncompressed hextets", "//[1:2:3:4:5:6:7:8:9]/a"),
        ("I3 compression replaces no hextets", "//[1:2:3:4:5:6:7:8::]/a"),
        ("I3 embedded IPv4 octet over 255", "//[::ffff:192.0.2.256]/a"),
        ("I3 embedded IPv4 leading zero", "//[::ffff:192.0.2.01]/a"),
        ("I3 embedded IPv4 too few octets", "//[::ffff:192.0.2]/a"),
        ("I3 embedded IPv4 too many octets", "//[::ffff:192.0.2.1.5]/a"),
        ("I3 embedded IPv4 empty octet", "//[::ffff:192.0.2.]/a"),
        ("I3 embedded IPv4 nonnumeric octet", "//[::ffff:192.0.2.a]/a"),
        ("I3 embedded IPv4 long octet", "//[::ffff:1234.0.2.1]/a"),
        ("I3 embedded IPv4 before another hextet", "//[::ffff:192.0.2.1:0]/a"),
        ("I3 bracketed IPv4 without IPv6", "//[192.0.2.1]/a"),
        ("I4 IPvFuture missing version", "//[v.name]/a"),
        ("I4 IPvFuture nonhex version", "//[vG.name]/a"),
        ("I4 IPvFuture empty tail", "//[v1.]/a"),
        ("I4 IPvFuture encoded tail", "//[v1.%41]/a"),
        ("I5 encoded IPv6 zone", "//[fe80::1%25eth0]/a"),
        ("I5 raw IPv6 zone", "//[fe80::1%eth0]/a"),
        ("I5 numeric IPv6 zone", "https://[fe80::1%253]/auth"),
        ("I6 bad reg-name escape", "//exa%GGmple.test/a"),
        ("I6 incomplete fragment escape", "/a#part%2"),
        ("I6 extra fragment delimiter", "/a#one#two"),
        ("I6 bad userinfo escape", "https://u%2Ger@example.test/a"),
        ("I6 bad path escape", "https://example.test/p%2G"),
        ("I6 bad query escape", "https://example.test/a?x=%2G"),
        ("I6 bad fragment escape", "https://example.test/a#f%2G"),
        ("I6 extra userinfo delimiter", "//u@@example.test/a"),
        ("I6 invalid scheme initial character", "1abc:a"),
        ("I6 empty scheme", ":a")
    ];

    [Test]
    [Arguments("uri")]
    [Arguments("url")]
    public async Task ScalarUriAndUrlTypesPreserveGenericReferences(string type)
    {
        var definitions = ScalarDefinitions(type);
        foreach (var (name, value, _) in s_validReferences)
        {
            var context = Context(type, name, value);
            var result = RegistryMetadataValidator.Validate(Metadata(value), definitions);

            await Assert.That(result.Metadata.GetPresence("value")).IsEqualTo(JsonPresence.Value).Because(context);
            await Assert.That(result.Metadata.RootElement.GetProperty("value").GetString()).IsEqualTo(value).Because(context);
            await Assert.That(result.Obligations.Count).IsEqualTo(0).Because(context);
        }
    }

    [Test]
    [Arguments("uri")]
    [Arguments("url")]
    public async Task ScalarUriAndUrlTypesRejectMalformedReferences(string type)
    {
        var definitions = ScalarDefinitions(type);
        foreach (var (name, value) in s_invalidReferences)
        {
            var context = Context(type, name, value);
            var input = Metadata(value);
            var diagnostic = Capture(() => RegistryMetadataValidator.Validate(input, definitions), context);

            await AssertScalarDiagnostic(diagnostic, context);
        }
    }

    [Test]
    [Arguments("uriabsolute", true)]
    [Arguments("urlabsolute", true)]
    [Arguments("urirelative", false)]
    [Arguments("urlrelative", false)]
    public async Task AbsoluteAndRelativeTypesClassifyReferencesByScheme(string type, bool requiresScheme)
    {
        var definitions = ScalarDefinitions(type);
        foreach (var (name, value, hasScheme) in s_validReferences)
        {
            var context = Context(type, name, value);
            var input = Metadata(value);
            if (hasScheme == requiresScheme)
            {
                var result = RegistryMetadataValidator.Validate(input, definitions);
                await Assert.That(result.Metadata.GetPresence("value")).IsEqualTo(JsonPresence.Value).Because(context);
                await Assert.That(result.Metadata.RootElement.GetProperty("value").GetString()).IsEqualTo(value).Because(context);
                await Assert.That(result.Obligations.Count).IsEqualTo(0).Because(context);
            }
            else
            {
                var diagnostic = Capture(() => RegistryMetadataValidator.Validate(input, definitions), context);
                await AssertScalarDiagnostic(diagnostic, context);
            }
        }

        foreach (var (name, value) in s_invalidReferences)
        {
            var context = Context(type, name, value);
            var input = Metadata(value);
            var diagnostic = Capture(() => RegistryMetadataValidator.Validate(input, definitions), context);
            await AssertScalarDiagnostic(diagnostic, context);
        }
    }

    [Test]
    public async Task RootDocumentationPreservesGenericReferencesWithoutResolution()
    {
        foreach (var (name, value, _) in s_validReferences)
        {
            var context = Context("documentation", name, value);
            var resolver = new CountingResolver();
            var model = RegistryModel.Compile(Documentation(value), new() { Resolver = resolver });

            await Assert.That(model.Annotations.Documentation).IsEqualTo(value).Because(context);
            await Assert.That(model.EffectiveModel.RootElement.GetProperty("documentation").GetString())
                .IsEqualTo(value).Because(context);
            await Assert.That(resolver.Calls).IsEqualTo(0).Because(context);
        }
    }

    [Test]
    public async Task RootDocumentationRejectsMalformedReferencesWithoutResolution()
    {
        foreach (var (name, value) in s_invalidReferences)
        {
            var context = Context("documentation", name, value);
            var resolver = new CountingResolver();
            var source = Documentation(value);
            var diagnostic = Capture(
                () => RegistryModel.Compile(source, new() { Resolver = resolver }), context);

            await AssertModelDiagnostic(diagnostic, "/documentation", AnnotationError, context);
            await Assert.That(resolver.Calls).IsEqualTo(0).Because(context);
        }
    }

    [Test]
    public async Task GroupIconAnnotationsPreserveReferencesAndEnforceNonempty()
    {
        var accepted = new[]
        {
            "https://[Vf.authority:~]/oauth",
            "//[::1]/a",
            "https://[::ffff:192.0.2.128]/a",
            "?",
            "#"
        };
        foreach (var value in accepted)
        {
            var context = Context("group icon", "accepted", value);
            var resolver = new CountingResolver();
            var model = RegistryModel.Compile(GroupIcon(value), new() { Resolver = resolver });

            await Assert.That(model.Groups["gs"].Annotations.Icon).IsEqualTo(value).Because(context);
            await Assert.That(model.EffectiveModel.RootElement.GetProperty("groups")
                .GetProperty("gs").GetProperty("icon").GetString()).IsEqualTo(value).Because(context);
            await Assert.That(resolver.Calls).IsEqualTo(0).Because(context);
        }

        var rejected = new[] { "", "//[::1]:port/a", "https://[fe80::1%253]/auth" };
        foreach (var value in rejected)
        {
            var context = Context("group icon", "rejected", value);
            var resolver = new CountingResolver();
            var source = GroupIcon(value);
            var diagnostic = Capture(
                () => RegistryModel.Compile(source, new() { Resolver = resolver }), context);

            await AssertModelDiagnostic(diagnostic, "/groups/gs/icon", IconError, context);
            await Assert.That(resolver.Calls).IsEqualTo(0).Because(context);
        }
    }

    [Test]
    [Arguments("uri")]
    [Arguments("url")]
    public async Task UriDefaultsAndEnumsPreserveAuthoredReferences(string type)
    {
        foreach (var (name, value, _) in s_validReferences)
        {
            var context = Context(type, name, value);
            var defaultModel = RegistryModel.Compile(TypedModel(type, value, isDefault: true));
            var defaultDefinition = defaultModel.Attributes["value"];
            var defaultMetadata = RegistryMetadataValidator.Validate(
                RegistryJson.Parse("{}"), OnlyValue(defaultDefinition));

            await Assert.That(defaultDefinition.TypeName).IsEqualTo(type).Because(context);
            await Assert.That(defaultDefinition.Required).IsTrue().Because(context);
            await Assert.That(defaultDefinition.DefaultValue.ValueKind).IsEqualTo(JsonValueKind.String).Because(context);
            await Assert.That(defaultDefinition.DefaultValue.GetString()).IsEqualTo(value).Because(context);
            await Assert.That(defaultModel.EffectiveModel.RootElement.GetProperty("attributes")
                .GetProperty("value").GetProperty("default").GetString()).IsEqualTo(value).Because(context);
            await Assert.That(defaultMetadata.Metadata.RootElement.GetProperty("value").GetString())
                .IsEqualTo(value).Because(context);
            await Assert.That(defaultMetadata.Obligations.Count).IsEqualTo(0).Because(context);

            var enumModel = RegistryModel.Compile(TypedModel(type, value, isDefault: false));
            var enumDefinition = enumModel.Attributes["value"];
            var enumMetadata = RegistryMetadataValidator.Validate(Metadata(value), OnlyValue(enumDefinition));
            var effectiveEnum = enumModel.EffectiveModel.RootElement.GetProperty("attributes")
                .GetProperty("value").GetProperty("enum");

            await Assert.That(enumDefinition.TypeName).IsEqualTo(type).Because(context);
            await Assert.That(enumDefinition.Strict).IsTrue().Because(context);
            await Assert.That(enumDefinition.EnumValues.Count).IsEqualTo(1).Because(context);
            await Assert.That(enumDefinition.EnumValues[0].GetString()).IsEqualTo(value).Because(context);
            await Assert.That(effectiveEnum.GetArrayLength()).IsEqualTo(1).Because(context);
            await Assert.That(effectiveEnum[0].GetString()).IsEqualTo(value).Because(context);
            await Assert.That(enumMetadata.Metadata.RootElement.GetProperty("value").GetString())
                .IsEqualTo(value).Because(context);
            await Assert.That(enumMetadata.Obligations.Count).IsEqualTo(0).Because(context);
        }

        const string authored = "https://u%73er@exa%6dple.test/p%2Fq?x=a%20b#f%2Fg";
        const string decoded = "https://user@example.test/p%2Fq?x=a%20b#f%2Fg";
        var accepted = RegistryMetadataValidator.Validate(Metadata(decoded), ScalarDefinitions(type));
        var encodedEnum = RegistryModel.Compile(TypedModel(type, authored, isDefault: false));
        var definitions = OnlyValue(encodedEnum.Attributes["value"]);
        var diagnostic = Capture(() => RegistryMetadataValidator.Validate(Metadata(decoded), definitions),
            Context(type, "distinct encoded enum value", decoded));

        await Assert.That(accepted.Metadata.RootElement.GetProperty("value").GetString()).IsEqualTo(decoded);
        await AssertScalarDiagnostic(diagnostic, Context(type, "distinct encoded enum value", decoded));
    }

    [Test]
    [Arguments("uri")]
    [Arguments("url")]
    public async Task UriDefaultsAndEnumsRejectMalformedReferences(string type)
    {
        foreach (var (name, value) in s_invalidReferences)
        {
            var context = Context(type, name, value);
            var defaultSource = TypedModel(type, value, isDefault: true);
            var defaultDiagnostic = Capture(() => RegistryModel.Compile(defaultSource), context + " default");
            await AssertModelDiagnostic(
                defaultDiagnostic, "/attributes/value/default", ModelScalarError, context + " default");

            var enumSource = TypedModel(type, value, isDefault: false);
            var enumDiagnostic = Capture(() => RegistryModel.Compile(enumSource), context + " enum");
            await AssertModelDiagnostic(
                enumDiagnostic, "/attributes/value/enum/0", ModelScalarError, context + " enum");
        }
    }

    private static IReadOnlyDictionary<string, RegistryAttributeDefinition> ScalarDefinitions(string type)
    {
        var source = new JsonObject
        {
            ["attributes"] = new JsonObject
            {
                ["body"] = new JsonObject
                {
                    ["type"] = "object",
                    ["attributes"] = new JsonObject { ["value"] = type }
                }
            }
        };
        return RegistryModel.Compile(Parse(source)).Attributes["body"].Attributes;
    }

    private static Dictionary<string, RegistryAttributeDefinition> OnlyValue(
        RegistryAttributeDefinition definition) =>
        new Dictionary<string, RegistryAttributeDefinition> { ["value"] = definition };

    private static RegistryJson Metadata(string value) => Parse(new JsonObject { ["value"] = value });

    private static RegistryJson Documentation(string value) => Parse(new JsonObject { ["documentation"] = value });

    private static RegistryJson GroupIcon(string value) => Parse(new JsonObject
    {
        ["groups"] = new JsonObject
        {
            ["gs"] = new JsonObject
            {
                ["singular"] = "g",
                ["icon"] = value,
                ["resources"] = new JsonObject
                {
                    ["rs"] = new JsonObject { ["singular"] = "r", ["hasdocument"] = false }
                }
            }
        }
    });

    private static RegistryJson TypedModel(string type, string value, bool isDefault)
    {
        var definition = new JsonObject { ["type"] = type };
        if (isDefault)
        {
            definition["required"] = true;
            definition["default"] = value;
        }
        else
        {
            definition["enum"] = new JsonArray(value);
        }

        return Parse(new JsonObject { ["attributes"] = new JsonObject { ["value"] = definition } });
    }

    private static RegistryJson Parse(JsonObject source) => RegistryJson.Parse(source.ToJsonString());

    private static string Context(string scope, string name, string value) => $"{scope}: {name} [{value}]";

    private static RegistryDiagnostic Capture(Action action, string context)
    {
        try
        {
            action();
        }
        catch (RegistryException exception)
        {
            return exception.Diagnostic;
        }

        throw new InvalidOperationException($"Expected a registry diagnostic for {context}.");
    }

    private static async Task AssertScalarDiagnostic(RegistryDiagnostic diagnostic, string context)
    {
        await Assert.That(diagnostic.Code).IsEqualTo("invalid_attribute").Because(context);
        await Assert.That(diagnostic.Path).IsEqualTo("/value").Because(context);
        await Assert.That(diagnostic.Message).IsEqualTo(ScalarError).Because(context);
    }

    private static async Task AssertModelDiagnostic(
        RegistryDiagnostic diagnostic, string path, string message, string context)
    {
        await Assert.That(diagnostic.Code).IsEqualTo("model_error").Because(context);
        await Assert.That(diagnostic.Path).IsEqualTo(path).Because(context);
        await Assert.That(diagnostic.Message).IsEqualTo(message).Because(context);
    }

    private sealed class CountingResolver : IRegistryModelResolver
    {
        internal int Calls { get; private set; }

        public RegistryJson Resolve(Uri documentUri)
        {
            Calls++;
            throw new InvalidOperationException("Model annotations must not resolve URI references.");
        }
    }
}
