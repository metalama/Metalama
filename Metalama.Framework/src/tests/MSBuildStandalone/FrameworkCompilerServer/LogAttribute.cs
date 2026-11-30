// Copyright (c) 2020-2025 SharpCrafters s.r.o. and contributors.
// SharpCrafters s.r.o. licenses this file to you under either the MIT license or a proprietary license, depending on the repository from which it was obtained.
// Refer to LICENSE.md in the repository root for complete details.

using Metalama.Framework.Aspects;
using Metalama.Framework.Code;
using Metalama.Framework.Diagnostics;

namespace FrameworkCompilerServer;

/// <summary>
/// Rewrites the target method, and reports a warning that test.json requires, so that a passing build shows
/// that Metalama ran inside the compiler rather than only that the compiler succeeded.
/// </summary>
public class LogAttribute : OverrideMethodAspect
{
    private static readonly DiagnosticDefinition<IMethod> _applied =
        new( "FCS001", Severity.Warning, "The Log aspect was applied to '{0}'." );

    public override void BuildAspect( IAspectBuilder<IMethod> builder )
    {
        base.BuildAspect( builder );
        builder.Diagnostics.Report( _applied.WithArguments( builder.Target ) );
    }

    public override dynamic? OverrideMethod()
    {
        Console.WriteLine( $"Entering {meta.Target.Method}." );

        return meta.Proceed();
    }
}
