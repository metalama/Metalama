// Copyright (c) 2020-2025 SharpCrafters s.r.o. and contributors.
// SharpCrafters s.r.o. licenses this file to you under either the MIT license or a proprietary license, depending on the repository from which it was obtained.
// Refer to LICENSE.md in the repository root for complete details.

using JetBrains.Annotations;
using Metalama.Compiler;
using Metalama.Framework.Engine.Formatting;
using Metalama.Framework.Engine.Utilities;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using System;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Linq;

// ReSharper disable ClassCanBeSealed.Global

namespace Metalama.Framework.Engine.Options;

/// <summary>
/// The production implementation of <see cref="IProjectOptions"/>, based on a <see cref="IProjectOptionsSource"/>
/// reading options passed by MSBuild to the compiler.
/// </summary>
[ExcludeFromCodeCoverage]

// ReSharper disable once InconsistentNaming
public partial class MSBuildProjectOptions : DefaultProjectOptions
{
    /// <summary>
    /// The character that separates the items of a list-valued MSBuild property of Metalama.
    /// </summary>
    private static readonly char[] _defaultListSeparators = [','];

    /// <summary>
    /// The characters that separate the identifiers of the <c>MetalamaIgnoredWarnings</c> MSBuild property. The build
    /// joins them with a comma, and the <c>NoWarn</c> property they come from also accepts a semicolon and white
    /// space, therefore all three are honoured here.
    /// </summary>
    private static readonly char[] _ignoredWarningsSeparators = [';', ',', ' ', '\t', '\r', '\n'];

    private readonly IProjectOptionsSource _source;
    private readonly TransformerOptions _transformerOptions;

    [UsedImplicitly]
    protected MSBuildProjectOptions( IProjectOptionsSource source, TransformerOptions? transformerOptions = null )
    {
        this._source = source;
        this._transformerOptions = transformerOptions ?? TransformerOptions.Default;
    }

    public MSBuildProjectOptions( AnalyzerConfigOptions options, TransformerOptions? transformerOptions = null ) :
        this( new OptionsAdapter( options ), transformerOptions ) { }

    [Memo]
    public override string? BuildTouchFile => this.GetStringOption( MSBuildPropertyNames.MetalamaBuildTouchFile );

    [Memo]
    public override string? SourceGeneratorTouchFile => this.GetStringOption( MSBuildPropertyNames.MetalamaSourceGeneratorTouchFile );

    [Memo]
    public override string? AssemblyName => this.GetStringOption( MSBuildPropertyNames.AssemblyName );

    [Memo]
    public override bool IsFrameworkEnabled
        => this.GetBooleanOption( MSBuildPropertyNames.MetalamaEnabled, true ) && !this.GetBooleanOption( MSBuildPropertyNames.MetalamaCompileTimeProject );

    /// <remarks>
    /// The <c>AssemblyName</c> property is used as the marker because <c>Metalama.CompilerVisibleProperties.props</c> always exports it
    /// and MSBuild always defines it.
    /// </remarks>
    [Memo]
    public override bool AreBuildPropertiesAvailable => this.GetStringOption( MSBuildPropertyNames.AssemblyName ) != null;

    [Memo]
    public override CodeFormattingOptions CodeFormattingOptions => this.GetTextOutputOptionsCore();

    private CodeFormattingOptions GetTextOutputOptionsCore()
    {
        if ( this.PreviewFilesListPath != null )
        {
            // A preview always shows formatted code. Only the previewed files are formatted.
            return CodeFormattingOptions.Formatted;
        }
        else if ( this.WriteTransformedFiles == true || this.DebugTransformedCode == true )
        {
            if ( this.GetBooleanOption( MSBuildPropertyNames.MetalamaFormatOutput ) )
            {
                return CodeFormattingOptions.Formatted;
            }
            else
            {
                return CodeFormattingOptions.Default;
            }
        }
        else
        {
            return CodeFormattingOptions.None;
        }
    }

    [Memo]
    public override bool FormatCompileTimeCode => this.GetBooleanOption( MSBuildPropertyNames.MetalamaFormatCompileTimeCode );

    [Memo]
    public override bool IsUserCodeTrusted => this.GetBooleanOption( MSBuildPropertyNames.MetalamaUserCodeTrusted, true );

    [Memo]
    public override string? ProjectPath => this.GetStringOption( MSBuildPropertyNames.MSBuildProjectFullPath );

    [Memo]
    public override string? TargetFramework => this.GetStringOption( MSBuildPropertyNames.TargetFramework );

