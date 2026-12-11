// Copyright (c) 2020-2025 SharpCrafters s.r.o. and contributors.
// SharpCrafters s.r.o. licenses this file to you under either the MIT license or a proprietary license, depending on the repository from which it was obtained.
// Refer to LICENSE.md in the repository root for complete details.

using Microsoft.CodeAnalysis;
using System.Collections.Immutable;

namespace Metalama.Framework.DesignTime.Pipeline;

/// <summary>
/// Describes the failure of an execution of a <see cref="DesignTimeAspectPipeline"/>.
/// </summary>
/// <param name="Errors">The error diagnostics of the failed execution. The array is never empty.</param>
internal sealed record DesignTimePipelineFailure( ImmutableArray<Diagnostic> Errors );
