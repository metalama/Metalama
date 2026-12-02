// Copyright (c) 2020-2025 SharpCrafters s.r.o. and contributors.
// SharpCrafters s.r.o. licenses this file to you under either the MIT license or a proprietary license, depending on the repository from which it was obtained.
// Refer to LICENSE.md in the repository root for complete details.

using Document = Microsoft.CodeAnalysis.Document;
using JetBrains.Annotations;
using Metalama.Framework.Analyzers.Durability;
using Metalama.Framework.ConfigurationFiles;
using Metalama.Framework.Engine;
using Metalama.Framework.Engine.Diagnostics;
using Metalama.Framework.Engine.Formatting;
using Metalama.Framework.Engine.Pipeline.CompileTime;
using Metalama.Framework.Engine.Pipeline.DesignTime;
using Metalama.Framework.Engine.Services;
using Metalama.Framework.Engine.Utilities;
using Metalama.Framework.Engine.Utilities.Roslyn;
using Metalama.Testing.AspectTesting.Utilities;
using Metalama.Testing.UnitTesting;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using SharpCrafters.Backstage.Configuration;
using SharpCrafters.Backstage.Infrastructure;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

// ReSharper disable MethodHasAsyncOverload

namespace Metalama.Testing.AspectTesting;

/// <summary>
/// An abstract class for all template-base tests.
/// </summary>
internal abstract partial class BaseTestRunner
{
    private static readonly AsyncLocal<bool> _isTestRunning = new();

    /// <summary>
    /// Gets the analyzers that run unless the <see cref="TestOptions.RunAnalyzers"/> option is disabled: every C# analyzer of the
    /// <c>Metalama.Framework.Analyzers</c> assembly.
    /// </summary>
    /// <remarks>
    /// The analyzers are discovered by reflection, so that an analyzer added to the assembly runs without a change to the test
    /// framework. A Roslyn analyzer must not store state that depends on a compilation, so the instances are shared by all tests.
    /// </remarks>
    private static readonly Lazy<ImmutableArray<DiagnosticAnalyzer>> _metalamaAnalyzers = new(
        () => typeof(DurableContractAnalyzer).Assembly.GetTypes()
            .Where(
                t => t is { IsAbstract: false, IsPublic: true }
                     && typeof(DiagnosticAnalyzer).IsAssignableFrom( t )
                     && t.GetCustomAttributes( typeof(DiagnosticAnalyzerAttribute), false )
                         .Cast<DiagnosticAnalyzerAttribute>()
                         .Any( a => a.Languages.Contains( LanguageNames.CSharp ) ) )
            .OrderBy( t => t.FullName, StringComparer.Ordinal )
            .Select( t => (DiagnosticAnalyzer) Activator.CreateInstance( t )! )
            .ToImmutableArray() );

    private readonly GlobalServiceProvider _serviceProvider;
    private readonly TestProjectReferences _references;

    private readonly IFileSystem _fileSystem;
    private readonly TestRunnerOptions _testRunnerOptions;

    private protected BaseTestRunner(
        GlobalServiceProvider serviceProvider,
        string? projectDirectory,
        TestProjectReferences references,
        ITestOutputHelper? logger )
    {
        this._serviceProvider = serviceProvider;
        this._references = references;
        this.ProjectDirectory = projectDirectory;
        this.Logger = logger;
        this._fileSystem = serviceProvider.GetRequiredBackstageService<IFileSystem>();
        this._testRunnerOptions = serviceProvider.GetRequiredBackstageService<IConfigurationManager>().Get<TestRunnerOptions>();
    }

    /// <summary>
    /// Gets the project directory, or <c>null</c> if it is unknown.
    /// </summary>
    [PublicAPI]
    public string? ProjectDirectory { get; }

    protected ITestOutputHelper? Logger { get; }

    /// <summary>
    /// Gets the file system through which the runner reads the expected files and writes the actual files.
    /// </summary>
    private protected IFileSystem FileSystem => this._fileSystem;

    public async Task RunAndAssertAsync( TestInput testInput, MetalamaTestContextOptions testContextOptions, CancellationToken cancellationToken = default )
    {
        CollectibleExecutionContext? collectibleExecutionContext;

        if ( testInput.Options.CheckMemoryLeaks == true )
        {
            collectibleExecutionContext = CollectibleExecutionContext.Open();

            CollectibleExecutionContext.RegisterDisposeAction( () => this.Logger?.WriteLine( "Disposing the CollectibleExecutionContext." ) );
        }
        else
        {
            collectibleExecutionContext = null;
        }

        try
        {
            await this.RunAndAssertCoreAsync( testInput, testContextOptions, cancellationToken );
        }
        finally
        {
            // This is a trick to make the current task, on the heap, stop having a reference to the previous
            // task. This allows TestExecutionContext.Dispose to perform a full GC. Without Task.Yield, we will
            // have references to the objects that are in the scope of the test.
            await Task.Yield();
        }

        // We intentionally do not check memory leaks (which is done by the following line) when we have an unhandled
        // exception here because the exception may hold a reference to the domain context we want to unload.
        collectibleExecutionContext?.Dispose();
    }

    protected virtual TestResult CreateTestResult() => new();

    private async Task RunAndAssertCoreAsync( TestInput testInput, MetalamaTestContextOptions testContextOptions, CancellationToken cancellationToken )
    {
        var originalCulture = CultureInfo.CurrentCulture;

        try
        {
            // Change the culture to invariant to get invariant diagnostic messages.
            CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;

            var transformedOptions = this.GetContextOptions( testContextOptions )
                with
                {
                    ProjectName = testInput.Options.ProjectName ?? testInput.TestName, RunnerServiceProvider = this._serviceProvider
                };

            using var testContext = new MetalamaTestContext( transformedOptions, cancellationToken );
            testContext.TestName = testInput.FullPath;
            testContext.TestOutputWriter = this.Logger;

            using var testResult = this.CreateTestResult();
            await this.RunAsync( testInput, testResult, testContext );
            await this.SaveResultsAsync( testInput, testResult, testContext );
            this.ExecuteAssertions( testInput, testResult );
        }
        catch ( Exception e ) when ( e.GetType().FullName == testInput.Options.ExpectedException
                                     || (e.InnerException?.GetType().FullName is { } innerException
                                         && innerException == testInput.Options.ExpectedException) )
        {
            return;
        }
        finally
        {
            // Restore the culture.
            CultureInfo.CurrentCulture = originalCulture;
        }

        if ( testInput.Options.ExpectedException != null )
        {
            throw new AssertionFailedException( $"The expected exception {testInput.Options.ExpectedException} has not been thrown." );
        }
    }

