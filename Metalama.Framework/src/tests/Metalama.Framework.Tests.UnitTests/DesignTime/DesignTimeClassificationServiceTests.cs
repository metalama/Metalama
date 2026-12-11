// Copyright (c) 2020-2025 SharpCrafters s.r.o. and contributors.
// SharpCrafters s.r.o. licenses this file to you under either the MIT license or a proprietary license, depending on the repository from which it was obtained.
// Refer to LICENSE.md in the repository root for complete details.

using Metalama.Framework.DesignTime.VisualStudio.Classification;
using Metalama.Framework.Engine.CompileTime;
using Metalama.Framework.Engine.Diagnostics;
using Metalama.Framework.Engine.Services;
using Metalama.Testing.UnitTesting;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;
using Xunit;

namespace Metalama.Framework.Tests.UnitTests.DesignTime;

/// <summary>
/// Tests that <see cref="DesignTimeClassificationService"/> does not let a <see cref="DiagnosticException"/> escape to the
/// Visual Studio extension, which would report it as a crash. See #2450.
/// </summary>
public sealed class DesignTimeClassificationServiceTests : UnitTestClass
{
    private static readonly DiagnosticDescriptor _referenceAssemblyBuildFailure = new(
        "LAMA0082",
        "Cannot build the reference-assembly project",
        "The .NET SDK does not support the compile-time target frameworks.",
        "Metalama",
        DiagnosticSeverity.Error,
        true );

    protected override void ConfigureServices( IAdditionalServiceCollection services )
    {
        base.ConfigureServices( services );

        services.AddGlobalService<ICompileTimeAssemblyLocatorProvider>( _ => new FailingCompileTimeAssemblyLocatorProvider(), allowOverride: true );
    }

    [Fact]
    public void DiagnosticExceptionReturnsNoClassification()
    {
        using var testContext = this.CreateTestContext();

        const string code = """
                            using Metalama.Framework.Aspects;

                            [CompileTime]
                            class C { }
                            """;

        var compilation = testContext.CreateCSharpCompilation( code );
        var syntaxTree = compilation.SyntaxTrees.First();

        using var service = new DesignTimeClassificationService( testContext.ServiceProvider.Global.Underlying );

        var result = service.GetClassifiedTextSpans(
            compilation.GetSemanticModel( syntaxTree ),
            new EmptyAnalyzerConfigOptionsProvider(),
            CancellationToken.None );

        Assert.Empty( result.GetClassifiedTextSpans() );
    }

    private sealed class FailingCompileTimeAssemblyLocatorProvider : ICompileTimeAssemblyLocatorProvider
    {
        public bool TryGetInstance(
            in ProjectServiceProvider serviceProvider,
            IDiagnosticAdder diagnostics,
            [NotNullWhen( true )] out CompileTimeAssemblyLocator? locator )
        {
            diagnostics.Report( Diagnostic.Create( _referenceAssemblyBuildFailure, Location.None ) );
            locator = null;

            return false;
        }

        public CompileTimeAssemblyLocator GetInstance( in ProjectServiceProvider serviceProvider )
            => throw new DiagnosticException( Diagnostic.Create( _referenceAssemblyBuildFailure, Location.None ) );
    }

    private sealed class EmptyAnalyzerConfigOptionsProvider : AnalyzerConfigOptionsProvider
    {
        public override AnalyzerConfigOptions GlobalOptions => EmptyAnalyzerConfigOptions.Instance;

        public override AnalyzerConfigOptions GetOptions( SyntaxTree tree ) => EmptyAnalyzerConfigOptions.Instance;

        public override AnalyzerConfigOptions GetOptions( AdditionalText textFile ) => EmptyAnalyzerConfigOptions.Instance;
    }

    private sealed class EmptyAnalyzerConfigOptions : AnalyzerConfigOptions
    {
        public static EmptyAnalyzerConfigOptions Instance { get; } = new();

        public override bool TryGetValue( string key, [NotNullWhen( true )] out string? value )
        {
            value = null;

            return false;
        }
    }
}
