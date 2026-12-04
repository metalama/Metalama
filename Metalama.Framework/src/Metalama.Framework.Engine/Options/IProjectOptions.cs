// Copyright (c) 2020-2025 SharpCrafters s.r.o. and contributors.
// SharpCrafters s.r.o. licenses this file to you under either the MIT license or a proprietary license, depending on the repository from which it was obtained.
// Refer to LICENSE.md in the repository root for complete details.

using Metalama.Framework.Engine.Formatting;
using Metalama.Framework.Services;
using Microsoft.CodeAnalysis.CSharp;
using System;
using System.Collections.Immutable;

namespace Metalama.Framework.Engine.Options;

/// <summary>
/// Exposes project options (typically defined in MSBuild or .editorconfig) in a strongly-typed manner.
/// The production implementation is <see cref="MSBuildProjectOptions"/> but tests can provide their own implementation.
/// </summary>
public interface IProjectOptions : IProjectService, IEquatable<IProjectOptions>
{
    /// <summary>
    /// Gets a unique id of the options in the current process.
    /// It helps checking for equality without keeping too much memory allocated.
    /// </summary>
    int Id { get; }

    /// <summary>
    /// Gets the path to a file that gets touched when the project is built.
    /// </summary>
    string? BuildTouchFile { get; }

    /// <summary>
    /// Gets the path to a file that gets touched when the Roslyn analysis process generates new sources.
    /// </summary>
    string? SourceGeneratorTouchFile { get; }

    string? AssemblyName { get; }

    /// <summary>
    /// Gets a value indicating whether the aspect framework is enabled for the current project. If <c>false</c>,
    /// the project will not be modified. 
    /// </summary>
    bool IsFrameworkEnabled { get; }

    /// <summary>
    /// Gets a value indicating whether the MSBuild properties that Metalama exports to the compiler are available.
    /// </summary>
    /// <remarks>
    /// The value is <c>false</c> when the compiler receives none of the properties defined in
    /// <c>Metalama.CompilerVisibleProperties.props</c>. In the IDE, this happens when the <c>GeneratedMSBuildEditorConfig.editorconfig</c>
    /// file of the project is missing, for instance after the <c>obj</c> directory has been deleted and before the next design-time build.
    /// The project cannot be processed in this state, because the options that it needs, such as the SDK version, are unknown.
    /// </remarks>
    bool AreBuildPropertiesAvailable { get; }

    /// <summary>
    /// Gets a value indicating how the output syntax trees must be formatted.
    /// </summary>
    CodeFormattingOptions CodeFormattingOptions { get; }

    /// <summary>
    /// Gets a value indicating whether HTML files should be written for syntax-highlighted input and transformed
    /// code of all syntax trees in the project.
    /// </summary>
    bool WriteHtml { get; }

    /// <summary>
    /// Gets a value indicating whether the HTML files written when <see cref="WriteHtml"/> is enabled should identify
    /// the symbol declared or referenced by each identifier, so that the code can be made navigable.
    /// </summary>
    bool WriteHtmlSymbols { get; }

    /// <summary>
    /// Gets a value indicating whether the compile-time pipeline must write the introspection file of the project (the
    /// <c>.mlsym</c> file), which the <c>dotnet metalama introspect</c> commands read. It is set by the
    /// <c>MetalamaWriteIntrospectionFile</c> MSBuild property.
    /// </summary>
    bool WriteIntrospectionFile { get; }

    /// <summary>
    /// Gets the full path of the introspection file that is written when <see cref="WriteIntrospectionFile"/> is enabled, or
    /// <c>null</c>. It is set by the <c>MetalamaIntrospectionFile</c> MSBuild property.
    /// </summary>
    string? IntrospectionFilePath { get; }

    /// <summary>
    /// Gets a value indicating whether the compile-time code must be formatted.
    /// </summary>
    bool FormatCompileTimeCode { get; }

    /// <summary>
    /// Gets a value indicating whether the user code processed by Metalama is trusted.
    /// </summary>
    bool IsUserCodeTrusted { get; }

    /// <summary>
    /// Gets the path to the <c>csproj</c> file.
    /// </summary>
    string? ProjectPath { get; }

    /// <summary>
    /// Gets the project file name without extension.
    /// </summary>
    string? ProjectName { get; }

    /// <summary>
    /// Gets the short target framework name, for instance <c>net10.0</c>.
    /// </summary>
    string? TargetFramework { get; }