    protected virtual MetalamaTestContextOptions GetContextOptions( MetalamaTestContextOptions options ) => options;

    public async Task<TestResult> RunAsync(
        TestInput testInput,
        MetalamaTestContext testContext )
    {
        var testResult = this.CreateTestResult();

        try
        {
            await this.RunAsync( testInput, testResult, testContext );
        }
        catch ( Exception e )
        {
            testResult.SetFailed( "Exception during test execution.", e );
        }

        return testResult;
    }

    /// <summary>
    /// Runs a test. The present implementation of this method only prepares an input project and stores it in the <see cref="TestResult"/>.
    /// Derived classes must call this base method and continue with running the test.
    /// </summary>
    /// <param name="testInput"></param>
    /// <param name="testResult">The output object must be created by the caller and passed, so that the caller can get
    ///     a partial object in case of exception.</param>
    /// <param name="testContext"></param>
    protected virtual async Task RunAsync(
        TestInput testInput,
        TestResult testResult,
        MetalamaTestContext testContext )
    {
        if ( testInput.Options.InvalidSourceOptions.Count > 0 )
        {
            throw new InvalidOperationException(
                "Invalid option(s) in source code: " +
                string.Join( ", ", testInput.Options.InvalidSourceOptions ) );
        }

        if ( _isTestRunning.Value )
        {
            throw new InvalidOperationException( "A test is already running." );
        }
        else
        {
            _isTestRunning.Value = true;
        }

        if ( testInput.Options.LaunchDebugger == true )
        {
            Debugger.Launch();
        }

        testResult.TestInput = testInput;
        var testDirectory = Path.GetDirectoryName( testInput.FullPath )!;

        try
        {
            // Create parse options.
            var preprocessorSymbols = testInput.ProjectProperties.PreprocessorSymbols
                .Add( "TESTRUNNER" )
                .Add( "METALAMA" );

            var defaultParseOptions = SupportedCSharpVersions.DefaultParseOptions;
            var mainParseOptions = defaultParseOptions;

            if ( testInput.Options.LanguageVersion != null )
            {
                mainParseOptions = mainParseOptions.WithLanguageVersion( testInput.Options.LanguageVersion.Value );
            }

            if ( testInput.Options.LanguageFeatures.Count > 0 )
            {
                mainParseOptions = mainParseOptions.WithFeatures( testInput.Options.LanguageFeatures );
            }

            mainParseOptions = mainParseOptions.WithPreprocessorSymbols( preprocessorSymbols.AddRange( testInput.Options.DefinedConstants ) );

            var emptyProject = this.CreateProject( testContext, testInput.Options );
            var mainProject = emptyProject.WithParseOptions( mainParseOptions );

            async Task<(Project Project, Document? Document)> AddDocumentAsync(
                Project project,
                CSharpParseOptions parseOptions,
                string fileName,
                string sourceCode,
                bool acceptFileWithoutMember = false,
                bool alwaysRemovePreprocessorDirectives = false )
            {
                if ( fileName.EndsWith( FileExtensions.TransformedCode, StringComparison.OrdinalIgnoreCase ) ||
                     fileName.EndsWith( FileExtensions.IntroducedCode, StringComparison.OrdinalIgnoreCase ) )
                {
                    throw new AssertionFailedException();
                }

                // Note that we don't pass the full path to the Document because it causes call stacks of exceptions to have full paths,
                // which is more difficult to test.
                var parsedSyntaxTree = CSharpSyntaxTree.ParseText( sourceCode, parseOptions, fileName, Encoding.UTF8 );

                // The KeepDisabledCode option is about the source of the test. A file that the test framework adds to
                // the compilation has its directives removed in any case, because SyntaxTreeStructureVerifier
                // re-parses the string of the root of each syntax tree, and that string does not carry the leading
                // trivia of the first token, so the #if directive of such a file would be lost while its #else and
                // #endif would remain.
                var prunedSyntaxRoot =
                    testInput.Options.KeepDisabledCode != true || alwaysRemovePreprocessorDirectives
                        ? new RemovePreprocessorDirectivesRewriter( SyntaxKind.PragmaWarningDirectiveTrivia, SyntaxKind.NullableDirectiveTrivia )
                            .Visit( await parsedSyntaxTree.GetRootAsync() )!
                        : await parsedSyntaxTree.GetRootAsync();

                if ( !acceptFileWithoutMember && prunedSyntaxRoot.IsKind( SyntaxKind.CompilationUnit ) && prunedSyntaxRoot is CompilationUnitSyntax
                    {
                        Members.Count: 0, AttributeLists.Count: 0
                    } )
                {
                    return (project, null);
                }

                var transformedSyntaxRoot = prunedSyntaxRoot;
                var document = project.AddDocument( fileName, transformedSyntaxRoot, filePath: fileName );

                return (document.Project, document);
            }

            // Add the main document.
            var sourceFileName = testInput.TestName + ".cs";
            (mainProject, var mainDocument) = await AddDocumentAsync( mainProject, mainParseOptions, sourceFileName, testInput.SourceCode );

            if ( mainDocument == null )
            {
                // Skip the test.
                return;
            }

            await testResult.AddInputDocumentAsync( mainDocument, testInput.FullPath );

            if ( !string.IsNullOrEmpty( testInput.FullPath ) )
            {
                (var dependencySuccess, mainProject, _) = await AddDependencyProjectAsync( mainProject, testInput.FullPath );

                if ( !dependencySuccess )
                {
                    return;
                }
            }

            // Add additional input documents.

            foreach ( var includedFile in testInput.Options.IncludedFiles.Where( f => !f.EndsWith( ".Dependency.cs", StringComparison.OrdinalIgnoreCase ) ) )
            {
                var includedFullPath = Path.GetFullPath(
                    Path.Combine( testDirectory, includedFile.Replace( '\\', Path.DirectorySeparatorChar ).Replace( '/', Path.DirectorySeparatorChar ) ) );

                var includedText = this._fileSystem.ReadAllText( includedFullPath );

                var includedFileName = Path.GetFileName( includedFullPath );

                (mainProject, var includedDocument) = await AddDocumentAsync( mainProject, mainParseOptions, includedFileName, includedText );

                if ( includedDocument == null )
                {
                    continue;
                }

                (var includedDependencySuccess, mainProject, _) = await AddDependencyProjectAsync( mainProject, includedFileName );

                if ( !includedDependencySuccess )
                {
                    return;
                }

                await testResult.AddInputDocumentAsync( includedDocument, includedFullPath );
            }

            if ( testInput.Options.SkipAddingSystemFiles != true )
            {
                // Add the polyfills.
                mainProject = await AddPolyfillsAsync( mainProject, mainParseOptions );
            }

            mainProject = await AddAdditionalDocumentsAsync( mainProject, mainParseOptions );

            // We are done creating the project.

            var initialCompilation = (await mainProject.GetCompilationAsync())!;

            // Preprocess the entire compilation.

            var preprocessedCompilation = this.PreprocessCompilation( initialCompilation, testResult );

            if ( preprocessedCompilation != initialCompilation )
            {
                // Index documents by their paths.
                var documentIdsByPath = mainProject.Documents.ToDictionary( d => d.FilePath.AssertNotNull(), d => d.Id );

                var updatedSolution = mainProject.Solution;

                foreach ( var updatedSyntaxTree in preprocessedCompilation.SyntaxTrees )
                {
                    var documentId = documentIdsByPath[updatedSyntaxTree.FilePath];

                    updatedSolution = updatedSolution.WithDocumentSyntaxRoot( documentId, await updatedSyntaxTree.GetRootAsync() );
                }

                initialCompilation = preprocessedCompilation;
                mainProject = updatedSolution.GetProject( mainProject.Id ).AssertNotNull();
            }

            ValidateCustomAttributes( initialCompilation );

            testContext.SetMetadataReferences( initialCompilation.References.OfType<PortableExecutableReference>() );

            testResult.InputProject = mainProject;
            testResult.InputCompilation = initialCompilation;
            testResult.MetalamaTestContext = testContext;

            // The analyzers run unless the option is explicitly disabled.
            if ( testInput.Options.RunAnalyzers != false )
            {
                // The analyzers run on the source compilation, as in a build. Their diagnostics refer to the input syntax trees,
                // like the diagnostics of the pipeline, so they are reported to the same bag.
                var analyzerDiagnostics = await GetAnalyzerDiagnosticsAsync( initialCompilation, mainProject.AnalyzerOptions, testContext.CancellationToken );
                testResult.PipelineDiagnostics.Report( analyzerDiagnostics );
            }

            async Task<Project> AddAdditionalDocumentsAsync( Project project, CSharpParseOptions parseOptions )
            {
                if ( this._references.GlobalUsingsFile != null )
                {
                    var path = Path.Combine( testInput.SourceDirectory, this._references.GlobalUsingsFile );

                    if ( this._fileSystem.FileExists( path ) )
                    {
                        var code = this._fileSystem.ReadAllText( path );
                        (project, _) = await AddDocumentAsync( project, parseOptions, "___GlobalUsings.cs", code, true );
                    }
                }

                return project;
            }


            // ReSharper disable once LocalFunctionCanBeMadeStatic
            async Task<Project> AddPolyfillsAsync( Project project, CSharpParseOptions parseOptions )
            {
                // Add the polyfills, that is, the system types that the reference assemblies of the target framework
                // do not declare and that the test requests with the @IncludePolyfill option. The source files are
                // the ones that PostSharp.Engineering ships. See the Polyfills class.
                //
                // EMBED_SYSTEM_TYPES is removed from the preprocessor symbols because it adds the [Embedded]
                // attribute, whose type is declared by the project of a polyfill and not by a test compilation. The
                // other symbols of the test project are kept, so that the condition of each source file answers for
                // the target framework of the test.
                var polyfillParseOptions = parseOptions.WithPreprocessorSymbols(
                    parseOptions.PreprocessorSymbolNames.Where( s => s != "EMBED_SYSTEM_TYPES" ) );

                var polyfillNames = testInput.Options.IncludedPolyfills.AsEnumerable();

#if NETFRAMEWORK
                // .NET Framework does not declare IsExternalInit, which an init accessor requires. Every test receives
                // it, because it declares no member and therefore changes no test that enumerates the members of a
                // type.
                polyfillNames = polyfillNames.Append( "IsExternalInit" );
#endif

                foreach ( var polyfillName in polyfillNames )
                {
                    var polyfillSource = Polyfills.GetSourceOrNull( polyfillName )
                                         ?? throw new InvalidTestOptionException(
                                             $"There is no polyfill named '{polyfillName}'. The available polyfills are: "
                                             + string.Join( ", ", Polyfills.Names.OrderBy( n => n, StringComparer.Ordinal ) )
                                             + "." );

                    // The name of the document begins with an underscore, which is how TestResult recognizes a file
                    // that the test framework adds to the compilation and not a file of the test.
                    (project, _) = await AddDocumentAsync(
                        project,
                        polyfillParseOptions,
                        $"___Polyfill_{polyfillName}.cs",
                        polyfillSource,
                        true,
                        true );
                }

                return project;
            }

            async Task<(bool Success, Project Project, ImmutableArray<MetadataReference> References)> AddDependencyProjectAsync(
                Project baseProject,
                string basePath = "" )
            {
                var dependencyName = Path.GetFileNameWithoutExtension( basePath ) + ".Dependency.cs";
                var dependencyPath = Path.GetFullPath( Path.Combine( testDirectory, dependencyName ) );

                if ( !this._fileSystem.FileExists( dependencyPath ) )
                {
                    return (true, baseProject, ImmutableArray<MetadataReference>.Empty);
                }

                // Add documents to the dependency project.
                var includedText = this._fileSystem.ReadAllText( dependencyPath );

                var dependencyParseOptions = defaultParseOptions
                    .WithPreprocessorSymbols( preprocessorSymbols.AddRange( testInput.Options.DependencyDefinedConstants ) );

                if ( testInput.Options.DependencyLanguageVersion != null )
                {
                    dependencyParseOptions = dependencyParseOptions.WithLanguageVersion( testInput.Options.DependencyLanguageVersion.Value );
                }

                if ( testInput.Options.DependencyLanguageFeatures.Count > 0 )
                {
                    dependencyParseOptions = dependencyParseOptions.WithFeatures( testInput.Options.DependencyLanguageFeatures );
                }

                var dependencyProject = emptyProject.WithParseOptions( dependencyParseOptions );

                if ( testInput.Options.SkipAddingSystemFiles != true )
                {
                    dependencyProject = await AddPolyfillsAsync( dependencyProject, dependencyParseOptions );
                }

                dependencyProject = await AddAdditionalDocumentsAsync( dependencyProject, dependencyParseOptions );

                // Add dependencies recursively.
                (var recursiveSuccess, dependencyProject, var recursiveReferences) = await AddDependencyProjectAsync( dependencyProject, dependencyName );

                if ( !recursiveSuccess )
                {
                    return (false, baseProject, ImmutableArray<MetadataReference>.Empty);
                }

                // Compile the dependency.
                var (dependencyReference, _) =
                    await this.CompileDependencyAsync(
                        includedText,
                        dependencyProject,
                        testResult,
                        testContext );

                if ( dependencyReference == null )
                {
                    return (false, baseProject, ImmutableArray<MetadataReference>.Empty);
                }

                var allReferences = recursiveReferences.Add( dependencyReference );

                return (true, baseProject.AddMetadataReferences( allReferences ), allReferences);
            }
        }
        finally
        {
            _isTestRunning.Value = false;
        }
    }

