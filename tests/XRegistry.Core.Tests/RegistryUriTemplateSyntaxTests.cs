// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json.Nodes;
using TUnit.Assertions;
using TUnit.Core;

namespace XRegistry.Core.Tests;

public class RegistryUriTemplateSyntaxTests
{
    private static readonly IReadOnlyDictionary<string, RegistryAttributeDefinition> s_definitions =
        RegistryModel.Compile(RegistryJson.Parse("""
            {"attributes":{"body":{"type":"object","attributes":{"value":"uritemplate"}}}}
            """)).Attributes["body"].Attributes;

    [Test]
    [Arguments("text/plain; charset={encoding}")]
    [Arguments("100% \u2713 {first.name} / {%61}")]
    [Arguments("")]
    public async Task StringTemplatesPreserveNonUriTextAndSimpleExpressions(string value)
    {
        var model = RegistryModel.Compile(RegistryJson.Parse("""{"attributes":{"value":"stringtemplate"}}"""));
        var reparsed = RegistryModel.Compile(model.EffectiveModel);
        await Assert.That(reparsed.Attributes["value"].Type).IsEqualTo(RegistryValueType.StringTemplate);
        var result = RegistryMetadataValidator.Validate(Metadata(value),
            new Dictionary<string, RegistryAttributeDefinition> { ["value"] = reparsed.Attributes["value"] });
        await Assert.That(result.Metadata.RootElement.GetProperty("value").GetString()).IsEqualTo(value);
    }

    [Test]
    [Arguments("{+path}")]
    [Arguments("{name,other}")]
    [Arguments("{name:2}")]
    [Arguments("{name*}")]
    [Arguments("{a..b}")]
    [Arguments("{%XX}")]
    [Arguments("{")]
    [Arguments("}")]
    public async Task StringTemplatesRejectNonLevelOneExpressions(string value)
    {
        var model = RegistryModel.Compile(RegistryJson.Parse("""{"attributes":{"value":"stringtemplate"}}"""));
        var diagnostic = TestErrors.Capture(() => RegistryMetadataValidator.Validate(Metadata(value),
            new Dictionary<string, RegistryAttributeDefinition> { ["value"] = model.Attributes["value"] }));
        await Assert.That(diagnostic.Code).IsEqualTo("invalid_attribute");
        await Assert.That(diagnostic.Path).IsEqualTo("/value");
    }

    [Test]
    public async Task TemplateLiteralsClassifyEveryAsciiCharacter()
    {
        const string allowed = "!#$&()*+,-./0123456789:;=?@ABCDEFGHIJKLMNOPQRSTUVWXYZ[]_abcdefghijklmnopqrstuvwxyz~";
        for (var codePoint = 0; codePoint <= 0x7F; codePoint++)
        {
            var value = ((char)codePoint).ToString();
            await AssertTemplateAsync(value, allowed.Contains(value, StringComparison.Ordinal), $"U+{codePoint:X4}");
        }
    }

    [Test]
    [Arguments("\u009F", false)]
    [Arguments("\u00A0", true)]
    [Arguments("\u2000", true)]
    [Arguments("\uD7FF", true)]
    [Arguments("\uE000", true)]
    [Arguments("\uF8FF", true)]
    [Arguments("\uF900", true)]
    [Arguments("\uFDCF", true)]
    [Arguments("\uFDD0", false)]
    [Arguments("\uFDEF", false)]
    [Arguments("\uFDF0", true)]
    [Arguments("\uFFEF", true)]
    [Arguments("\uFFF0", false)]
    [Arguments("\uFFFD", false)]
    [Arguments("\U00010000", true)]
    [Arguments("\U0001FFFD", true)]
    [Arguments("\U0001FFFE", false)]
    [Arguments("\U000DFFFD", true)]
    [Arguments("\U000DFFFE", false)]
    [Arguments("\U000E0000", false)]
    [Arguments("\U000E0FFF", false)]
    [Arguments("\U000E1000", true)]
    [Arguments("\U000EFFFD", true)]
    [Arguments("\U000EFFFE", false)]
    [Arguments("\U000F0000", true)]
    [Arguments("\U000FFFFD", true)]
    [Arguments("\U000FFFFE", false)]
    [Arguments("\U00100000", true)]
    [Arguments("\U0010FFFD", true)]
    [Arguments("\U0010FFFE", false)]
    public async Task TemplateLiteralsClassifyUnicodeRanges(string value, bool accepted) =>
        await AssertTemplateAsync(value, accepted, $"U+{char.ConvertToUtf32(value, 0):X4}");

