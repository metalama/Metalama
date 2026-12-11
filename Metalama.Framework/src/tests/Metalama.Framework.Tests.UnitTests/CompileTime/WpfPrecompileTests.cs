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

        var warningsOnStubs = resultingCompilation.GetDiagnostics( testContext.CancellationToken )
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

        var warningIds = compilationWithoutPragmas.GetDiagnostics( testContext.CancellationToken )
            .Where( d => d.Location.SourceTree != null && addedFilePaths.Contains( d.Location.SourceTree.FilePath ) )
            .Select( d => d.Id )
            .ToHashSet();

        Assert.Contains( "CS0067", warningIds );
        Assert.Contains( warningIds, id => id is "CS0169" or "CS0414" or "CS0649" );
    }

    private const string _aspectOnTypesInANamespaceAndInTheGlobalNamespace = """
                                                                            using Metalama.Framework.Aspects;

                                                                            class AddMember : TypeAspect
                                                                            {
                                                                                [Introduce]
                                                                                public void Added() { }

                                                                                [Introduce]
                                                                                public string? NullableProperty { get; set; }
                                                                            }

                                                                            namespace MyNamespace
                                                                            {
                                                                                [AddMember]
                                                                                public partial class InNamespace
                                                                                {
                                                                                }
                                                                            }

                                                                            [AddMember]
                                                                            public partial class InGlobalNamespace
                                                                            {
                                                                            }
                                                                            """;

    /// <summary>
    /// Checks that the header of the generated stubs does not cause CS1587 when the compiler checks documentation
    /// comments, that it does not become the documentation of the type, and that it does not cause CS8669 on nullable
    /// annotations. See https://github.com/metalama/Metalama/issues/2448.
    /// </summary>
    [Fact]
    public async Task WpfPrecompile_HeaderIsNotADocumentationComment()
    {
        using var testContext = this.CreateTestContext();
        var compilation = testContext.CreateCSharpCompilation( _aspectOnTypesInANamespaceAndInTheGlobalNamespace );

        // Check the documentation comments, as the compiler does when GenerateDocumentationFile is true.
        foreach ( var tree in compilation.SyntaxTrees.ToArray() )
        {
            var options = ((CSharpParseOptions) tree.Options).WithDocumentationMode( DocumentationMode.Diagnose );
            var root = await tree.GetRootAsync( testContext.CancellationToken );
            compilation = compilation.ReplaceSyntaxTree( tree, tree.WithRootAndOptions( root, options ) );
        }

        var pipeline = new WpfPrecompileAspectPipeline( testContext.ServiceProvider );
        var diagnostics = new List<Diagnostic>();

        var result = await pipeline.ExecuteAsync( diagnostics.Add, null, compilation, default, testContext.CancellationToken );

        Assert.True( result.IsSuccessful, string.Join( Environment.NewLine, diagnostics ) );

        // The stubs are the added trees that carry the header. One stub is generated for each target type.
        var stubs = result.Value.SyntaxTreeTransformations
            .Where( t => t.OldTree == null )
            .Select( t => t.NewTree!.ToString() )
            .Where( text => text.Contains( "Generated by Metalama to support the code editing experience", StringComparison.Ordinal ) )
            .ToArray();

        Assert.Equal( 2, stubs.Length );

        var resultingCompilation = result.Value.ResultingCompilation.Compilation;

        Assert.DoesNotContain( resultingCompilation.GetDiagnostics( testContext.CancellationToken ), d => d.Id == "CS1587" );

        // The compiler treats the stubs as generated code because of the header. The nullable annotations of the
        // introduced members must not cause CS8669.
        Assert.DoesNotContain( resultingCompilation.GetDiagnostics( testContext.CancellationToken ), d => d.Id == "CS8669" );

        // Negative control: the same stubs without the #nullable directive cause CS8669, so the assertion above is not vacuous.
        var stubTrees = resultingCompilation.SyntaxTrees
            .Where( t => t.ToString().Contains( "Generated by Metalama to support the code editing experience", StringComparison.Ordinal ) )
            .ToArray();

        var stubsWithoutNullableDirective = stubTrees.SelectAsArray(
            t => CSharpSyntaxTree.ParseText(
                string.Join( "\n", t.ToString().Split( '\n' ).Where( line => !line.TrimStart().StartsWith( "#nullable", StringComparison.Ordinal ) ) ),
                (CSharpParseOptions) t.Options,
                t.FilePath ) );

        var compilationWithoutNullableDirective = resultingCompilation
            .RemoveSyntaxTrees( stubTrees )
            .AddSyntaxTrees( stubsWithoutNullableDirective );

        Assert.Contains( compilationWithoutNullableDirective.GetDiagnostics( testContext.CancellationToken ), d => d.Id == "CS8669" );

        var typeInGlobalNamespace = resultingCompilation.GetTypeByMetadataName( "InGlobalNamespace" )!;
        Assert.Empty( typeInGlobalNamespace.GetDocumentationCommentXml( cancellationToken: testContext.CancellationToken ) ?? "" );

        // The header is still emitted, as regular comments.
        Assert.All( stubs, text => Assert.StartsWith( "// <auto-generated>", text, StringComparison.Ordinal ) );
    }

    private const string _aspectThatIntroducesMembersWithReferenceTypes = """
                                                                         using Metalama.Framework.Aspects;

                                                                         class AddMembers : TypeAspect
                                                                         {
                                                                             [Introduce]
                                                                             public string GetText() => "";

                                                                             [Introduce]
                                                                             public void Take( string text ) { }
                                                                         }

                                                                         [AddMembers]
                                                                         public partial class Target
                                                                         {
                                                                             public void Use() => this.Take( null );
                                                                         }
                                                                         """;

    /// <summary>
    /// Checks that the <c>#nullable</c> directive of the header enables the nullable annotation context when the project enables
    /// it, and that the stubs cause no nullable diagnostic that the project would not report on the final code. See
    /// https://github.com/metalama/Metalama/issues/2448.
    /// </summary>
    [Theory]
    [InlineData( NullableContextOptions.Enable, "#nullable enable annotations" )]
    [InlineData( NullableContextOptions.Annotations, "#nullable enable annotations" )]
    [InlineData( NullableContextOptions.Warnings, null )]
    [InlineData( NullableContextOptions.Disable, null )]
    public async Task WpfPrecompile_HeaderPreservesTheNullableContextOfTheProject( NullableContextOptions nullableContextOptions, string? expectedDirective )
    {
        using var testContext = this.CreateTestContext();
        var compilation = testContext.CreateCSharpCompilation( _aspectThatIntroducesMembersWithReferenceTypes, ignoreErrors: true );
        compilation = compilation.WithOptions( compilation.Options.WithNullableContextOptions( nullableContextOptions ) );

        var pipeline = new WpfPrecompileAspectPipeline( testContext.ServiceProvider );
        var diagnostics = new List<Diagnostic>();

        var result = await pipeline.ExecuteAsync( diagnostics.Add, null, compilation, default, testContext.CancellationToken );

        Assert.True( result.IsSuccessful, string.Join( Environment.NewLine, diagnostics ) );

        var resultingCompilation = result.Value.ResultingCompilation.Compilation;

        var stubTree = Assert.Single(
            resultingCompilation.SyntaxTrees,
            t => t.ToString().Contains( "Generated by Metalama to support the code editing experience", StringComparison.Ordinal ) );

        var directives = stubTree.ToString()
            .Split( '\n' )
            .SelectAsArray( line => line.Trim() )
            .Where( line => line.StartsWith( "#nullable", StringComparison.Ordinal ) )
            .ToArray();

        if ( expectedDirective == null )
        {
            Assert.Empty( directives );
        }
        else
        {
            Assert.Equal( [expectedDirective], directives );
        }

        // The stubs must not cause nullable diagnostics that the project would not report on the final code. When both
        // contexts are enabled, the call with a null argument in the user code is reported, as it is on the final code.
        var nullableDiagnostics = resultingCompilation.GetDiagnostics( testContext.CancellationToken )
            .Where( d => d.Id.StartsWith( "CS86", StringComparison.Ordinal ) )
            .Where( d => nullableContextOptions != NullableContextOptions.Enable || d.Location.SourceTree == stubTree )
            .ToArray();

        Assert.Empty( nullableDiagnostics );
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
