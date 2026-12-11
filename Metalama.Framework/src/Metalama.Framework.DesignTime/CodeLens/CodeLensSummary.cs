// Copyright (c) 2020-2025 SharpCrafters s.r.o. and contributors.
// SharpCrafters s.r.o. licenses this file to you under either the MIT license or a proprietary license, depending on the repository from which it was obtained.
// Refer to LICENSE.md in the repository root for complete details.

using JetBrains.Annotations;
using Metalama.Framework.DesignTime.Contracts.CodeLens;
using Metalama.Framework.DesignTime.Rpc;
using Microsoft.CodeAnalysis;
using System.Collections.Immutable;
using System.Globalization;

namespace Metalama.Framework.DesignTime.CodeLens;

[RpcContract]
[PublicAPI]
public sealed class CodeLensSummary : ICodeLensSummary
{
    public static CodeLensSummary NotAvailable { get; } = new( "-" );

    public static CodeLensSummary NoAspect { get; } = new( "no aspect" );

    /// <summary>
    /// The <see cref="Description"/> of the summary returned when the last execution of the pipeline failed. The Visual Studio
    /// extension displays the same text for a state that does not resolve on its own.
    /// </summary>
    public const string PipelineFailedDescription = "aspects unavailable";

    /// <summary>
    /// Creates the summary returned when the last execution of the pipeline failed. The tooltip gives the first error.
    /// </summary>
    internal static CodeLensSummary CreatePipelineFailed( ImmutableArray<Diagnostic> errors )
    {
        var firstError = errors[0];

        var tooltip = $"Metalama could not analyze this project: {firstError.Id}: {firstError.GetMessage( CultureInfo.InvariantCulture )}";

        if ( errors.Length > 1 )
        {
            tooltip += $" The Error List contains {errors.Length - 1} more error(s).";
        }

        return new CodeLensSummary( PipelineFailedDescription, tooltip );
    }

    public CodeLensSummary( string description, string? tooltipText = null )
    {
        this.Description = description;
        this.TooltipText = tooltipText;
    }

    public string Description { get; }

    public string? TooltipText { get; }
}