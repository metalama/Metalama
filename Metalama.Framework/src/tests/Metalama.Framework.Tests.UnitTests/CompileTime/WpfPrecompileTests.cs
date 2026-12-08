// Copyright (c) 2020-2025 SharpCrafters s.r.o. and contributors.
// SharpCrafters s.r.o. licenses this file to you under either the MIT license or a proprietary license, depending on the repository from which it was obtained.
// Refer to LICENSE.md in the repository root for complete details.

using Metalama.Framework.Engine.Pipeline.CompileTime;
using Metalama.Testing.UnitTesting;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Xunit;

namespace Metalama.Framework.Tests.UnitTests.CompileTime;

/// <summary>
/// Tests for the WPF precompile pipeline mode that emits aspect-introduced member signatures only,
/// without running the linker. Used by WPF's MarkupCompilePass1 temporary assembly.
/// </summary>
public sealed class WpfPrecompileTests : UnitTestClass
{
    private const string _aspectThatIntroducesAMemberAndOverridesAMethod = """
                                                                          using Metalama.Framework.Aspects;
                                                                          using Metalama.Framework.Code;

                                                                          class TrackChanges : TypeAspect
                                                                          {
                                                                              [Introduce]
                                                                              public bool IsChanged { get; private set; }

                                                                              [Introduce]
                                                                              public void AcceptChanges() => this.IsChanged = false;
                                                                          }

                                                                          class LoggingAspect : OverrideMethodAspect
                                                                          {
                                                                              public override dynamic? OverrideMethod()
                                                                              {
                                                                                  System.Console.WriteLine("entering " + meta.Target.Method.Name);
                                                                                  return meta.Proceed();
                                                                              }
                                                                          }

                                                                          [TrackChanges]
                                                                          partial class Document
                                                                          {
                                                                              public string? Name { get; set; }

                                                                              [LoggingAspect]
                                                                              public void Save() { }
                                                                          }
                                                                          """;

    [Fact]
    public async Task WpfPrecompile_EmitsIntroducedMemberSignatures()
    {
        using var testContext = this.CreateTestContext();
        var compilation = testContext.CreateCSharpCompilation( _aspectThatIntroducesAMemberAndOverridesAMethod );
        var pipeline = new WpfPrecompileAspectPipeline( testContext.ServiceProvider );

        var result = await pipeline.ExecuteAsync( null, null, compilation, default, testContext.CancellationToken );

        Assert.True( result.IsSuccessful );

        var addedTrees = result.Value.SyntaxTreeTransformations
            .Where( t => t.OldTree == null )
            .ToArray();

        Assert.NotEmpty( addedTrees );

        var introducedCode = string.Join( "\n", addedTrees.SelectAsArray( t => t.NewTree!.ToString() ) );

        // Introduced members appear as signatures.
        Assert.Contains( "IsChanged", introducedCode );
        Assert.Contains( "AcceptChanges", introducedCode );

        // The override aspect's body rewriting (the Console.WriteLine wrapping) does not.
        Assert.DoesNotContain( "entering", introducedCode );
    }

    private const string _aspectThatIntroducesFieldsAndAnEvent = """
                                                                using Metalama.Framework.Aspects;
                                                                using Metalama.Framework.Code;

                                                                class Notify : TypeAspect
                                                                {
                                                                    [Introduce]
                                                                    public event System.EventHandler? Changed;

                                                                    [Introduce]
                                                                    private int _count;

                                                                    [Introduce]
                                                                    private string _label = "x";

                                                                    [Introduce]
                                                                    public void Raise()
                                                                    {
                                                                        this._count++;
                                                                        this._label = this._label + this._count;
                                                                        this.Changed?.Invoke( meta.This, System.EventArgs.Empty );
                                                                    }
                                                                }

                                                                [Notify]
                                                                public partial class Target
                                                                {
                                                                }
                                                                """;

