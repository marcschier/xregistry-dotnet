// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text;
using System.Text.Json;

namespace XRegistry.Federation;

/// <summary>Applies instance values to placeholders in an already selected Thing Model template.</summary>
public static class WotThingModelTemplate
{
    /// <summary>Replaces authored value placeholders and returns a new JSON object without fetching anything.</summary>
    /// <remarks>A whole-value placeholder accepts any JSON value. A placeholder within a larger string accepts a string,
    /// Boolean or number. This operation does not expand imports, fill in forms or validate a Thing Description.</remarks>
    public static RegistryJson SubstitutePlaceholders(RegistryJson template, RegistryJson values,
        FederationReadBudget? budget = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(template);
        return SubstitutePlaceholders(template.RootElement, values, budget ?? new(), null, null, null, null, cancellationToken);
    }

    internal static RegistryJson SubstitutePlaceholders(JsonElement template, RegistryJson values,
        FederationReadBudget budget, IReadOnlySet<string>? modelTypeMarkers,
        IReadOnlyDictionary<(string Map, string Name), JsonElement>? affordanceChanges,
        (string[] Path, string Name)? optionalMember, HashSet<int>? consumedLinkIndices, CancellationToken cancellationToken,
        IReadOnlyList<string>? compositionContexts = null, int? maxOutputBytes = null)
    {
        ArgumentNullException.ThrowIfNull(values);
        cancellationToken.ThrowIfCancellationRequested();
        FederationJson.RequireObject(template);
        FederationJson.RequireObject(values.RootElement);
        var outputLimit = maxOutputBytes ?? budget.Limits.MaxResultBytes;
        var substitutions = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var member in values.RootElement.EnumerateObject())
        {
            cancellationToken.ThrowIfCancellationRequested();
            budget.ChargeWork(1L + member.Name.Length);
            substitutions.Add(member.Name, member.Value);
        }
        try
        {
            return RegistryJson.Create(writer => Write(writer, template, 1, substitute: true,
                optionalPathIndex: optionalMember is null ? -1 : 0), new()
                {
                    MaxBytes = outputLimit,
                    MaxDepth = budget.Limits.MaxJsonDepth
                });
        }
        catch (RegistryException exception)
        {
            throw FederationJson.FromCore(exception);
        }

