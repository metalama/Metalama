// Copyright (c) 2020-2025 SharpCrafters s.r.o. and contributors.
// SharpCrafters s.r.o. licenses this file to you under either the MIT license or a proprietary license, depending on the repository from which it was obtained.
// Refer to LICENSE.md in the repository root for complete details.

using Metalama.Framework.Engine.Options;
using System.Collections.Generic;
using Xunit;

namespace Metalama.Framework.Tests.UnitTests.Options;

public sealed class MSBuildProjectOptionsTests
{
    [Fact]
    public void EmptySourceGeneratorTouchFile_ReturnsNull()
    {
        // Simulates the scenario where MSBuild provides an empty string for MetalamaSourceGeneratorTouchFile,
        // which happens when the SDK is not resolved and IntermediateOutputPath is empty.
        var source = new DictionaryOptionsSource( new Dictionary<string, string> { [MSBuildPropertyNames.MetalamaSourceGeneratorTouchFile] = "" } );

        var options = new TestableMSBuildProjectOptions( source );

        Assert.Null( options.SourceGeneratorTouchFile );
    }

    /// <summary>
    /// Verifies that the options report missing build properties when the compiler receives no MSBuild property. See issue #2444.
    /// </summary>
    [Fact]
    public void NoProperty_BuildPropertiesAreNotAvailable()
    {
        var options = new TestableMSBuildProjectOptions( new DictionaryOptionsSource( new Dictionary<string, string>() ) );

        Assert.False( options.AreBuildPropertiesAvailable );
    }

    /// <summary>
    /// Verifies that the options report available build properties when the compiler receives the <c>AssemblyName</c> property.
    /// </summary>
    [Fact]
    public void AssemblyName_BuildPropertiesAreAvailable()
    {
        var source = new DictionaryOptionsSource( new Dictionary<string, string> { [MSBuildPropertyNames.AssemblyName] = "MyProject" } );

        var options = new TestableMSBuildProjectOptions( source );

        Assert.True( options.AreBuildPropertiesAvailable );
    }

    [Fact]
    public void EmptyBuildTouchFile_ReturnsNull()
    {
        var source = new DictionaryOptionsSource( new Dictionary<string, string> { [MSBuildPropertyNames.MetalamaBuildTouchFile] = "" } );

        var options = new TestableMSBuildProjectOptions( source );

        Assert.Null( options.BuildTouchFile );
    }

    [Fact]
    public void WhitespaceSourceGeneratorTouchFile_ReturnsNull()
    {
        var source = new DictionaryOptionsSource( new Dictionary<string, string> { [MSBuildPropertyNames.MetalamaSourceGeneratorTouchFile] = "   " } );

        var options = new TestableMSBuildProjectOptions( source );

        Assert.Null( options.SourceGeneratorTouchFile );
    }

    [Fact]
    public void NonEmptySourceGeneratorTouchFile_ReturnsValue()
    {
        const string touchFilePath = @"C:\project\obj\MetalamaSourceGenerator.g.cs";

        var source = new DictionaryOptionsSource( new Dictionary<string, string> { [MSBuildPropertyNames.MetalamaSourceGeneratorTouchFile] = touchFilePath } );

        var options = new TestableMSBuildProjectOptions( source );

        Assert.Equal( touchFilePath, options.SourceGeneratorTouchFile );
    }

    [Fact]
    public void MissingSourceGeneratorTouchFile_ReturnsNull()
    {
        // When IntermediateOutputPath is undefined (e.g. SDK not yet resolved), the targets file skips
        // ExportMetalamaFrameworkProperties and the property is never exposed to the compiler. See #1597.
        var source = new DictionaryOptionsSource( new Dictionary<string, string>() );

        var options = new TestableMSBuildProjectOptions( source );

        Assert.Null( options.SourceGeneratorTouchFile );
        Assert.Null( options.BuildTouchFile );
    }

    [Fact]
    public void CompilationScenario_Unset_ReturnsDefault()
    {
        var options = new TestableMSBuildProjectOptions( new DictionaryOptionsSource( new() ) );

        Assert.Equal( CompilationScenario.Default, options.CompilationScenario );
    }

    [Theory]
    [InlineData( "WpfPrecompile" )]
    [InlineData( "wpfprecompile" )]
    [InlineData( "WPFPRECOMPILE" )]
    public void CompilationScenario_KnownValue_IsParsedCaseInsensitively( string value )
    {
        var source = new DictionaryOptionsSource( new() { [MSBuildPropertyNames.MetalamaCompilationScenario] = value } );
        var options = new TestableMSBuildProjectOptions( source );

        Assert.Equal( CompilationScenario.WpfPrecompile, options.CompilationScenario );
    }