    /// <summary>
    /// Compiles a dependency using the Metalama pipeline, emits a binary assembly, and returns a reference to it.
    /// </summary>
    private async Task<(MetadataReference? Reference, Project Project)> CompileDependencyAsync(
        string code,
        Project emptyProject,
        TestResult testResult,
        MetalamaTestContext testContext )
    {
        // The assembly name must match the file name otherwise it wont be found by AssemblyLocator.
        var name = "dependency_" + RandomIdGenerator.GenerateId();
        var project = emptyProject.AddDocument( "dependency.cs", code ).Project;

        var serviceProvider =
            (ProjectServiceProvider) testContext.ServiceProvider.Global.Underlying.WithProjectScopedServices(
                testContext.ProjectOptions,
                this._references.MetadataReferences );

        // Transform with Metalama.

        var pipeline = new CompileTimeAspectPipeline( serviceProvider );

        var compilation = (await project.GetCompilationAsync())!.WithAssemblyName( name );

        var pipelineResult = await pipeline.ExecuteAsync(
            testResult.DependencyDiagnostics.Report,
            null,
            compilation,
            default );

        if ( !pipelineResult.IsSuccessful )
        {
            testResult.SetFailed( "Transformation of the dependency failed." );

            return default;
        }

        // Emit the binary assembly.
        var testOptions = serviceProvider.GetRequiredService<TestProjectOptions>();
        var outputPath = Path.Combine( testOptions.BaseDirectory, name + ".dll" );

        var emitResult = pipelineResult.Value.ResultingCompilation.Compilation.Emit(
            outputPath,
            manifestResources: pipelineResult.Value.AdditionalResources.Select( r => r.Resource ) );

        if ( !emitResult.Success )
        {
            testResult.DependencyDiagnostics.Report( emitResult.Diagnostics );
            testResult.SetFailed( "Compilation of the dependency failed." );

            return default;
        }

        return (MetadataReference.CreateFromFile( outputPath ), project);
    }

