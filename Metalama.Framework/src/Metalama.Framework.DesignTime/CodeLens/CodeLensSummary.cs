// Copyright (c) 2020-2025 SharpCrafters s.r.o. and contributors.
// SharpCrafters s.r.o. licenses this file to you under either the MIT license or a proprietary license, depending on the repository from which it was obtained.
// Refer to LICENSE.md in the repository root for complete details.

using JetBrains.Annotations;
using Metalama.Framework.DesignTime.Contracts.CodeLens;
using Metalama.Framework.DesignTime.Rpc;

namespace Metalama.Framework.DesignTime.CodeLens;

[RpcContract]
[PublicAPI]
public sealed class CodeLensSummary : ICodeLensSummary
{
    public static CodeLensSummary NotAvailable { get; } = new( "-" );

    public static CodeLensSummary NoAspect { get; } = new( "no aspect" );

    /// <summary>
    /// Gets the summary returned when the pipeline of the project failed. The errors are reported in the Error List. See #2453.
    /// </summary>
    public static CodeLensSummary PipelineFailed { get; } = new(
        "aspects unavailable",
        "Metalama could not analyze this project. Fix the Metalama errors in the Error List, then build the project." );

    public CodeLensSummary( string description, string? tooltipText = null )
    {
        this.Description = description;
        this.TooltipText = tooltipText;
    }

    public string Description { get; }

    public string? TooltipText { get; }
}