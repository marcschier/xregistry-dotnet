// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

namespace XRegistry.Publication;

/// <summary>Validates source identity and atomic capture evidence in a required extension.</summary>
/// <remarks>
/// The caller trusts this validator to reject evidence that does not establish an atomic source capture.
/// </remarks>
public interface IPublicationAtomicSourceCaptureValidator : IPublicationExtensionValidator
{
}
