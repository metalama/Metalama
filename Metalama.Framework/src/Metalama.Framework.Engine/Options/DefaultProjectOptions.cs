// Copyright (c) 2020-2025 SharpCrafters s.r.o. and contributors.
// SharpCrafters s.r.o. licenses this file to you under either the MIT license or a proprietary license, depending on the repository from which it was obtained.
// Refer to LICENSE.md in the repository root for complete details.

using Metalama.Framework.Engine.Formatting;
using Metalama.Framework.Engine.Utilities;
using Microsoft.CodeAnalysis.CSharp;
using System;
using System.Collections.Immutable;
using System.IO;

namespace Metalama.Framework.Engine.Options;

/// <summary>
/// A base implementation of <see cref="IProjectOptions"/> that provides default values.
/// </summary>
public class DefaultProjectOptions : IProjectOptions
{
    public int Id { get; } = ProjectOptionsIdGenerator.GetNextId();

    public virtual string? BuildTouchFile => null;

    public virtual string? SourceGeneratorTouchFile => null;

    public virtual string? AssemblyName => null;

    public virtual bool IsFrameworkEnabled => true;

    public virtual bool AreBuildPropertiesAvailable => true;

    public virtual CodeFormattingOptions CodeFormattingOptions => CodeFormattingOptions.Default;

    public virtual bool WriteHtml => false;

    public virtual bool WriteHtmlSymbols => false;

    public virtual bool WriteIntrospectionFile => false;

    public virtual string? IntrospectionFilePath => null;

    public virtual bool FormatCompileTimeCode => false;

    public virtual bool IsUserCodeTrusted => true;

    public virtual string? ProjectPath => null;

    public virtual string? ProjectName
    {
        get
        {
            var path = this.ProjectPath;

            if ( path == null )
            {
                return null;
            }
            else
            {
                return Path.GetFileNameWithoutExtension( path );
            }
        }
    }

    public virtual string? TargetFramework => "net10.0";

    public virtual string? TargetFrameworkMoniker => null;

    public virtual string? AllTargetFrameworks => null;

    public virtual string? Configuration => "Debug";

    public virtual IProjectOptions Apply( IProjectOptions options ) => options;

    public virtual bool TryGetProperty( string name, out string? value )
    {
        value = null;

        return false;
    }

    public virtual bool RemoveCompileTimeOnlyCode => true;

    public virtual bool RequiresCodeCoverageAnnotations => false;

    public virtual bool AllowPreviewLanguageFeatures => false;

    public virtual bool RequireOrderedAspects => false;

    public virtual bool IsConcurrentBuildEnabled => false;

    public virtual ImmutableArray<string> CompileTimePackages => ImmutableArray<string>.Empty;

    public virtual ImmutableArray<TargetedAssemblyReference> CompileTimeAssemblies => ImmutableArray<TargetedAssemblyReference>.Empty;

    public virtual ImmutableArray<string> ProjectReferenceNames => ImmutableArray<string>.Empty;

    public virtual bool RequiresCompilationConstant => false;

    public virtual string? ProjectAssetsFile => null;

    public virtual int? ReferenceAssemblyRestoreTimeout => null;

    public virtual bool IsDesignTimeEnabled => true;

    public virtual string? AdditionalCompilationOutputDirectory => null;

    public virtual bool? WriteLicenseUsageData => null;

    public virtual bool RoslynIsCompileTimeOnly => false;

    public virtual string? CompileTimeTargetFrameworks => null;

    public virtual string? RestoreSources => null;

    public virtual bool? WriteTransformedFiles => false;

    public virtual string? PreviewFilesListPath => null;

    public virtual string? PreviewOutputPath => null;

    public virtual bool IsTest => false;

    public virtual string? AssemblyLocatorHooksDirectory => null;

    public virtual string? AssemblyLocatorBinaryLogDirectory => null;

    public virtual string? TemplateLanguageVersion => null;

    public virtual bool? DebugTransformedCode => null;

    public virtual string? TransformedFilesOutputPath => null;

    public virtual ImmutableArray<string> SourceGeneratorAttributes => ImmutableArray<string>.Empty;

    public virtual ImmutableArray<string> IgnoredWarnings => ImmutableArray<string>.Empty;

    public virtual bool EnforceImmutabilityContract => true;

    public virtual ImmutableArray<string> ImmutableTypes => ImmutableArray<string>.Empty;

    public virtual ImmutableArray<string> ImmutableContractTypes => ImmutableArray<string>.Empty;

    public virtual ImmutableArray<string> DurableTypes => ImmutableArray<string>.Empty;

    public virtual ImmutableArray<string> NonDurableTypes => ImmutableArray<string>.Empty;

    public virtual ImmutableArray<TargetedAssemblyReference> ExtensionAssemblies => ImmutableArray<TargetedAssemblyReference>.Empty;

    public virtual ImmutableArray<TargetedAssemblyReference> DesignTimeExtensionAssemblies => ImmutableArray<TargetedAssemblyReference>.Empty;

    public virtual bool AvoidLockingExtensionAssemblies => false;

    public virtual LanguageVersion LanguageVersion => SupportedCSharpVersions.Latest;

    public virtual string? SdkVersion => null;

    public virtual string? MSBuildBinPath => null;

    public virtual string? AssemblyLocatorSalt => null;

    public virtual bool ValidateRunTimeCode => false;

    public virtual bool VerifyOutputCode => false;

    public virtual CompilationScenario CompilationScenario => CompilationScenario.Default;

    public virtual bool DiagnoseMemoryLeaks => false;

    public virtual DurableRefKind DurableRefKind => DurableRefKind.Default;

    // IProjectOptions is currently not used as a dictionary key, so we can throw here.
    public sealed override int GetHashCode() => throw new NotImplementedException();

    public sealed override bool Equals( object? obj ) => this.Equals( obj as IProjectOptions );

    public virtual bool Equals( IProjectOptions? other ) => ReferenceEquals( this, other );
}