    /// <summary>
    /// Gets the full target framework moniker, for instance <c>.NETCoreApp,Version=v6.0</c>.
    /// </summary>
    string? TargetFrameworkMoniker { get; }

    /// <summary>
    /// Gets a semicolon-separated list of all target frameworks of the project, for instance <c>net10.0;net472</c>.
    /// When the project targets a single framework, this is the same as <see cref="TargetFramework"/>.
    /// </summary>
    string? AllTargetFrameworks { get; }

    /// <summary>
    /// Gets the build configuration, e.g. <c>Debug</c> or <c>Release</c>.
    /// </summary>
    string? Configuration { get; }

    /// <summary>
    /// Gets a value indicating whether the design time experience is enabled for the project.
    /// </summary>
    bool IsDesignTimeEnabled { get; }

    /// <summary>
    /// Gets a path to a directory that stores additional compilation output files.
    /// </summary>
    string? AdditionalCompilationOutputDirectory { get; }

    /// <summary>
    /// Invoked when project options have been applied globally or contextually,
    /// and are then overridden by options provided by the compiler.
    /// </summary>
    IProjectOptions Apply( IProjectOptions options );

    bool TryGetProperty( string name, out string? value );

    /// <summary>
    /// Gets a value indicating whether the compile-time-only code should be removed from the main compiled assembly.
    /// </summary>
    bool RemoveCompileTimeOnlyCode { get; }

    /// <summary>
    /// Gets a value indicating whether the linker should annotate the code for code coverage.
    /// </summary>
    bool RequiresCodeCoverageAnnotations { get; }

    bool AllowPreviewLanguageFeatures { get; }

    bool RequireOrderedAspects { get; }

    bool IsConcurrentBuildEnabled { get; }

    /// <summary>
    /// Gets the list of packages (given by name only) that should be included in the compile-time project.
    /// </summary>
    ImmutableArray<string> CompileTimePackages { get; }

    /// <summary>
    /// Gets the list of assemblies that should be included in the compile-time project.
    /// </summary>
    ImmutableArray<TargetedAssemblyReference> CompileTimeAssemblies { get; }

    /// <summary>
    /// Gets the assembly names of the references that originate from a <c>ProjectReference</c>, that is, the assembly
    /// names of the other projects of the same solution.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A <c>ProjectReference</c> is a build-time concept. By the time the compiler runs, every reference is a
    /// <c>PortableExecutableReference</c> and the distinction has been lost, therefore this property is supplied by
    /// MSBuild, which has already computed it.
    /// </para>
    /// <para>
    /// The property contains assembly names and not paths, because the consumer compares them against the assembly
    /// identity that it reads from the reference. A path would have to match exactly across two subsystems, and it does
    /// not, because the compiler receives the reference assembly under the <c>obj</c> directory whereas MSBuild holds
    /// the implementation assembly under the <c>bin</c> directory.
    /// </para>
    /// <para>
    /// The property is empty when the information is not available. A consumer must not conclude from an empty value
    /// that the project has no project reference.
    /// </para>
    /// </remarks>
    ImmutableArray<string> ProjectReferenceNames { get; }

    /// <summary>
    /// Gets a value indicating whether this host guarantees that <c>Metalama.Framework.targets</c> has run, and
    /// therefore that the compilation carries the <c>METALAMA_PROJECT_&lt;hash&gt;</c> symbol.
    /// </summary>
    /// <remarks>
    /// <para>
    /// That symbol is what causes a <c>ProjectKey</c> to identify a project instead of a combination of an assembly
    /// name, a target framework and a configuration. Its absence breaks the design-time experience without any visible
    /// symptom, therefore the compile-time pipeline reports <c>LAMA0080</c> when it is missing.
    /// </para>
    /// <para>
    /// Only a host that is driven by MSBuild is able to guarantee the presence of the symbol, which is the reason why
    /// the verification is gated on this property instead of being applied unconditionally. A test harness, a workspace
    /// or an embedding host builds its compilations itself and runs no MSBuild targets. See issue #1749.
    /// </para>
    /// </remarks>
    bool RequiresCompilationConstant { get; }

    /// <summary>
    /// Gets the path to <c>project.assets.json</c>.
    /// </summary>
    string? ProjectAssetsFile { get; }

    /// <summary>
    /// Gets the timeout used when restoring reference assemblies, or <c>null</c> if the default value should be used.
    /// </summary>
    int? ReferenceAssemblyRestoreTimeout { get; }

