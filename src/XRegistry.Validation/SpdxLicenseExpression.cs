// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

namespace XRegistry.Validation;

internal static class SpdxLicenseExpression
{
    private const string DocumentPrefix = "DocumentRef-";
    private const string LicensePrefix = "LicenseRef-";

    internal static bool IsWellFormed(ReadOnlySpan<char> input, CancellationToken cancellationToken)
    {
        var depth = 0;
        var needsOperand = true;
        var canUseException = false;
        var closedGroup = false;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var separated = SkipWhitespace(ref input);
            if (input.IsEmpty) { return !needsOperand && depth == 0; }
            if (needsOperand)
            {
                if (Consume(ref input, '('))
                {
                    depth++;
                    continue;
                }
                if (!ReadLicense(ref input)) { return false; }
                needsOperand = false;
                canUseException = true;
                closedGroup = false;
                continue;
            }
            if (Consume(ref input, ')'))
            {
                if (depth == 0) { return false; }
                depth--;
                canUseException = false;
                closedGroup = true;
                continue;
            }

            var operation = ReadIdentifier(ref input);
            if (operation.SequenceEqual("WITH"))
            {
                if (!canUseException || !separated || !SkipWhitespace(ref input) ||
                    !IsPlainIdentifier(ReadIdentifier(ref input)))
                {
                    return false;
                }
                canUseException = false;
            }
            else if ((operation.SequenceEqual("AND") || operation.SequenceEqual("OR")) &&
                (separated || closedGroup) && !input.IsEmpty && (IsWhitespace(input[0]) || input[0] == '('))
            {
                needsOperand = true;
            }
            else { return false; }
        }
    }

    private static bool ReadLicense(ref ReadOnlySpan<char> input)
    {
        var identifier = ReadIdentifier(ref input);
        if (identifier.StartsWith(DocumentPrefix, StringComparison.Ordinal))
        {
            if (identifier.Length == DocumentPrefix.Length || !Consume(ref input, ':')) { return false; }
            identifier = ReadIdentifier(ref input);
            return IsLicenseReference(identifier);
        }
        if (identifier.StartsWith(LicensePrefix, StringComparison.Ordinal)) { return IsLicenseReference(identifier); }
        if (!IsPlainIdentifier(identifier)) { return false; }
        Consume(ref input, '+');
        return true;
    }

    private static bool IsLicenseReference(ReadOnlySpan<char> identifier) =>
        identifier.Length > LicensePrefix.Length && identifier.StartsWith(LicensePrefix, StringComparison.Ordinal);

    private static bool IsPlainIdentifier(ReadOnlySpan<char> identifier) =>
        !identifier.IsEmpty && !identifier.SequenceEqual("AND") && !identifier.SequenceEqual("OR") &&
        !identifier.SequenceEqual("WITH") && !identifier.StartsWith(DocumentPrefix, StringComparison.Ordinal) &&
        !identifier.StartsWith(LicensePrefix, StringComparison.Ordinal);

    private static ReadOnlySpan<char> ReadIdentifier(ref ReadOnlySpan<char> input)
    {
        var length = 0;
        while (length < input.Length && (char.IsAsciiLetterOrDigit(input[length]) || input[length] is '-' or '.'))
        {
            length++;
        }
        var identifier = input[..length];
        input = input[length..];
        return identifier;
    }

    private static bool Consume(ref ReadOnlySpan<char> input, char character)
    {
        if (input.IsEmpty || input[0] != character) { return false; }
        input = input[1..];
        return true;
    }

    private static bool SkipWhitespace(ref ReadOnlySpan<char> input)
    {
        var length = 0;
        while (length < input.Length && IsWhitespace(input[length])) { length++; }
        input = input[length..];
        return length != 0;
    }

    private static bool IsWhitespace(char value) => value is ' ' or '\t' or '\r' or '\n';
}