    /// <summary>
    /// Runs the analyzers of the <c>Metalama.Framework.Analyzers</c> assembly on a compilation and returns their diagnostics.
    /// </summary>
    /// <remarks>
    /// <para>
    /// An exception thrown by an analyzer is reported by Roslyn as an AD0001 diagnostic, which is returned with the other
    /// diagnostics, so that it appears in the test output.
    /// </para>
    /// <para>
    /// The analysis is not concurrent. A concurrent analysis starts worker tasks of its own, which the test runner cannot observe
    /// and which may still run after the test has completed. A sequential analysis starts no such task. The analyzers are fast
    /// enough that a sequential analysis does not increase the duration of a test significantly.
    /// </para>
    /// </remarks>
    private static async Task<ImmutableArray<Diagnostic>> GetAnalyzerDiagnosticsAsync(
        Compilation compilation,
        AnalyzerOptions analyzerOptions,
        CancellationToken cancellationToken )
    {
        var compilationWithAnalyzers = compilation.WithAnalyzers(
            _metalamaAnalyzers.Value,
            new CompilationWithAnalyzersOptions( analyzerOptions, null, concurrentAnalysis: false, logAnalyzerExecutionTime: false ) );

        return await compilationWithAnalyzers.GetAnalyzerDiagnosticsAsync( cancellationToken );
    }

    // Resharper disable once VirtualMemberNeverOverridden.Global
    // Resharper disable once UnusedParameter.Global
    private protected virtual Compilation PreprocessCompilation( Compilation initialCompilation, TestResult testResult ) => initialCompilation;

    private static void ValidateCustomAttributes( Compilation compilation )
    {
        // We want to validate that the custom attributes are properly resolved because unresolved attributes are
        // a frequent source of errors and confusion. In a production execution context, we would get a compilation error, so that would be ok.
        ValidateAttributesVisitor visitor = new( compilation );

        foreach ( var syntaxTree in compilation.SyntaxTrees )
        {
            visitor.Visit( syntaxTree.GetRoot() );
        }
    }

    // Resharper disable once VirtualMemberNeverOverridden.Global
    protected virtual bool CompareTransformedCode => true;