    /// <summary>
    /// Gets a value indicating whether the json file with license consumption data should be written. If the property
    /// is null, it is considered <c>true</c> in trial mode and <c>false</c> otherwise.
    /// </summary>
    bool? WriteLicenseUsageData { get; }

    /// <summary>
    /// Gets a value indicating whether Roslyn (Microsoft.CodeAnalysis) types are considered compile-time-only.
    /// When set to <c>false</c>, Roslyn types are considered run-time-or-compile-time, which means they can be used in run-time code.
    /// </summary>
    bool RoslynIsCompileTimeOnly { get; }

    /// <summary>
    /// Gets a semicolon-separated list of target frameworks that can be used for compile-time code, e.g. <c>netstandard2.0;net10.0;net48</c>.
    /// </summary>
    string? CompileTimeTargetFrameworks { get; }

    /// <summary>
    /// Gets NuGet sources configured for restoring packages.
    /// </summary>
    string? RestoreSources { get; }

    /// <summary>
    /// Gets the C# language version that's used by templates. Any syntax from higher C# versions is not allowed in template bodies.
    /// </summary>
    string? TemplateLanguageVersion { get; }

    /// <summary>
    /// Gets a value indicating whether the transformed code should be debugged, as opposed to original user code.
    /// </summary>
    bool? DebugTransformedCode { get; }

    /// <summary>
    /// Gets the path to the directory where transformed files should be written.
    /// </summary>
    string? TransformedFilesOutputPath { get; }

    /// <summary>
    /// Gets a value indicating whether transformed files will be written to disk.
    /// </summary>
    bool? WriteTransformedFiles { get; }

    /// <summary>
    /// Gets the path of a file listing, one per line, the source files whose transformed code must be previewed, or <c>null</c>
    /// when the compilation is not a preview. In a preview, the pipeline links, formats and writes only these files, and then
    /// stops the compiler.
    /// </summary>
    string? PreviewFilesListPath { get; }

    /// <summary>
    /// Gets the path of the directory where the previewed files are written.
    /// </summary>
    string? PreviewOutputPath { get; }

    bool IsTest { get; }

    /// <summary>
    /// Gets the path to the directory where the Metalama.AssemblyLocator.Build.props
    /// and/or Metalama.AssemblyLocator.Build.targets files are stored.
    /// </summary>
    string? AssemblyLocatorHooksDirectory { get; }

    /// <summary>
    /// Gets the path of the directory into which the binary log of the nested reference-assembly build is copied
    /// when that build fails, or <c>null</c> to keep the log in the cache directory only.
    /// </summary>
    /// <remarks>
    /// The nested build writes its binary log into the cache directory, which is under the temporary directory of
    /// the machine, and that log is the only artifact from which such a failure can be diagnosed after the fact.
    /// A continuous integration agent that runs the build in a container discards the temporary directory together
    /// with the container, so the log cannot be collected afterwards. This option names a directory that outlives
    /// the build, such as the artifacts directory of a repository, from which the log can be published.
    /// </remarks>
    string? AssemblyLocatorBinaryLogDirectory { get; }

    /// <summary>
    /// Gets names of attribute types that are considered to be affected by source generators.
    /// Partial members marked with these attributes are not eligible for overriding by Metalama aspects.
    /// </summary>
    ImmutableArray<string> SourceGeneratorAttributes { get; }

    /// <summary>
    /// Gets the list of extension assemblies for the current project.
    /// </summary>
    ImmutableArray<TargetedAssemblyReference> ExtensionAssemblies { get; }

    /// <summary>
    /// Gets the list of design-time extension assemblies for the current project.
    /// </summary>
    ImmutableArray<TargetedAssemblyReference> DesignTimeExtensionAssemblies { get; }

    bool AvoidLockingExtensionAssemblies { get; }

    /// <summary>
    /// Gets the language version defined in the project. Can include values like <c>latest</c>.
    /// </summary>
    LanguageVersion LanguageVersion { get; }

    string? SdkVersion { get; }

    /// <summary>
    /// Gets the path to the MSBuild bin directory. This is used to locate msbuild.exe
    /// when building compile-time projects in environments where the .NET SDK is not available
    /// (e.g., old-style .NET Framework projects built with msbuild.exe).
    /// </summary>
    string? MSBuildBinPath { get; }