    private static readonly string[] _buildOnlyWarnings = ["CS0067", "CS0169", "CS0414", "CS0649"];

    /// <summary>
    /// Checks that the stubs of introduced fields and field-like events do not cause the build-only warnings that the
    /// compiler reports when it compiles the temporary assembly. See https://github.com/metalama/Metalama/issues/2446.
    /// </summary>
    [Fact]
    public async Task WpfPrecompile_DoesNotReportBuildOnlyWarningsOnStubs()
    {
        using var testContext = this.CreateTestContext();
        var compilation = testContext.CreateCSharpCompilation( _aspectThatIntroducesFieldsAndAnEvent );
        var pipeline = new WpfPrecompileAspectPipeline( testContext.ServiceProvider );
        var diagnostics = new List<Diagnostic>();

        var result = await pipeline.ExecuteAsync( diagnostics.Add, null, compilation, default, testContext.CancellationToken );

        Assert.True( result.IsSuccessful, string.Join( Environment.NewLine, diagnostics ) );

        var addedTrees = result.Value.SyntaxTreeTransformations
            .Where( t => t.OldTree == null )
            .Select( t => t.NewTree! )
            .ToArray();

        Assert.NotEmpty( addedTrees );

        var resultingCompilation = result.Value.ResultingCompilation.Compilation;
        var addedFilePaths = addedTrees.SelectAsArray( t => t.FilePath ).ToHashSet();

        var warningsOnStubs = resultingCompilation.GetDiagnostics()
            .Where( d => d.Location.SourceTree != null && addedFilePaths.Contains( d.Location.SourceTree.FilePath ) )
            .Where( d => _buildOnlyWarnings.Contains( d.Id ) )
            .ToArray();

        Assert.Empty( warningsOnStubs );

        // Negative control: the same stubs without the pragma directives cause the warnings, so the assertion above
        // is not vacuous. The stubs are parsed from their text, which also checks that the text is valid C#.
        var stubsWithoutPragmas = addedTrees.SelectAsArray(
            t => CSharpSyntaxTree.ParseText(
                string.Join(
                    "\n",
                    t.ToString().Split( '\n' ).Where( line => !line.TrimStart().StartsWith( "#pragma warning", StringComparison.Ordinal ) ) ),
                (CSharpParseOptions) t.Options,
                t.FilePath ) );

        var compilationWithoutPragmas = resultingCompilation
            .RemoveSyntaxTrees( addedTrees.SelectAsArray( t => resultingCompilation.SyntaxTrees.Single( s => s.FilePath == t.FilePath ) ) )
            .AddSyntaxTrees( stubsWithoutPragmas );

        var warningIds = compilationWithoutPragmas.GetDiagnostics()
            .Where( d => d.Location.SourceTree != null && addedFilePaths.Contains( d.Location.SourceTree.FilePath ) )
            .Select( d => d.Id )
            .ToHashSet();

        Assert.Contains( "CS0067", warningIds );
        Assert.Contains( warningIds, id => id is "CS0169" or "CS0414" or "CS0649" );
    }

    [Fact]
    public async Task DefaultScenario_EmitsLinkedBodies()
    {
        // Negative control: same input under the default scenario produces transformed bodies (linker output),
        // proving the WpfPrecompile assertions above are not vacuous.
        using var testContext = this.CreateTestContext();
        var compilation = testContext.CreateCSharpCompilation( _aspectThatIntroducesAMemberAndOverridesAMethod );
        var pipeline = new CompileTimeAspectPipeline( testContext.ServiceProvider );

        var result = await pipeline.ExecuteAsync( null, null, compilation, default, testContext.CancellationToken );

        Assert.True( result.IsSuccessful );

        var allOutputCode = string.Join(
            "\n",
            result.Value.SyntaxTreeTransformations
                .Select( t => (t.NewTree ?? t.OldTree)!.ToString() ) );

        Assert.Contains( "entering", allOutputCode );
    }
}