    private protected virtual async Task SaveResultsAsync( TestInput testInput, TestResult testResult, MetalamaTestContext testContext )
    {
        if ( this.ProjectDirectory == null )
        {
            throw new InvalidOperationException( "This method cannot be called when the test path is unknown." );
        }

        if ( !this.CompareTransformedCode )
        {
            return;
        }

        var compareWhitespace = testInput.Options.CompareWhitespace ?? false;

        var sourceDirectory = Path.GetDirectoryName( testInput.FullPath );

        testResult.BuildSyntaxTreesForComparison();

        foreach ( var testSyntaxTree in testResult.SyntaxTrees.Where( t => t.OutputRunTimeSyntaxTreeForComparison != null ) )
        {
            var syntaxTreeForComparison = testSyntaxTree.OutputRunTimeSyntaxTreeForComparison!;
            var isIntroduced = testSyntaxTree.InputPath == null;
            var expectedTransformedExtension = isIntroduced ? FileExtensions.IntroducedCode : FileExtensions.TransformedCode;

            var testFileName = testSyntaxTree.ShortName + expectedTransformedExtension;

            var expectedTransformedPath = Path.Combine(
                sourceDirectory!,
                testFileName );

            var actualTransformedNonNormalizedText = (await syntaxTreeForComparison.GetRootAsync( testContext.CancellationToken )).ToFullString();

            var actualTransformedSourceTextForComparison =
                TestOutputNormalizer.NormalizeTestOutput( actualTransformedNonNormalizedText, compareWhitespace, true );

            var actualTransformedSourceTextForStorage =
                TestOutputNormalizer.NormalizeTestOutput( actualTransformedNonNormalizedText, compareWhitespace, false );

            // If the expectation file does not exist, create it with some placeholder content.
            if ( !this._fileSystem.FileExists( expectedTransformedPath ) )
            {
                // Coverage: ignore

                this._fileSystem.WriteAllText(
                    expectedTransformedPath,
                    "// TODO: Replace this file with the correct transformed code. See the test output for the actual transformed code." );
            }

            // Read expectations from the file.
            var expectedSourceText = this._fileSystem.ReadAllText( expectedTransformedPath );
            var expectedSourceTextForComparison = TestOutputNormalizer.NormalizeTestOutput( expectedSourceText, compareWhitespace, true );

            // Update the file in obj/transformed if it is different.
            var actualTransformedPath = Path.Combine(
                this.ProjectDirectory,
                "obj",
                "transformed",
                testInput.ProjectProperties.TargetFramework,
                Path.GetDirectoryName( testInput.RelativePath ) ?? "",
                testFileName );

            this._fileSystem.CreateDirectory( Path.GetDirectoryName( actualTransformedPath )! );

            var storedTransformedSourceText =
                this._fileSystem.FileExists( actualTransformedPath ) ? this._fileSystem.ReadAllText( actualTransformedPath ) : null;

            // Write the transformed file into the obj directory so that it can be copied by to the test source directory using
            // the `dotnet build /t:AcceptTestOutput` command. We do not override the file if the only difference with the expected file is in
            // ends of lines, because otherwise `dotnet build /t:AcceptTestOutput` command would copy files that differ by EOL only.       
            if ( expectedSourceTextForComparison == actualTransformedSourceTextForComparison )
            {
                if ( TestOutputNormalizer.NormalizeEndOfLines( expectedSourceText )
                     != TestOutputNormalizer.NormalizeEndOfLines( actualTransformedSourceTextForStorage ) )
                {
                    // The test output is correct but it must be formatted.
                    this._fileSystem.WriteAllText( actualTransformedPath, actualTransformedSourceTextForStorage ?? "" );
                }
                else if ( expectedSourceText != storedTransformedSourceText )
                {
                    // Write the exact expected file to the actual file because the only differences are in EOL.
                    this._fileSystem.WriteAllText( actualTransformedPath, expectedSourceText );
                }
            }
            else
            {
                this._fileSystem.WriteAllText( actualTransformedPath, actualTransformedSourceTextForStorage ?? "" );
            }

            if ( this.Logger != null )
            {
                var logger = this.Logger!;
                logger.WriteLine( "Test principal file: " + testInput.FullPath );
                logger.WriteLine( "Expected transformed file: " + expectedTransformedPath );
                logger.WriteLine( "Actual transformed file: " + actualTransformedPath );
                logger.WriteLine( "" );
                logger.WriteLine( "=== ACTUAL TRANSFORMED CODE ===" );
                logger.WriteLine( actualTransformedSourceTextForStorage ?? "" );
                logger.WriteLine( "=====================" );

                // Write all diagnostics to the logger.
                foreach ( var diagnostic in testResult.AllDiagnostics )
                {
                    logger.WriteLine( diagnostic.ToString() );
                }
            }

            testSyntaxTree.SetTransformedSource(
                expectedSourceTextForComparison,
                expectedTransformedPath,
                actualTransformedSourceTextForComparison,
                actualTransformedSourceTextForStorage,
                actualTransformedPath );
        }

        // Handle compiled template output if enabled.
        if ( testInput.Options.WriteCompiledTemplate == true )
        {
            await this.SaveCompiledTemplateResultsAsync( testInput, testResult, testContext, sourceDirectory!, compareWhitespace );
        }
    }

