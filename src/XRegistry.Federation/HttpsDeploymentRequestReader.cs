// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Buffers;
using System.Net.Http.Headers;

namespace XRegistry.Federation;

internal static class HttpsDeploymentRequestReader
{
    // The host authenticates the request and selects the configured base before decoding its raw suffix.
    internal static async ValueTask<DeploymentRequest> ReadAsync(string method, string path, string query,
        string? contentType, string? contentEncoding, long? contentLength, Stream body,
        RegistryJsonLimits controlLimits, int maxChunkBytes, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(controlLimits);
        controlLimits.Validate();
        ArgumentOutOfRangeException.ThrowIfLessThan(maxChunkBytes, 1);
        cancellationToken.ThrowIfCancellationRequested();

        if (method == "GET" && path == "/limits" && query.Length == 0)
        {
            if (contentLength is not (null or 0) || await ReadOneAsync(body, cancellationToken).ConfigureAwait(false))
            {
                throw Error("invalid_request", "The deployment limits operation has no request body.");
            }
            return new DeploymentRequest.Limits();
        }
        if (method != "POST")
        {
            throw Error("not_found", "No deployment operation matches this method and path.");
        }

        var (operation, stage) = path switch
        {
            "/inspect-target" => ("inspectTarget", null),
            "/stages" => ("begin", null),
            "/inspect-stage" => ("inspectStage", null),
            _ => ParseStageRoute(path)
        };
        var append = operation == "append";
        if (!append && query.Length != 0)
        {
            throw Error("invalid_request", "The deployment operation has an invalid query.");
        }
        if (!MediaTypeHeaderValue.TryParse(contentType, out var media) ||
            !(append
                ? string.Equals(media.MediaType, "application/octet-stream", StringComparison.OrdinalIgnoreCase) && media.Parameters.Count == 0
                : string.Equals(media.MediaType, "application/json", StringComparison.OrdinalIgnoreCase) &&
                    (media.Parameters.Count == 0 || media.Parameters.Count == 1 &&
                        string.Equals(media.CharSet?.Trim('"'), "utf-8", StringComparison.OrdinalIgnoreCase))))
        {
            throw Error("invalid_request", "The deployment request has an invalid media type.");
        }
        if (!IsIdentityContentEncoding(contentEncoding))
        {
            throw Error("invalid_request", "Deployment request bodies must use identity content coding.");
        }

        var address = append ? DeploymentRequest.DecodeAppendAddress(stage, DecodeOffset(query)) : default;
        var bytes = await ReadBoundedAsync(body, contentLength, append ? maxChunkBytes : controlLimits.MaxBytes,
            cancellationToken).ConfigureAwait(false);
        return append
            ? DeploymentRequest.CreateAppend(address, bytes)
            : DeploymentRequest.DecodeHttpsControl(operation, bytes, controlLimits, stage);
    }

    internal static bool IsIdentityContentEncoding(string? field) =>
        field is null || field.AsSpan().Trim(" \t").Equals("identity", StringComparison.OrdinalIgnoreCase);

    private static string DecodeOffset(string query)
    {
        // Split before decoding. Only ASCII letters in the name and digits in the value can survive validation.
        var separator = query.IndexOf('=');
        if (!query.StartsWith('?') || separator <= 1 || query.Contains('&', StringComparison.Ordinal) ||
            query.Length > 1 + 3 * "offset".Length + 1 + 3 * 20 || Uri.UnescapeDataString(query[1..separator]) != "offset")
        {
            throw Error("invalid_request", "An append requires exactly one offset query parameter.");
        }
        return Uri.UnescapeDataString(query[(separator + 1)..]);
    }

    private static (string Operation, string Stage) ParseStageRoute(string path)
    {
        const string prefix = "/stages/";
        if (path.Length <= prefix.Length || !path.StartsWith(prefix, StringComparison.Ordinal))
        {
            throw Error("not_found", "No deployment operation matches this path.");
        }
        var endOfStage = path.IndexOf('/', prefix.Length);
        if (endOfStage <= prefix.Length)
        {
            throw Error("not_found", "A deployment stage path requires a single stage segment and an operation.");
        }
        var operation = path[endOfStage..] switch
        {
            "/chunks" => "append",
            "/commit" => "commit",
            "/abort" => "abort",
            _ => throw Error("not_found", "No deployment operation matches this stage path.")
        };
        return (operation, path[prefix.Length..endOfStage]);
    }

    internal static async ValueTask<byte[]> ReadBoundedAsync(Stream body, long? declared, int limit, CancellationToken token)
    {
        if (declared < 0) { throw Error("invalid_request", "The deployment body length is invalid."); }
        if (declared > limit) { throw Error("limit_exceeded", "The deployment body exceeds the byte limit."); }

        var buffer = ArrayPool<byte>.Shared.Rent(Math.Min(8192, limit));
        using var output = new MemoryStream();
        try
        {
            var remaining = limit;
            while (remaining > 0)
            {
                var read = await body.ReadAsync(buffer.AsMemory(0, Math.Min(remaining, buffer.Length)), token)
                    .ConfigureAwait(false);
                if (read == 0) { break; }
                remaining -= read;
                output.Write(buffer, 0, read);
            }
            if (remaining == 0 && await body.ReadAsync(buffer.AsMemory(0, 1), token).ConfigureAwait(false) != 0)
            {
                throw Error("limit_exceeded", "The deployment body exceeds the byte limit.");
            }
            if (declared is not null && output.Length != declared.Value)
            {
                throw Error("invalid_request", "The deployment body does not match the declared length.");
            }
            return output.ToArray();
        }
        finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
    }

    private static async ValueTask<bool> ReadOneAsync(Stream stream, CancellationToken token) =>
        await stream.ReadAsync(new byte[1].AsMemory(), token).ConfigureAwait(false) != 0;

    private static RegistryException Error(string code, string message) => new(new(code, "", message));
}