    [Memo]
    public override string? TargetFrameworkMoniker => this.GetStringOption( MSBuildPropertyNames.NuGetTargetMoniker );

    [Memo]
    public override string? AllTargetFrameworks => this.GetStringOption( MSBuildPropertyNames.TargetFrameworks ) ?? this.TargetFramework;

    [Memo]
    public override string? Configuration => this.GetStringOption( MSBuildPropertyNames.Configuration );

    [Memo]
    public override bool IsDesignTimeEnabled => this.GetBooleanOption( MSBuildPropertyNames.MetalamaDesignTimeEnabled, true );

    [Memo]
    public override string? AdditionalCompilationOutputDirectory => this.GetStringOption( MSBuildPropertyNames.MetalamaAdditionalCompilationOutputDirectory );

    [Memo]
    public override bool RemoveCompileTimeOnlyCode => this.GetBooleanOption( MSBuildPropertyNames.MetalamaRemoveCompileTimeOnlyCode, true );

    [Memo]
    public override bool AllowPreviewLanguageFeatures => this.GetBooleanOption( MSBuildPropertyNames.MetalamaAllowPreviewLanguageFeatures );

    [Memo]
    public override bool RequireOrderedAspects => this.GetBooleanOption( MSBuildPropertyNames.MetalamaRequireOrderedAspects );

    [Memo]
    public override bool IsConcurrentBuildEnabled => this.GetBooleanOption( MSBuildPropertyNames.MetalamaConcurrentBuildEnabled, true );

    public override bool RequiresCodeCoverageAnnotations => this._transformerOptions.RequiresCodeCoverageAnnotations;

    [Memo]
    public override ImmutableArray<string> CompileTimePackages => this.GetListOption( MSBuildPropertyNames.MetalamaCompileTimePackages );

    [Memo]
    public override ImmutableArray<string> ProjectReferenceNames
        => this.GetListOption( MSBuildPropertyNames.MetalamaProjectReferenceNames );

    /// <summary>
    /// Gets a value indicating that these options come from MSBuild, so <c>Metalama.Framework.targets</c> has run and
    /// the <c>METALAMA_PROJECT_&lt;hash&gt;</c> symbol must be present.
    /// </summary>
    public override bool RequiresCompilationConstant => true;

    [Memo]
    public override string? ProjectAssetsFile => this.GetStringOption( MSBuildPropertyNames.ProjectAssetsFile );

    [Memo]
    public override int? ReferenceAssemblyRestoreTimeout => this.GetNullableInt32Option( MSBuildPropertyNames.MetalamaReferenceAssemblyRestoreTimeout );

    [Memo]
    public override bool WriteHtml => this.PreviewFilesListPath == null && this.GetBooleanOption( MSBuildPropertyNames.MetalamaWriteHtml );

    [Memo]
    public override bool WriteHtmlSymbols => this.GetBooleanOption( MSBuildPropertyNames.MetalamaWriteHtmlSymbols );

    [Memo]
    public override bool WriteIntrospectionFile => this.PreviewFilesListPath == null && this.GetBooleanOption( MSBuildPropertyNames.MetalamaWriteIntrospectionFile );

    [Memo]
    public override string? IntrospectionFilePath => this.GetStringOption( MSBuildPropertyNames.MetalamaIntrospectionFile );

    [Memo]
    public override bool? WriteLicenseUsageData => this.GetNullableBooleanOption( MSBuildPropertyNames.MetalamaWriteLicenseUsageData );

    [Memo]
    public override bool RoslynIsCompileTimeOnly => this.GetBooleanOption( MSBuildPropertyNames.MetalamaRoslynIsCompileTimeOnly );

    [Memo]
    public override string? CompileTimeTargetFrameworks => this.GetStringOption( MSBuildPropertyNames.MetalamaCompileTimeTargetFrameworks );

    [Memo]
    public override string? RestoreSources => this.GetStringOption( MSBuildPropertyNames.MetalamaRestoreSources );

    [Memo]
    public override string? TemplateLanguageVersion => this.GetStringOption( MSBuildPropertyNames.MetalamaTemplateLanguageVersion );

    [Memo]
    public override bool? DebugTransformedCode => this.GetBooleanOption( MSBuildPropertyNames.MetalamaDebugTransformedCode );

    [Memo]
    public override string? TransformedFilesOutputPath => this.GetStringOption( MSBuildPropertyNames.MetalamaCompilerTransformedFilesOutputPath );

    [Memo]
    public override bool? WriteTransformedFiles => this.GetBooleanOption( MSBuildPropertyNames.MetalamaEmitCompilerTransformedFiles );