    private async Task SaveCompiledTemplateResultsAsync(
        TestInput testInput,
        TestResult testResult,
        MetalamaTestContext testContext,
        string sourceDirectory,
        bool compareWhitespace )
    {
        foreach ( var testSyntaxTree in testResult.SyntaxTrees.Where( t => t.OutputCompileTimeSyntaxRoot != null ) )
        {
            var compiledTemplateSyntax = testSyntaxTree.OutputCompileTimeSyntaxRoot!;
            var testFileName = testSyntaxTree.ShortName + FileExtensions.CompiledTemplate;

            var expectedCompiledTemplatePath = Path.Combine(
                sourceDirectory,
                testFileName );

            // Format the compiled template using CodeFormatter.
            var project = this.CreateProject( testContext, testInput.Options );

            var document = project.AddDocument(
                testSyntaxTree.OutputCompileTimePath ?? "CompiledTemplate.cs",
                compiledTemplateSyntax,
                filePath: testSyntaxTree.OutputCompileTimePath );

            var codeFormatter = new CodeFormatter();

            var formattedDocument = await codeFormatter.FormatAsync(
                document,
                testResult.CompileTimeCompilationDiagnostics.ToList(),
                reformatAll: true );

            var formattedSyntaxRoot = await formattedDocument.GetSyntaxRootAsync();
            var actualCompiledTemplateNonNormalizedText = formattedSyntaxRoot?.ToFullString() ?? compiledTemplateSyntax.ToFullString();

            var actualCompiledTemplateTextForComparison =
                TestOutputNormalizer.NormalizeTestOutput( actualCompiledTemplateNonNormalizedText, compareWhitespace, true );

            var actualCompiledTemplateTextForStorage =
                TestOutputNormalizer.NormalizeTestOutput( actualCompiledTemplateNonNormalizedText, compareWhitespace, false );

            // If the expectation file does not exist, create it with placeholder content.
            if ( !this._fileSystem.FileExists( expectedCompiledTemplatePath ) )
            {
                this._fileSystem.WriteAllText(
                    expectedCompiledTemplatePath,
                    "// TODO: Replace this file with the correct compiled template. See the test output for the actual compiled template." );
            }

            // Read expectations from the file.
            var expectedCompiledTemplateText = this._fileSystem.ReadAllText( expectedCompiledTemplatePath );
            var expectedCompiledTemplateTextForComparison = TestOutputNormalizer.NormalizeTestOutput( expectedCompiledTemplateText, compareWhitespace, true );

            // Update the file in obj/transformed if it is different.
            var actualCompiledTemplatePath = Path.Combine(
                this.ProjectDirectory!,
                "obj",
                "transformed",
                testInput.ProjectProperties.TargetFramework,
                Path.GetDirectoryName( testInput.RelativePath ) ?? "",
                testFileName );

            this._fileSystem.CreateDirectory( Path.GetDirectoryName( actualCompiledTemplatePath )! );

            var storedCompiledTemplateText =
                this._fileSystem.FileExists( actualCompiledTemplatePath ) ? this._fileSystem.ReadAllText( actualCompiledTemplatePath ) : null;

            if ( expectedCompiledTemplateTextForComparison == actualCompiledTemplateTextForComparison )
            {
                if ( TestOutputNormalizer.NormalizeEndOfLines( expectedCompiledTemplateText )
                     != TestOutputNormalizer.NormalizeEndOfLines( actualCompiledTemplateTextForStorage ) )
                {
                    this._fileSystem.WriteAllText( actualCompiledTemplatePath, actualCompiledTemplateTextForStorage ?? "" );
                }
                else if ( expectedCompiledTemplateText != storedCompiledTemplateText )
                {
                    this._fileSystem.WriteAllText( actualCompiledTemplatePath, expectedCompiledTemplateText );
                }
            }
            else
            {
                this._fileSystem.WriteAllText( actualCompiledTemplatePath, actualCompiledTemplateTextForStorage ?? "" );
            }

            if ( this.Logger != null )
            {
                this.Logger.WriteLine( "Expected compiled template file: " + expectedCompiledTemplatePath );
                this.Logger.WriteLine( "Actual compiled template file: " + actualCompiledTemplatePath );
                this.Logger.WriteLine( "" );
                this.Logger.WriteLine( "=== ACTUAL COMPILED TEMPLATE ===" );
                this.Logger.WriteLine( actualCompiledTemplateTextForStorage ?? "" );
                this.Logger.WriteLine( "=====================" );
            }

            testSyntaxTree.SetCompiledTemplateSource(
                expectedCompiledTemplateTextForComparison,
                expectedCompiledTemplatePath,
                actualCompiledTemplateTextForComparison,
                actualCompiledTemplateTextForStorage,
                actualCompiledTemplatePath );
        }
    }

    protected virtual void ExecuteAssertions( TestInput testInput, TestResult testResult )
    {
        if ( !this.CompareTransformedCode )
        {
            return;
        }

        // Get the diff tool runner from plugins (may be null if DiffEngine package is not referenced).
        var diffToolRunner = testResult.MetalamaTestContext?.DiffToolRunner;

        // Configure max instances if available.
        diffToolRunner?.SetMaxInstances( this._testRunnerOptions.MaxDiffToolInstances );

        var actuallyWrittenFiles = new HashSet<string>( StringComparer.OrdinalIgnoreCase );

        // First run the diff tool on all files so we populate DiffEngineTray for all files before failing.
        var hasDifference = false;

        foreach ( var syntaxTree in testResult.SyntaxTrees )
        {
            if ( syntaxTree.ExpectedTransformedCodeText == null )
            {
                continue;
            }

            hasDifference |= this.CompareFiles(
                syntaxTree.ExpectedTransformedCodeText!,
                syntaxTree.ExpectedTransformedCodePath!,
                syntaxTree.ActualTransformedNormalizedCodeText!,
                syntaxTree.ActualTransformedCodePath!,
                testInput.Options,
                diffToolRunner );

            actuallyWrittenFiles.Add( syntaxTree.ExpectedTransformedCodePath! );
        }

        // Throw exceptions.
        if ( hasDifference )
        {
            foreach ( var syntaxTree in testResult.SyntaxTrees )
            {
                Assert.Equal( syntaxTree.ExpectedTransformedCodeText, syntaxTree.ActualTransformedNormalizedCodeText );
            }
        }

        // Compare compiled template files if enabled.
        if ( testInput.Options.WriteCompiledTemplate == true )
        {
            foreach ( var syntaxTree in testResult.SyntaxTrees )
            {
                if ( syntaxTree.ExpectedCompiledTemplateText == null )
                {
                    continue;
                }

                hasDifference |= this.CompareFiles(
                    syntaxTree.ExpectedCompiledTemplateText!,
                    syntaxTree.ExpectedCompiledTemplatePath!,
                    syntaxTree.ActualCompiledTemplateNormalizedText!,
                    syntaxTree.ActualCompiledTemplatePath!,
                    testInput.Options,
                    diffToolRunner );

                actuallyWrittenFiles.Add( syntaxTree.ExpectedCompiledTemplatePath! );
            }

            // Throw exceptions for compiled template differences.
            if ( hasDifference )
            {
                foreach ( var syntaxTree in testResult.SyntaxTrees )
                {
                    if ( syntaxTree.ExpectedCompiledTemplateText != null )
                    {
                        Assert.Equal( syntaxTree.ExpectedCompiledTemplateText, syntaxTree.ActualCompiledTemplateNormalizedText );
                    }
                }
            }
        }

        // Verify that all expected files have been written.
        var directory = Path.GetDirectoryName( testInput.FullPath )!;

        if ( Directory.Exists( directory ) )
        {
            foreach ( var file in Directory.EnumerateFiles( directory, testInput.TestName + ".*.cs" ) )
            {
                if ( !(file.EndsWith( ".t.cs", StringComparison.Ordinal )
                       || file.EndsWith( ".i.cs", StringComparison.Ordinal )
                       || file.EndsWith( ".ct.cs", StringComparison.Ordinal )) )
                {
                    continue;
                }

                Assert.True( actuallyWrittenFiles.Contains( file ), $"The file '{file}' is expected but was not written." );
            }
        }
        else
        {
            // The directory does not exist in some self-tests of the aspect framework.
        }
    }

