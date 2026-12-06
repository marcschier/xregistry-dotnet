// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

namespace XRegistry.Validation;

internal static class ProtobufTypeLookup
{
    internal static string? Resolve(string type, string scope, ValidationContext context, string path,
        Func<string, bool> isType, Func<string, bool> isAggregate, Func<string, string, bool> isMethod)
    {
        if (type.StartsWith('.'))
        {
            context.Work(type.Length, path);
            var absolute = type[1..];
            return isType(absolute) ? absolute : null;
        }

        var separator = type.IndexOf('.');
        var first = separator < 0 ? type : type[..separator];
        for (var prefix = scope; ; prefix = prefix.Contains('.') ? prefix[..prefix.LastIndexOf('.')] : "")
        {
            context.Work((long)prefix.Length + type.Length + 1, path);
            var candidate = prefix.Length == 0 ? type : prefix + "." + type;
            if (isType(candidate))
            {
                return candidate;
            }

            var owner = separator < 0 ? candidate : prefix.Length == 0 ? first : prefix + "." + first;
            if ((separator < 0 && isMethod(prefix, type)) || isAggregate(owner))
            {
                return null;
            }
            if (prefix.Length == 0)
            {
                return null;
            }
        }
    }
}