        void Write(Utf8JsonWriter writer, JsonElement value, int depth, bool substitute, string? rootMember = null,
            int optionalPathIndex = -1)
        {
            cancellationToken.ThrowIfCancellationRequested();
            budget.ChargeWork();
            switch (value.ValueKind)
            {
                case JsonValueKind.Object:
                    budget.CheckDepth(depth);
                    writer.WriteStartObject();
                    foreach (var member in value.EnumerateObject())
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        budget.ChargeWork(member.Name.Length);
                        var nextOptionalIndex = -1;
                        if (optionalPathIndex >= 0 && optionalMember is { } optional)
                        {
                            if (optionalPathIndex == optional.Path.Length && member.NameEquals(optional.Name)) { continue; }
                            if (optionalPathIndex < optional.Path.Length && member.NameEquals(optional.Path[optionalPathIndex]))
                            {
                                nextOptionalIndex = optionalPathIndex + 1;
                            }
                        }
                        var memberValue = member.Value;
                        if (rootMember is not null && affordanceChanges is not null &&
                            affordanceChanges.TryGetValue((rootMember, member.Name), out var replacement))
                        {
                            if (replacement.ValueKind == JsonValueKind.Undefined) { continue; }
                            memberValue = replacement;
                        }
                        if (substitute && member.Name.Contains("{{", StringComparison.Ordinal))
                        {
                            throw FederationJson.Invalid("A Thing Model placeholder cannot appear in a member name.");
                        }
                        if (modelTypeMarkers is not null && depth == 1 && substitute)
                        {
                            if (member.Name == "@type")
                            {
                                WriteDescriptionTypes(writer, member.Value, modelTypeMarkers);
                                continue;
                            }
                            if (member.Name == "@context" && compositionContexts is not null)
                            {
                                writer.WritePropertyName(member.Name);
                                WriteCompositionContext(writer, member.Value, depth + 1);
                                continue;
                            }
                            if (member.Name == "links" && consumedLinkIndices is not null &&
                                consumedLinkIndices.Count == member.Value.GetArrayLength()) { continue; }
                        }

                        void WriteCompositionContext(Utf8JsonWriter writer, JsonElement value, int depth)
                        {
                            if (value.ValueKind != JsonValueKind.Array)
                            {
                                WriteEntry(writer, value, 0, depth);
                                return;
                            }
                            budget.CheckDepth(depth);
                            budget.ChargeWork();
                            writer.WriteStartArray();
                            var index = 0;
                            foreach (var entry in value.EnumerateArray()) { WriteEntry(writer, entry, index++, depth + 1); }
                            writer.WriteEndArray();

                            void WriteEntry(Utf8JsonWriter output, JsonElement entry, int index, int entryDepth)
                            {
                                cancellationToken.ThrowIfCancellationRequested();
                                if (entry.ValueKind == JsonValueKind.String && !entry.ValueEquals(compositionContexts![index]))
                                {
                                    var reference = compositionContexts[index];
                                    budget.ChargeWork(1L + reference.Length);
                                    output.WriteStringValue(reference);
                                }
                                else { Write(output, entry, entryDepth, substitute: true); }
                            }
                        }
                        writer.WritePropertyName(member.Name);
                        Write(writer, memberValue, depth + 1, substitute, depth == 1 && substitute ? member.Name : null,
                            nextOptionalIndex);
                    }
                    writer.WriteEndObject();
                    break;
                case JsonValueKind.Array:
                    budget.CheckDepth(depth);
                    writer.WriteStartArray();
                    var filtered = rootMember == "links" ? consumedLinkIndices : null;
                    var index = 0;
                    foreach (var item in value.EnumerateArray())
                    {
                        if (filtered?.Contains(index) != true)
                        {
                            var nextOptionalIndex = optionalPathIndex >= 0 && optionalMember is { } optional &&
                                optionalPathIndex < optional.Path.Length &&
                                optional.Path[optionalPathIndex] == index.ToString(System.Globalization.CultureInfo.InvariantCulture)
                                ? optionalPathIndex + 1 : -1;
                            Write(writer, item, depth + 1, substitute, optionalPathIndex: nextOptionalIndex);
                        }
                        else
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            budget.ChargeWork();
                        }
                        index++;
                    }
                    writer.WriteEndArray();
                    break;
                case JsonValueKind.String when substitute:
                    WriteText(writer, value.GetString()!, depth);
                    break;
                default:
                    value.WriteTo(writer);
                    break;
            }
        }

        void WriteDescriptionTypes(Utf8JsonWriter writer, JsonElement value, IReadOnlySet<string> markers)
        {
            if (value.ValueKind == JsonValueKind.String)
            {
                if (!markers.Contains(value.GetString()!))
                {
                    throw FederationJson.Invalid("Partial Thing Description preparation requires a canonical Thing Model type marker.");
                }
                return;
            }
            if (value.ValueKind != JsonValueKind.Array)
            {
                throw FederationJson.Invalid("A Thing Model @type must be a string or an array of strings.");
            }
            var otherTypes = new List<string>();
            var hasModelType = false;
            foreach (var member in value.EnumerateArray())
            {
                cancellationToken.ThrowIfCancellationRequested();
                budget.ChargeWork();
                if (member.ValueKind != JsonValueKind.String)
                {
                    throw FederationJson.Invalid("A Thing Model @type array must contain strings.");
                }
                var name = member.GetString()!;
                budget.ChargeWork(name.Length);
                if (markers.Contains(name)) { hasModelType = true; }
                else { otherTypes.Add(name); }
            }
            if (!hasModelType)
            {
                throw FederationJson.Invalid("Partial Thing Description preparation requires a canonical Thing Model type marker.");
            }
            if (otherTypes.Count == 0) { return; }
            budget.CheckDepth(2);
            writer.WritePropertyName("@type");
            writer.WriteStartArray();
            foreach (var name in otherTypes) { WriteText(writer, name, 3); }
            writer.WriteEndArray();
        }

        void WriteText(Utf8JsonWriter writer, string text, int depth)
        {
            budget.ChargeWork(text.Length);
            var start = text.IndexOf("{{", StringComparison.Ordinal);
            if (start < 0)
            {
                writer.WriteStringValue(text);
                return;
            }

            var first = ReadValue(text, start, out var end);
            if (start == 0 && end == text.Length)
            {
                Write(writer, first, depth, substitute: false);
                return;
            }
            var output = new StringBuilder();
            Append(text.AsSpan(0, start));
            Append(Inline(first));
            while ((start = text.IndexOf("{{", end, StringComparison.Ordinal)) >= 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Append(text.AsSpan(end, start - end));
                Append(Inline(ReadValue(text, start, out end)));
            }
            Append(text.AsSpan(end));
            writer.WriteStringValue(output.ToString());

            void Append(ReadOnlySpan<char> piece)
            {
                if ((long)output.Length + piece.Length > outputLimit)
                {
                    throw new FederationException(FederationErrorCode.LimitExceeded,
                        "A substituted Thing Model string exceeds the result byte budget.");
                }
                budget.ChargeWork(piece.Length);
                output.Append(piece);
            }

        }

        JsonElement ReadValue(string text, int start, out int end)
        {
            var close = text.IndexOf("}}", start + 2, StringComparison.Ordinal);
            if (close <= start + 2)
            {
                throw FederationJson.Invalid("A Thing Model placeholder must contain a nonempty printable ASCII identifier.");
            }
            var name = text.AsSpan(start + 2, close - start - 2);
            foreach (var character in name)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (character is < ' ' or > '~')
                {
                    throw FederationJson.Invalid("A Thing Model placeholder must contain a nonempty printable ASCII identifier.");
                }
            }
            end = close + 2;
            if (!substitutions.TryGetValue(name.ToString(), out var replacement))
            {
                throw FederationJson.Invalid("A Thing Model placeholder has no supplied instance value.");
            }
            return replacement;
        }

        static string Inline(JsonElement value) => value.ValueKind switch
        {
            JsonValueKind.String => value.GetString()!,
            JsonValueKind.True or JsonValueKind.False or JsonValueKind.Number => value.GetRawText(),
            _ => throw FederationJson.Invalid("A structured placeholder value must replace the entire string.")
        };
    }

}