    protected bool CompareFiles(
        string expectedText,
        string expectedPath,
        string actualText,
        string actualPath,
        TestOptions testOptions,
        IDiffToolRunner? diffToolRunner )
        => this.CompareFiles( expectedText, expectedPath, actualText, actualPath, diffToolRunner, testOptions.SkipDiffTool == true );

    private bool CompareFiles(
        string expectedText,
        string expectedPath,
        string actualText,
        string actualPath,
        IDiffToolRunner? diffToolRunner,
        bool skipDiffTool )
    {
        var useDiff = this._testRunnerOptions.LaunchDiffTool && diffToolRunner is { IsDisabled: false } && !skipDiffTool;

        if ( expectedText != actualText )
        {
            if ( useDiff )
            {
                diffToolRunner!.Launch( actualPath, expectedPath );
            }

            return true;
        }
        else
        {
            if ( useDiff )
            {
                diffToolRunner!.Kill( actualPath, expectedPath );
            }

            return false;
        }
    }

    /// <summary>
    /// Creates a new project that is used to compile the test source.
    /// </summary>
    /// <returns>A new project instance.</returns>
    [PublicAPI]
    public Project CreateProject( MetalamaTestContext testContext, TestOptions options )
    {
        var compilation = testContext.CreateEmptyCSharpCompilation(
            null,
            this._references.MetadataReferences,
            options.OutputAssemblyType switch
            {
                "Exe" => OutputKind.ConsoleApplication,
                _ => OutputKind.DynamicallyLinkedLibrary
            },
            nullableContextOptions: options.NullabilityDisabled == true ? NullableContextOptions.Disable : NullableContextOptions.Enable );

        const string projectName = "test";

        var workspace1 = new AdhocWorkspace();
        var solution = workspace1.CurrentSolution;

        var project = solution.AddProject( projectName, projectName, LanguageNames.CSharp )
            .WithCompilationOptions( compilation.Options )
            .AddMetadataReferences( compilation.References );

        // Don't add the assembly containing the code to test because it would result in duplicate symbols.

        return project;
    }

    private protected async Task WriteHtmlAsync(
        TestInput testInput,
        TestResult testResult,
        CancellationToken cancellationToken )
    {
        var testContext = testResult.MetalamaTestContext.AssertNotNull();
        var htmlCodeWriter = testContext.CreateHtmlCodeWriter( testContext.ServiceProvider )
                             ?? throw new InvalidOperationException(
                                 "HTML output is requested but Metalama.Extensions.HtmlWriter package is not installed. " +
                                 "Add a reference to Metalama.Extensions.HtmlWriter to use WriteInputHtml/WriteOutputHtml options." );

        var htmlDirectory = Path.Combine(
            this.ProjectDirectory!,
            "obj",
            "html",
            testInput.ProjectProperties.TargetFramework,
            Path.GetDirectoryName( testInput.RelativePath ) ?? "" );

        if ( !this._fileSystem.DirectoryExists( htmlDirectory ) )
        {
            this._fileSystem.CreateDirectory( htmlDirectory );
        }

        // Write each document individually.
        if ( testInput.Options.WriteInputHtml.GetValueOrDefault() || testInput.Options.WriteOutputHtml.GetValueOrDefault() )
        {
            var pipeline = new TestDesignTimeAspectPipeline( testContext.ServiceProvider );
            var inputCompilation = testResult.InputCompilation.AssertNotNull();
            var designTimePipelineResult = await pipeline.ExecuteAsync( inputCompilation );

            var compilationWithDesignTimeTrees =
                inputCompilation
                    .AddSyntaxTrees( designTimePipelineResult.AdditionalSyntaxTrees.Select( x => x.GeneratedSyntaxTree ) );

            foreach ( var syntaxTree in testResult.SyntaxTrees )
            {
                var writeDiff = Path.GetFileName( syntaxTree.FilePath ).Count( c => c == '.' ) == 1;

                await this.WriteHtmlAsync(
                    compilationWithDesignTimeTrees,
                    testResult,
                    syntaxTree,
                    htmlDirectory,
                    htmlCodeWriter,
                    this.GetHtmlCodeWriterOptions( testInput ),
                    writeDiff,
                    designTimePipelineResult.Suppressions,
                    cancellationToken );
            }
        }
    }

    // Resharper disable once VirtualMemberNeverOverridden.Global
    protected virtual HtmlCodeWriterOptions GetHtmlCodeWriterOptions( TestInput testInput )
        => new(
            testInput.ProjectDirectory,
            testInput.ProjectProperties.TargetFramework,
            testInput.Options.AddHtmlTitles.GetValueOrDefault() ) { AddSymbols = testInput.Options.AddHtmlSymbols.GetValueOrDefault() };

