// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json.Serialization;

namespace XRegistry.Models.Tests;

[JsonSerializable(typeof(string))]
internal sealed partial class ModelsTestJsonContext : JsonSerializerContext;