    [Theory]
    [InlineData( "" )]
    [InlineData( "   " )]
    [InlineData( "NotARealValue" )]
    [InlineData( "999" )]
    public void CompilationScenario_InvalidOrEmptyValue_FallsBackToDefault( string value )
    {
        var source = new DictionaryOptionsSource( new() { [MSBuildPropertyNames.MetalamaCompilationScenario] = value } );
        var options = new TestableMSBuildProjectOptions( source );

        Assert.Equal( CompilationScenario.Default, options.CompilationScenario );
    }

    /// <summary>
    /// Verifies that an unset <c>MetalamaDurableRefKind</c> leaves the choice to the execution scenario.
    /// </summary>
    [Fact]
    public void DurableRefKind_Unset_ReturnsDefault()
    {
        var options = new TestableMSBuildProjectOptions( new DictionaryOptionsSource( new() ) );

        Assert.Equal( DurableRefKind.Default, options.DurableRefKind );
    }

    /// <summary>
    /// Verifies that a known <c>MetalamaDurableRefKind</c> value is parsed whatever its casing.
    /// </summary>
    [Theory]
    [InlineData( "SerializedWithoutCache", DurableRefKind.SerializedWithoutCache )]
    [InlineData( "serializedwithoutcache", DurableRefKind.SerializedWithoutCache )]
    [InlineData( "SERIALIZEDWITHOUTCACHE", DurableRefKind.SerializedWithoutCache )]
    [InlineData( "Bound", DurableRefKind.Bound )]
    [InlineData( "Serialized", DurableRefKind.Serialized )]
    public void DurableRefKind_KnownValue_IsParsedCaseInsensitively( string value, DurableRefKind expected )
    {
        var source = new DictionaryOptionsSource( new() { [MSBuildPropertyNames.MetalamaDurableRefKind] = value } );
        var options = new TestableMSBuildProjectOptions( source );

        Assert.Equal( expected, options.DurableRefKind );
    }

    /// <summary>
    /// Verifies that an unrecognized <c>MetalamaDurableRefKind</c> value leaves the choice to the execution scenario
    /// rather than failing the build.
    /// </summary>
    [Theory]
    [InlineData( "" )]
    [InlineData( "   " )]
    [InlineData( "NotARealValue" )]
    [InlineData( "999" )]
    public void DurableRefKind_InvalidOrEmptyValue_FallsBackToDefault( string value )
    {
        var source = new DictionaryOptionsSource( new() { [MSBuildPropertyNames.MetalamaDurableRefKind] = value } );
        var options = new TestableMSBuildProjectOptions( source );

        Assert.Equal( DurableRefKind.Default, options.DurableRefKind );
    }

    [Fact]
    public void IgnoredWarnings_AreSplitAndNormalized()
    {
        // The build joins the identifiers with a comma, but the NoWarn property they come from also accepts a
        // semicolon and white space, and it leaves white space behind where a line break was replaced by a comma.
        var source = new DictionaryOptionsSource(
            new Dictionary<string, string> { [MSBuildPropertyNames.MetalamaIgnoredWarnings] = ",      CS1591,, CA1822 ;1591,   " } );

        var options = new TestableMSBuildProjectOptions( source );

        Assert.Equal( new[] { "CS1591", "CA1822", "CS1591" }, options.IgnoredWarnings );
    }

    [Fact]
    public void IgnoredWarnings_Missing_ReturnsEmpty()
    {
        var source = new DictionaryOptionsSource( new Dictionary<string, string>() );

        var options = new TestableMSBuildProjectOptions( source );

        Assert.Empty( options.IgnoredWarnings );
    }

    [Fact]
    public void ParseIgnoredWarnings_AcceptsTheRawNoWarnOfAProject()
    {
        // The aspect testing framework reads the NoWarn of the test project from an assembly metadata attribute,
        // which carries the property as MSBuild wrote it, therefore with its semicolons and its line breaks, and it
        // parses it with this method so that a test and a production build honour a single syntax. See issue #1948.
        var parsed = MSBuildProjectOptions.ParseIgnoredWarnings( "CS1591,CA1822;1572\r\n    VSTHRD200;" );

        Assert.Equal( new[] { "CS1591", "CA1822", "CS1572", "VSTHRD200" }, parsed );
    }

    [Fact]
    public void ParseIgnoredWarnings_Null_ReturnsEmpty()
    {
        Assert.Empty( MSBuildProjectOptions.ParseIgnoredWarnings( null ) );
    }

    private sealed class TestableMSBuildProjectOptions : MSBuildProjectOptions
    {
        public TestableMSBuildProjectOptions( IProjectOptionsSource source ) : base( source ) { }
    }

    private sealed class DictionaryOptionsSource : IProjectOptionsSource
    {
        private readonly Dictionary<string, string> _values;

        public DictionaryOptionsSource( Dictionary<string, string> values )
        {
            this._values = values;
        }

        public bool TryGetValue( string name, out string? value ) => this._values.TryGetValue( name, out value );

        public IEnumerable<string> PropertyNames => this._values.Keys;
    }
}