    private async Task WriteHtmlAsync(
        Compilation compilationWithDesignTimeTrees,
        TestResult testResult,
        TestSyntaxTree testSyntaxTree,
        string htmlDirectory,
        IHtmlCodeWriter htmlCodeWriter,
        HtmlCodeWriterOptions htmlCodeWriterOptions,
        bool writeDiff,
        ImmutableArray<ScopedSuppression> designTimeSuppressions,
        CancellationToken cancellationToken )
    {
        StreamWriter? inputTextWriter = null;
        StreamWriter? outputTextWriter = null;
        List<Diagnostic>? inputDiagnostics = null;
        List<Diagnostic>? outputDiagnostics = null;

        if ( testResult.TestInput!.Options.WriteInputHtml == true && testSyntaxTree.InputDocument != null )
        {
            testSyntaxTree.HtmlInputPath = Path.Combine(
                htmlDirectory,
                Path.GetFileNameWithoutExtension( testSyntaxTree.InputDocument.FilePath ) + FileExtensions.InputHtml );

            this.Logger?.WriteLine( "HTML of input: " + testSyntaxTree.HtmlInputPath );

            // Several tests can include the same file, so the file may have been written by another test of the run, maybe
            // concurrently. In this case, the HTML is rendered to a null stream, so that the output HTML does not change.
            var isFirstWriter = this._serviceProvider.GetService<TestOutputFileRegistry>()?.TryAdd( testSyntaxTree.HtmlInputPath ) ?? true;

            inputTextWriter = new StreamWriter(
                isFirstWriter ? this._fileSystem.Open( testSyntaxTree.HtmlInputPath, FileMode.Create ) : Stream.Null );

            // We must render the input buffer including all design-time syntax trees and suppressions
            // because it needs to look like what the user sees in the IDE.
            inputDiagnostics =
                compilationWithDesignTimeTrees.GetDiagnostics()
                    .Concat( testResult.PipelineDiagnostics )
                    .Where( d => d.Location.SourceTree?.FilePath == testSyntaxTree.InputSyntaxTree.AssertNotNull().FilePath )
                    .Where( d => testResult.ShouldDiagnosticBeReported( d, designTimeSuppressions ) )
                    .ToList();
        }

        if ( testResult.TestInput.Options.WriteOutputHtml == true && testResult.OutputProject != null )
        {
            var fileName = Path.GetFileNameWithoutExtension( testSyntaxTree.FilePath );

            if ( !fileName.StartsWith( testResult.TestInput.TestName, StringComparison.Ordinal ) )
            {
                fileName = testResult.TestInput.TestName + "." + fileName;
            }

            testSyntaxTree.HtmlOutputPath = Path.Combine(
                htmlDirectory,
                fileName + FileExtensions.TransformedHtml );

            this.Logger?.WriteLine( "HTML of output: " + testSyntaxTree.HtmlOutputPath );

            outputTextWriter = new StreamWriter( this._fileSystem.Open( testSyntaxTree.HtmlOutputPath, FileMode.Create ) );

            // Pipeline diagnostics are excluded here because their source positions reference the input syntax tree,
            // not the output syntax tree. Including them would place squiggles at nonsensical positions in the
            // transformed output HTML. Pipeline diagnostics are already rendered on the input side above.
            outputDiagnostics =
                testResult.OutputCompilationDiagnostics
                    .Where(
                        d => d.Location is { IsInSource: true, SourceTree: not null }
                             && d.Location.SourceTree?.FilePath == testSyntaxTree.InputSyntaxTree?.FilePath )
                    .Where( testResult.ShouldDiagnosticBeReported )
                    .ToList();
        }

        if ( writeDiff && inputTextWriter != null && outputTextWriter != null && testSyntaxTree.InputDocument != null )
        {
            using ( inputTextWriter.IgnoreAsyncDisposable() )
            using ( outputTextWriter.IgnoreAsyncDisposable() )
            {
                await htmlCodeWriter.WriteDiffAsync(
                    testSyntaxTree.InputDocument,
                    testSyntaxTree.OutputDocument.AssertNotNull(),
                    inputTextWriter,
                    outputTextWriter,
                    htmlCodeWriterOptions,
                    inputDiagnostics,
                    outputDiagnostics,
                    cancellationToken );
            }
        }
        else
        {
            if ( inputTextWriter != null && testSyntaxTree.InputDocument != null )
            {
                using ( inputTextWriter.IgnoreAsyncDisposable() )
                {
                    await htmlCodeWriter.WriteAsync(
                        testSyntaxTree.InputDocument,
                        inputTextWriter,
                        htmlCodeWriterOptions,
                        inputDiagnostics!,
                        cancellationToken );
                }
            }

            if ( outputTextWriter != null )
            {
                using ( outputTextWriter.IgnoreAsyncDisposable() )
                {
                    await htmlCodeWriter.WriteAsync(
                        testSyntaxTree.OutputDocument.AssertNotNull(),
                        outputTextWriter,
                        htmlCodeWriterOptions,
                        outputDiagnostics,
                        cancellationToken );
                }
            }
        }
    }

    protected bool VerifyBinaryStream( TestInput testInput, TestResult testResult, MemoryStream stream )
    {
        if ( testInput.Options.AllowCompileTimeDynamicCode.GetValueOrDefault() )
        {
            return true;
        }

        stream.Seek( 0, SeekOrigin.Begin );
        using var peReader = new PEReader( stream, PEStreamOptions.LeaveOpen );
        var metadataReader = peReader.GetMetadataReader();

        foreach ( var typeRefHandle in metadataReader.TypeReferences )
        {
            var typeRef = metadataReader.GetTypeReference( typeRefHandle );
            var ns = metadataReader.GetString( typeRef.Namespace );
            var typeName = metadataReader.GetString( typeRef.Name );

            if ( ns.ContainsOrdinal( "Microsoft.CSharp.RuntimeBinder" ) &&
                 string.Equals( typeName, "CSharpArgumentInfo", StringComparison.Ordinal ) )
            {
                var directory = Path.Combine( this._serviceProvider.GetRequiredService<MetalamaDirectories>().TempDirectory, "InvalidAssemblies" );

                if ( !this._fileSystem.DirectoryExists( directory ) )
                {
                    this._fileSystem.CreateDirectory( directory );
                }

                var diagnosticFile = Path.Combine( directory, RandomIdGenerator.GenerateId() + ".dll" );

                using ( var diagnosticStream = this._fileSystem.Open( diagnosticFile, FileMode.Create ) )
                {
                    stream.Seek( 0, SeekOrigin.Begin );
                    stream.CopyTo( diagnosticStream );
                }

                this.Logger?.WriteLine( "Compiled compile-time assembly: " + diagnosticFile );

                testResult.SetFailed( "The compiled assembly contains dynamic code." );

                return false;
            }
        }

        stream.Seek( 0, SeekOrigin.Begin );

        return true;
    }
}