    [Memo]
    public override string? PreviewFilesListPath => this.GetStringOption( MSBuildPropertyNames.MetalamaPreviewFiles );

    [Memo]
    public override string? PreviewOutputPath => this.GetStringOption( MSBuildPropertyNames.MetalamaPreviewOutputPath );

    [Memo]
    public override string? AssemblyLocatorHooksDirectory => this.GetStringOption( MSBuildPropertyNames.MetalamaAssemblyLocatorHooksDirectory );

    [Memo]
    public override string? AssemblyLocatorBinaryLogDirectory
        => this.GetStringOption( MSBuildPropertyNames.MetalamaAssemblyLocatorBinaryLogDirectory );

    public override LanguageVersion LanguageVersion
    {
        get
        {
            var s = this.GetStringOption( MSBuildPropertyNames.LangVersion );

            if ( !LanguageVersionFacts.TryParse( s, out var version ) )
            {
                // This can happen if the property is set to an invalid value, but also if the IDE runs
                // a lower Roslyn version than the one required by the project. In this case, we return 
                // the latest supported version of the current Metalama build, for the current Roslyn version.
                return SupportedCSharpVersions.Latest;
            }

            return version.MapSpecifiedToEffectiveVersion();
        }
    }

    [Memo]
    public override string? SdkVersion => this.GetSdkVersionCore();

    private string? GetSdkVersionCore() => this.GetStringOption( MSBuildPropertyNames.NETCoreSdkVersion );

    [Memo]
    public override string? MSBuildBinPath => this.GetStringOption( MSBuildPropertyNames.MSBuildBinPath );

    [Memo]
    public override string? AssemblyLocatorSalt => this.GetStringOption( MSBuildPropertyNames.MetalamaAssemblyLocatorSalt );

    [Memo]
    public override bool ValidateRunTimeCode => this.GetBooleanOption( MSBuildPropertyNames.MetalamaValidateRunTimeCode );

    [Memo]
    public override bool VerifyOutputCode => this.GetBooleanOption( MSBuildPropertyNames.MetalamaVerifyOutputCode );

    [Memo]
    public override CompilationScenario CompilationScenario => this.GetEnumOption<CompilationScenario>( MSBuildPropertyNames.MetalamaCompilationScenario );

    [Memo]
    public override bool DiagnoseMemoryLeaks => this.GetBooleanOption( MSBuildPropertyNames.MetalamaDiagnoseMemoryLeaks );

    [Memo]
    public override DurableRefKind DurableRefKind => this.GetEnumOption<DurableRefKind>( MSBuildPropertyNames.MetalamaDurableRefKind );

    [Memo]
    public override ImmutableArray<string> SourceGeneratorAttributes => this.GetListOption( MSBuildPropertyNames.MetalamaSourceGeneratorAttributes );

    public override bool EnforceImmutabilityContract => this.GetBooleanOption( MSBuildPropertyNames.MetalamaEnforceImmutabilityContract, true );

    [Memo]
    public override ImmutableArray<string> ImmutableTypes => this.GetListOption( MSBuildPropertyNames.MetalamaImmutableTypes );

    [Memo]
    public override ImmutableArray<string> ImmutableContractTypes => this.GetListOption( MSBuildPropertyNames.MetalamaImmutableContractTypes );

    [Memo]
    public override ImmutableArray<string> DurableTypes => this.GetListOption( MSBuildPropertyNames.MetalamaDurableTypes );

    [Memo]
    public override ImmutableArray<string> NonDurableTypes => this.GetListOption( MSBuildPropertyNames.MetalamaNonDurableTypes );

    [Memo]
    public override ImmutableArray<string> IgnoredWarnings
        => ParseIgnoredWarnings( this.GetStringOption( MSBuildPropertyNames.MetalamaIgnoredWarnings, string.Empty ) );

    /// <summary>
    /// Parses the value of a <c>NoWarn</c>-like property into the identifiers of the diagnostics that it suppresses.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A bare warning number is prefixed with <c>CS</c>, because the <c>NoWarn</c> property accepts the number of a
    /// C# compiler warning without its prefix, as in <c>1591</c>, whereas the identifier of a diagnostic always
    /// carries the prefix. The C# command line applies the same rule.
    /// </para>
    /// <para>
    /// The <c>nullable</c> alias, which the C# command line expands into every nullable warning, is not expanded,
    /// because the set that it names is internal to Roslyn. The alias is harmless here, because it names warnings
    /// only, and only an error of the compile-time compilation is ever reported.
    /// </para>
    /// <para>
    /// The aspect testing framework parses the value that it reads from the assembly metadata of the test project
    /// with this method, so that a test and a production build honour a single syntax.
    /// </para>
    /// </remarks>
    public static ImmutableArray<string> ParseIgnoredWarnings( string? value )
        => value == null
            ? ImmutableArray<string>.Empty
            : value.Split( _ignoredWarningsSeparators )
                .SelectAsReadOnlyList( id => id.Trim() )
                .Where( id => !string.IsNullOrEmpty( id ) )
                .Select( NormalizeDiagnosticId )
                .ToImmutableArray();