    [Test]
    [Arguments("")]
    [Arguments("{name}")]
    [Arguments("{+path}")]
    [Arguments("{#fragment}")]
    [Arguments("{.label}")]
    [Arguments("{/path}")]
    [Arguments("{;parameter}")]
    [Arguments("{?query}")]
    [Arguments("{&query}")]
    [Arguments("{=future}")]
    [Arguments("{,future}")]
    [Arguments("{!future}")]
    [Arguments("{@future}")]
    [Arguments("{|future}")]
    [Arguments("{name.first,%C3%A9}")]
    [Arguments("{value:1}")]
    [Arguments("{value:9999}")]
    [Arguments("{value*}")]
    [Arguments("https://example.test/a%2Fb{?query,limit:10}")]
    public async Task TemplateExpressionsAcceptRfc6570Syntax(string value) =>
        await AssertTemplateAsync(value, true, value);

    [Test]
    [Arguments("a'b")]
    [Arguments("a^b")]
    [Arguments("a|b")]
    [Arguments("a\\b")]
    [Arguments("a`b")]
    [Arguments("a b")]
    [Arguments("a%2")]
    [Arguments("a%GG")]
    [Arguments("{name")]
    [Arguments("name}")]
    [Arguments("{name{other}}")]
    [Arguments("{}")]
    [Arguments("{+}")]
    [Arguments("{,}")]
    [Arguments("{,,name}")]
    [Arguments("{$name}")]
    [Arguments("{(name)}")]
    [Arguments("{name,,other}")]
    [Arguments("{.name.}")]
    [Arguments("{.name..other}")]
    [Arguments("{name:0}")]
    [Arguments("{name:01}")]
    [Arguments("{name:10000}")]
    [Arguments("{name:2*}")]
    [Arguments("{name**}")]
    [Arguments("{name other}")]
    [Arguments("{name%2G}")]
    [Arguments("{name,}")]
    public async Task TemplateExpressionsRejectMalformedSyntax(string value) =>
        await AssertTemplateAsync(value, false, value);

    [Test]
    [Arguments("/caf\u00A0/{name}", true)]
    [Arguments("{=future}", true)]
    [Arguments("{+path}", true)]
    [Arguments("a'b", false)]
    [Arguments("{name:0}", false)]
    [Arguments("\uFDD0", false)]
    public async Task TemplateDefaultsAndEnumsUseTheSameSyntax(string value, bool accepted)
    {
        foreach (var isDefault in new[] { true, false })
        {
            var source = TypedModel(value, isDefault);
            if (!accepted)
            {
                var diagnostic = TestErrors.Capture(() => RegistryModel.Compile(source));
                await Assert.That(diagnostic.Code).IsEqualTo("model_error");
                await Assert.That(diagnostic.Path)
                    .IsEqualTo(isDefault ? "/attributes/value/default" : "/attributes/value/enum/0");
                continue;
            }

            var model = RegistryModel.Compile(source);
            var definition = model.Attributes["value"];
            var definitions = new Dictionary<string, RegistryAttributeDefinition> { ["value"] = definition };
            var metadata = isDefault ? RegistryJson.Parse("{}") : Metadata(value);
            var result = RegistryMetadataValidator.Validate(metadata, definitions);

            await Assert.That(result.Metadata.RootElement.GetProperty("value").GetString()).IsEqualTo(value);
            await Assert.That(result.Obligations.Count).IsEqualTo(0);
        }
    }

    private static async Task AssertTemplateAsync(string value, bool accepted, string context)
    {
        var metadata = Metadata(value);
        if (accepted)
        {
            var result = RegistryMetadataValidator.Validate(metadata, s_definitions);
            await Assert.That(result.Metadata.RootElement.GetProperty("value").GetString())
                .IsEqualTo(value).Because(context);
            await Assert.That(result.Obligations.Count).IsEqualTo(0).Because(context);
            return;
        }

        var diagnostic = TestErrors.Capture(() => RegistryMetadataValidator.Validate(metadata, s_definitions));
        await Assert.That(diagnostic.Code).IsEqualTo("invalid_attribute").Because(context);
        await Assert.That(diagnostic.Path).IsEqualTo("/value").Because(context);
    }

    private static RegistryJson Metadata(string value) =>
        RegistryJson.Parse(new JsonObject { ["value"] = value }.ToJsonString());

    private static RegistryJson TypedModel(string value, bool isDefault)
    {
        var definition = new JsonObject { ["type"] = "uritemplate" };
        if (isDefault)
        {
            definition["required"] = true;
            definition["default"] = value;
        }
        else
        {
            definition["enum"] = new JsonArray(value);
        }

        return RegistryJson.Parse(new JsonObject
        {
            ["attributes"] = new JsonObject { ["value"] = definition }
        }.ToJsonString());
    }
}