    /// <summary>
    /// Gets a salt value used to invalidate the AssemblyLocator cache.
    /// This property is primarily intended for testing scenarios where it is necessary to force cache invalidation
    /// without manually clearing cache directories. When set to a non-null value, this salt is incorporated into the cache hash,
    /// allowing tests to force cache misses. This property is not intended for use in production environments.
    /// </summary>
    string? AssemblyLocatorSalt { get; }

    /// <summary>
    /// Gets a value indicating whether run-time code should be validated for references to compile-time-only code.
    /// When <c>false</c> (the default), run-time members are not validated, improving performance.
    /// When <c>true</c>, the validator checks that run-time code does not reference compile-time-only declarations.
    /// </summary>
    bool ValidateRunTimeCode { get; }

    /// <summary>
    /// Gets a value indicating whether generated output code should be verified for syntax correctness.
    /// When <c>true</c>, the output code will be parsed as a syntax tree and checked for errors.
    /// This helps detect issues like missing whitespace that can cause syntax errors.
    /// </summary>
    bool VerifyOutputCode { get; }

    /// <summary>
    /// Gets the kind of compilation Metalama is participating in. Defaults to <see cref="CompilationScenario.Default"/>.
    /// Specific values trigger tailored pipelines (e.g. <see cref="CompilationScenario.WpfPrecompile"/> for the
    /// WPF MarkupCompilePass1 temporary assembly).
    /// </summary>
    CompilationScenario CompilationScenario { get; }

    /// <summary>
    /// Gets a value indicating whether the objects that the fabrics of the project leave behind should be analysed for
    /// references that pin a compilation. The default is <c>false</c>.
    /// </summary>
    /// <remarks>
    /// The analysis walks the object graph of every fabric instance and of everything the fabrics registered, which is
    /// expensive, therefore it runs only when a user who suspects a memory leak asks for it. See
    /// <c>design-time-memory.md</c> for what the analysis reports and why it matters.
    /// </remarks>
    bool DiagnoseMemoryLeaks { get; }

    /// <summary>
    /// Gets the identifiers of the diagnostics that the project suppresses, as set by the <c>NoWarn</c> MSBuild
    /// property.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The compile-time compilation is created by the engine and therefore carries none of the MSBuild settings of
    /// the project. This property makes the suppressions of the project apply to it as well.
    /// </para>
    /// <para>
    /// The suppression matters for a project that uses a language feature whose Roslyn application programming
    /// interface is still marked as experimental. The template compiler rewrites run-time code into calls to the
    /// Roslyn syntax factories, and the factory member of such a feature reports an <c>RSEXPERIMENTAL</c>
    /// diagnostic that the project suppresses for its own compilation. See issue #1948.
    /// </para>
    /// </remarks>
    ImmutableArray<string> IgnoredWarnings { get; }

    /// <summary>
    /// Gets a value indicating whether the immutability rules of compile-time code are enforced, as set by the
    /// <c>MetalamaEnforceImmutabilityContract</c> MSBuild property. The default value is <c>true</c>.
    /// </summary>
    bool EnforceImmutabilityContract { get; }

    /// <summary>
    /// Gets the full metadata names of the types that the project declares immutable with the <c>MetalamaImmutableType</c>
    /// MSBuild item.
    /// </summary>
    ImmutableArray<string> ImmutableTypes { get; }

    /// <summary>
    /// Gets the full metadata names of the base types and interfaces whose implementations must be immutable, as declared
    /// with the <c>MetalamaImmutableContractType</c> MSBuild item.
    /// </summary>
    ImmutableArray<string> ImmutableContractTypes { get; }

    /// <summary>
    /// Gets the full metadata names of the types that the project declares durable with the <c>MetalamaDurableType</c>
    /// MSBuild item.
    /// </summary>
    ImmutableArray<string> DurableTypes { get; }

    /// <summary>
    /// Gets the full metadata names of the types that the project declares not durable with the
    /// <c>MetalamaNonDurableType</c> MSBuild item.
    /// </summary>
    ImmutableArray<string> NonDurableTypes { get; }

    /// <summary>
    /// Gets the kind of durable reference that the project produces. The default value is
    /// <see cref="Options.DurableRefKind.Default"/>, which lets the execution scenario select the representation.
    /// </summary>
    /// <remarks>
    /// Setting this option overrides the selection made by the execution scenario. The test suites use it to exercise
    /// a representation that their own execution scenario would not select. See
    /// <see cref="Options.DurableRefKind"/>.
    /// </remarks>
    DurableRefKind DurableRefKind { get; }
}