    private static string NormalizeDiagnosticId( string id )
        => int.TryParse( id, NumberStyles.None, CultureInfo.InvariantCulture, out _ ) ? "CS" + id : id;

    public override bool AvoidLockingExtensionAssemblies => this.GetBooleanOption( MSBuildPropertyNames.MetalamaAvoidLockingExtensionAssemblies );

    [Memo]
    public override ImmutableArray<TargetedAssemblyReference> DesignTimeExtensionAssemblies
        => this.GetListOption( MSBuildPropertyNames.MetalamaDesignTimeExtensionAssemblies )
            .Select( TargetedAssemblyReference.ParsePipeSeparatedString )
            .ToImmutableArray();

    [Memo]
    public override ImmutableArray<TargetedAssemblyReference> ExtensionAssemblies
        => this.GetListOption( MSBuildPropertyNames.MetalamaExtensionAssemblies )
            .Select( TargetedAssemblyReference.ParsePipeSeparatedString )
            .ToImmutableArray();

    [Memo]
    public override ImmutableArray<TargetedAssemblyReference> CompileTimeAssemblies
        => this.GetListOption( MSBuildPropertyNames.MetalamaCompileTimeAssemblies )
            .Select( TargetedAssemblyReference.ParsePipeSeparatedString )
            .ToImmutableArray();

    public override bool TryGetProperty( string name, [NotNullWhen( true )] out string? value )
    {
        value = this.GetStringOption( name );

        return value != null;
    }

    private bool GetBooleanOption( string name, bool defaultValue = false )
    {
        if ( this._source.TryGetValue( name, out var flagString ) && bool.TryParse( flagString, out var flagValue ) )
        {
            return flagValue;
        }

        return defaultValue;
    }

    private bool? GetNullableBooleanOption( string name )
    {
        if ( this._source.TryGetValue( name, out var flagString ) && bool.TryParse( flagString, out var flagValue ) )
        {
            return flagValue;
        }

        return null;
    }

    private int? GetNullableInt32Option( string name )
    {
        if ( this._source.TryGetValue( name, out var flagString ) && int.TryParse( flagString, out var value ) )
        {
            return value;
        }

        return null;
    }

    private T GetEnumOption<T>( string name, T defaultValue = default )
        where T : struct, Enum
    {
        if ( this._source.TryGetValue( name, out var s )
             && !string.IsNullOrWhiteSpace( s )
             && Enum.TryParse<T>( s, ignoreCase: true, out var value )
             && Enum.IsDefined( typeof(T), value ) )
        {
            return value;
        }

        return defaultValue;
    }

    [return: NotNullIfNotNull( nameof(defaultValue) )]
    private string? GetStringOption( string name, string? defaultValue = null )
    {
        if ( this._source.TryGetValue( name, out var flagString ) && !string.IsNullOrWhiteSpace( flagString ) )
        {
            return flagString;
        }

        return defaultValue;
    }

    private ImmutableArray<string> GetListOption( string name, char[]? separators = null )
        => this.GetStringOption( name, string.Empty )
            .Split( separators ?? _defaultListSeparators )
            .SelectAsReadOnlyList( p => p.Trim() )
            .Where( p => !string.IsNullOrEmpty( p ) )
            .ToImmutableArray();

    public override bool Equals( IProjectOptions? other )
    {
        if ( other is not MSBuildProjectOptions otherOptions )
        {
            return false;
        }

        if ( ReferenceEquals( this, otherOptions ) )
        {
            return true;
        }

        var propertyNames = this._source.PropertyNames.Union( otherOptions._source.PropertyNames );

        foreach ( var propertyName in propertyNames )
        {
            if ( this.TryGetProperty( propertyName, out var thisProperty ) != otherOptions.TryGetProperty( propertyName, out var otherProperty ) )
            {
                return false;
            }
            else if ( !StringComparer.Ordinal.Equals( thisProperty, otherProperty ) )
            {
                return false;
            }
        }

        return true;
    }
}