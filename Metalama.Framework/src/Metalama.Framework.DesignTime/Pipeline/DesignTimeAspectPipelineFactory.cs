// Copyright (c) 2020-2025 SharpCrafters s.r.o. and contributors.
// SharpCrafters s.r.o. licenses this file to you under either the MIT license or a proprietary license, depending on the repository from which it was obtained.
// Refer to LICENSE.md in the repository root for complete details.

using Metalama.Framework.DesignTime.Extensibility;
using Metalama.Framework.DesignTime.Pipeline.Diff;
using Metalama.Framework.DesignTime.Rpc;
using Metalama.Framework.DesignTime.Services;
using Metalama.Framework.DesignTime.Utilities;
using Metalama.Framework.Engine;
using Metalama.Framework.Engine.CodeModel;
using Metalama.Framework.Engine.Options;
using Metalama.Framework.Engine.Pipeline;
using Metalama.Framework.Engine.Pipeline.DesignTime;
using Metalama.Framework.Engine.Services;
using Metalama.Framework.Engine.Utilities.Diagnostics;
using Metalama.Framework.Engine.Utilities.Threading;
using Metalama.Framework.Project;
using Metalama.Framework.Services;
using Microsoft.CodeAnalysis;
using SharpCrafters.Backstage.Diagnostics;
using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;

// ReSharper disable InconsistentlySynchronizedField
// ReSharper disable ClassWithVirtualMembersNeverInherited.Global

namespace Metalama.Framework.DesignTime.Pipeline;

/// <summary>
/// Caches the <see cref="DesignTimeAspectPipeline"/> (so they can be reused between projects) and the
/// returns produced by <see cref="DesignTimeAspectPipeline"/>. This class is also responsible for invoking
/// cache invalidation methods as appropriate.
/// </summary>
public class DesignTimeAspectPipelineFactory : IDisposable, IAspectPipelineConfigurationProvider
{
    private readonly ConcurrentDictionary<ProjectKey, DesignTimeAspectPipeline> _pipelinesByProjectKey = new();

    private readonly ILogger _logger;

    /// <summary>
    /// The callers that are waiting for the pipeline of a project that does not exist yet, indexed by an arbitrary
    /// identifier so that a caller can remove its own entry when it stops waiting.
    /// </summary>
    /// <remarks>
    /// A queue was used previously, but its entries were completed by enumerating it and were never dequeued, so the
    /// collection grew for the lifetime of the process and an entry that was never completed retained the suspended
    /// state machine of its waiter, and therefore the compilation that waiter had been given. See issue #1793.
    /// </remarks>
    private readonly ConcurrentDictionary<long, TaskCompletionSource<DesignTimeAspectPipeline>> _newPipelineListeners = new();

    private long _nextPipelineListenerId;

    private readonly CancellationToken _globalCancellationToken;
    private readonly IMetalamaProjectClassifier _projectClassifier;
    private readonly AnalysisProcessEventHub? _eventHub;
    private readonly IProjectOptionsFactory _projectOptionsFactory;
    private readonly ITaskRunner _taskRunner;
    private readonly DesignTimeExceptionHandler _exceptionHandler;
    private readonly DesignTimeExtensionManager? _extensionManager;

    /// <summary>
    /// Gets every pipeline of every project.
    /// </summary>
    private IEnumerable<DesignTimeAspectPipeline> AllPipelines => this._pipelinesByProjectKey.Values;

    internal ServiceProvider<IGlobalService> ServiceProvider { get; }

    public DesignTimeAspectPipelineFactory( ServiceProvider<IGlobalService> serviceProvider )
    {
        serviceProvider = serviceProvider.WithServiceConditional( _ => this );

        this._exceptionHandler = serviceProvider.GetRequiredService<DesignTimeExceptionHandler>();
        this._projectClassifier = serviceProvider.GetRequiredService<IMetalamaProjectClassifier>();
        this._projectOptionsFactory = serviceProvider.GetRequiredService<IProjectOptionsFactory>();
        this._taskRunner = serviceProvider.GetRequiredService<ITaskRunner>();
        this._eventHub = serviceProvider.GetService<AnalysisProcessEventHub>();
        this._extensionManager = serviceProvider.GetService<DesignTimeExtensionManager>();
        this._globalCancellationToken = serviceProvider.GetRequiredService<ApplicationExitManager>().Token;

        if ( this._eventHub != null )
        {
            this._eventHub.EditingCompileTimeCodeCompleted += this.OnEditingCompileTimeCodeCompleted;
            this._eventHub.ExternalBuildCompletedEvent.RegisterHandler( this.OnExternalBuildCompletedAsync );
        }

        serviceProvider = serviceProvider.WithService( new ProjectVersionProvider( serviceProvider ) );

        this.ServiceProvider = serviceProvider;
        this._logger = serviceProvider.GetLoggerFactory().GetLogger( "DesignTime" );
    }

#pragma warning disable VSTHRD100
    private async void OnEditingCompileTimeCodeCompleted()
    {
        try
        {
            await this.ResumePipelinesAsync( AsyncExecutionContext.Get(), true, this._globalCancellationToken );
        }
        catch ( Exception e )
        {
            this._exceptionHandler.ReportException( e, this._logger );
        }
    }
#pragma warning restore VSTHRD100

    /// <summary>
    /// Gets the pipeline for a given project, and creates it if necessary.
    /// </summary>
    public DesignTimeAspectPipeline? GetOrCreatePipeline(
        Microsoft.CodeAnalysis.Project project,
        TestableCancellationToken cancellationToken = default )
    {
        var projectKey = ProjectKeyFactory.FromProject( project );

        if ( projectKey == null )
        {
            return null;
        }

        var options = this._projectOptionsFactory.GetProjectOptions( project );

        return this.GetOrCreatePipeline( options, projectKey, project.MetadataReferences.OfType<PortableExecutableReference>(), cancellationToken );
    }

    /// <summary>
    /// Gets the pipeline for a given compilation, and creates it if necessary.
    /// </summary>
    public DesignTimeAspectPipeline? GetOrCreatePipeline(
        IProjectOptions projectOptions,
        Compilation compilation,
        TestableCancellationToken cancellationToken = default )
        => this.GetOrCreatePipeline(
            projectOptions,
            ProjectKeyFactory.FromCompilation( compilation ),
            compilation.References.OfType<PortableExecutableReference>(),
            cancellationToken );

    private DesignTimeAspectPipeline? GetOrCreatePipeline(
        IProjectOptions projectOptions,
        ProjectKey projectKey,
        IEnumerable<PortableExecutableReference> references,
        TestableCancellationToken cancellationToken = default )
    {
        if ( !projectOptions.IsFrameworkEnabled )
        {
            this._logger.Trace?.Log( $"Cannot get a pipeline for project '{projectOptions.AssemblyName}': Metalama is disabled for this project." );

            return null;
        }

        if ( !projectOptions.AreBuildPropertiesAvailable )
        {
            // The pipeline is created when a later compilation of the project carries the MSBuild properties,
            // because TryGetPipeline compares the project options and the absence of a pipeline is not cached.
            this._logger.Warning?.Log(
                $"Cannot get a pipeline for project '{projectKey}': the MSBuild properties of the project are not available to the compiler. "
                + "The GeneratedMSBuildEditorConfig.editorconfig file of the project may be missing." );

            return null;
        }

        this._extensionManager?.OnProjectDiscovered( projectOptions );

        var referencesArray = references.ToImmutableArray();

        if ( this.TryGetPipeline( projectKey, projectOptions, referencesArray, out var pipeline ) )
        {
            return pipeline;
        }

        // We lock the dictionary because the ConcurrentDictionary does not guarantee that the creation delegate
        // is called only once, and we prefer a single instance for the simplicity of debugging.
        lock ( this._pipelinesByProjectKey )
        {
            if ( this.TryGetPipeline( projectKey, projectOptions, referencesArray, out pipeline ) )
            {
                cancellationToken.ThrowIfCancellationRequested();

                return pipeline;
            }

            pipeline = new DesignTimeAspectPipeline( this, projectOptions, projectKey, referencesArray );

            if ( !this._pipelinesByProjectKey.TryAdd( projectKey, pipeline ) )
            {
                throw new AssertionFailedException( $"The pipeline '{projectKey}' has already been created." );
            }

            // The entries are removed by the waiters themselves, in the finally block of GetPipelineAndWaitAsync,
            // because a waiter must also remove its entry when it gives up because its token was cancelled.
            foreach ( var listener in this._newPipelineListeners.Values )
            {
                listener.TrySetResult( pipeline );
            }

            return pipeline;
        }
    }

    /// <summary>
    /// Returns a description of the first property that differs between two sets of project options that are expected
    /// to describe the same project, or <c>null</c> when the two sets are consistent.
    /// </summary>
    /// <remarks>
    /// A property is compared only when both sets define it, because a host is not required to supply any of them. The
    /// target framework and the configuration are compared in addition to the path, because a single project file
    /// produces a distinct compilation for each combination of the three.
    /// </remarks>
    private static string? GetProjectIdentityMismatch( IProjectOptions expected, IProjectOptions actual )
    {
        static string? Compare( string propertyName, string? expectedValue, string? actualValue )
            => expectedValue != null && actualValue != null
               && !string.Equals( expectedValue, actualValue, StringComparison.OrdinalIgnoreCase )
                ? $"the projects have a different {propertyName}, respectively '{expectedValue}' and '{actualValue}'"
                : null;

        return Compare( "path", expected.ProjectPath, actual.ProjectPath )
               ?? Compare( "target framework", expected.TargetFramework, actual.TargetFramework )
               ?? Compare( "configuration", expected.Configuration, actual.Configuration );
    }

    private bool TryGetPipeline(
        ProjectKey projectKey,
        IProjectOptions projectOptions,
        ImmutableArray<PortableExecutableReference> references,
        out DesignTimeAspectPipeline? pipeline )
    {
        if ( this._pipelinesByProjectKey.TryGetValue( projectKey, out pipeline ) )
        {
            var pipelineOptions = pipeline.ServiceProvider.GetRequiredService<IProjectOptions>();

            // A ProjectKey must identify a project. Since Metalama 2026.1 it does, because the MSBuild targets define a
            // METALAMA_PROJECT_<hash> compilation symbol computed from the project path, the target framework, the
            // configuration and the platform, and because ProjectKey hashes that symbol. Two different projects arriving
            // under a single key therefore indicate that the symbol was suppressed or overwritten, that the project was
            // built by a version of Metalama that predates the symbol, or that two projects collided on the hash.
            //
            // The condition is reported rather than worked around. Serving the pipeline of one project to another gives
            // the consumer a compile-time projection that is absent from its own closure, and the resulting failure
            // occurs much later, while a transitive manifest is being serialized. See issue #1749.
            //
            // Unlike WorkspaceProvider.GetProjectAsync and ProjectVersionProvider.GetSingleCompilation, this site is not
            // restricted to keys of projects that reference Metalama. A pipeline exists only for a project that Metalama
            // processes, so a key that reaches this method is always one for which the symbol is defined and uniqueness
            // is therefore guaranteed.
            var mismatch = GetProjectIdentityMismatch( pipelineOptions, projectOptions );

            if ( mismatch != null )
            {
                throw new InvalidOperationException(
                    $"Two different projects have the same Metalama project key '{projectKey}': {mismatch}. A project key must identify "
                    + "a project uniquely. Verify that the METALAMA_PROJECT_* compilation symbol defined by Metalama.Framework.targets "
                    + "is present in both projects and has not been removed by an assignment to the DefineConstants property." );
            }

            static bool ReferencesAreEqual( ImmutableArray<PortableExecutableReference> x, ImmutableArray<PortableExecutableReference> y )
            {
                if ( x.Equals( y ) )
                {
                    return true;
                }

                if ( x.Length != y.Length )
                {
                    return false;
                }

                // Also ensure none of the paths are null, because we cannot reliably compare those.
                return x.Zip( y, ( x, y ) => (x, y) ).All( pair => pair.x.FilePath == pair.y.FilePath && pair.x.FilePath != null );
            }

            if ( projectOptions.Equals( pipelineOptions )
                 && ReferencesAreEqual( references, pipeline.MetadataReferences ) )
            {
                return true;
            }
            else
            {
                if ( this._logger.Trace is { } trace )
                {
                    // Recreating the pipeline over and over is a performance issue, so we log the reason.
                    if ( !projectOptions.Equals( pipelineOptions ) )
                    {
                        trace.Log( $"Recreating pipeline because project options were not equal." );
                    }
                    else
                    {
                        static string Format( ImmutableArray<PortableExecutableReference> references )
                            => string.Join( ", ", references.Select( r => r.FilePath ) );

                        trace.Log(
                            $"Recreating pipeline because references were not equal. Old: {Format( pipeline.MetadataReferences )}. New: {Format( references )}" );
                    }
                }

                this._pipelinesByProjectKey.TryRemove( projectKey, out _ );
                pipeline = null;
            }
        }

        return false;
    }

    internal virtual async ValueTask<FallibleResultWithDiagnostics<DesignTimeAspectPipeline>> GetOrCreatePipelineAsync(
        IProjectVersion projectVersion,
        TestableCancellationToken cancellationToken )
    {
        var projectKey = projectVersion.ProjectKey;

        var workspaceProvider = this.ServiceProvider.GetRequiredService<WorkspaceProvider>();
        var referencedProject = await workspaceProvider.GetProjectAsync( projectKey, cancellationToken );

        if ( referencedProject == null )
        {
            this._logger.Warning?.Log( $"Failed to process the reference to '{projectKey}': cannot get the project from the workspace." );

            return FallibleResultWithDiagnostics<DesignTimeAspectPipeline>.Failed(
                ImmutableArray<Diagnostic>.Empty,
                $"Cannot get the project '{projectKey}' from the workspace" );
        }

        var pipeline = this.GetOrCreatePipeline( referencedProject, cancellationToken );

        if ( pipeline == null )
        {
            this._logger.Warning?.Log( $"Failed to process the reference to '{projectKey}': cannot get a pipeline." );

            return FallibleResultWithDiagnostics<DesignTimeAspectPipeline>.Failed(
                ImmutableArray<Diagnostic>.Empty,
                $"Cannot get the pipeline for project '{projectKey}'." );
        }

        return pipeline;
    }

    internal async ValueTask ResumePipelinesAsync( AsyncExecutionContext executionContext, bool executePipelineNow, CancellationToken cancellationToken )
    {
        Logger.DesignTime.Trace?.Log( "Received ICompileTimeCodeEditingStatusService.OnEditingCompileTimeCodeCompleted." );

        // Resuming all pipelines.
        var tasks = new List<Task>();

        foreach ( var pipeline in this.AllPipelines )
        {
            tasks.Add( pipeline.ResumeAsync( executionContext.Fork(), executePipelineNow, cancellationToken ) );
        }

        await Task.WhenAll( tasks );
    }

    private async Task OnExternalBuildCompletedAsync( ProjectKey projectKey )
    {
        // If a build has started, we have to invalidate the whole cache because we have allowed
        // our cache to become inconsistent when we started to have an outdated pipeline configuration.
        foreach ( var pipeline in this.AllPipelines )
        {
            // We don't do it concurrently because ResetCacheAsync is most likely synchronous.

            await pipeline.ResetCacheAsync( AsyncExecutionContext.Get(), this._globalCancellationToken );
        }

        // In case the event hub got out of sync (which should not happen), we reset its status.
        this._eventHub?.ResetIsEditingCompileTimeCode();
    }

    public bool TryExecute(
        IProjectOptions options,
        Compilation compilation,
        TestableCancellationToken cancellationToken,
        [NotNullWhen( true )] out DesignTimeAspectPipelineResultAndState? compilationResult )
        => this.TryExecute( options, compilation, cancellationToken, out compilationResult, out _ );

    internal bool TryExecute(
        IProjectOptions options,
        Compilation compilation,
        TestableCancellationToken cancellationToken,
        [NotNullWhen( true )] out DesignTimeAspectPipelineResultAndState? compilationResult,
        out ImmutableArray<Diagnostic> diagnostics )
    {
        var result = this._taskRunner.RunSynchronously(
            () => this.ExecuteAsync( options, compilation, AsyncExecutionContext.Get(), cancellationToken ),
            cancellationToken );

        if ( result.IsSuccessful )
        {
            compilationResult = result.Value;
            diagnostics = result.Diagnostics;

            return true;
        }
        else
        {
            compilationResult = null;
            diagnostics = result.Diagnostics;

            return false;
        }
    }

    private Task<FallibleResultWithDiagnostics<DesignTimeAspectPipelineResultAndState>> ExecuteAsync(
        IProjectOptions projectOptions,
        Compilation compilation,
        AsyncExecutionContext executionContext,
        TestableCancellationToken cancellationToken )
    {
        // Force to create the pipeline.
        var designTimePipeline = this.GetOrCreatePipeline( projectOptions, compilation, cancellationToken );

        if ( designTimePipeline == null )
        {
            return Task.FromResult( FallibleResultWithDiagnostics<DesignTimeAspectPipelineResultAndState>.Failed( ImmutableArray<Diagnostic>.Empty ) );
        }

        // Call the execution method that assumes that the pipeline exists or waits for it.
        return this.ExecuteAsync( compilation, executionContext, cancellationToken );
    }

    internal virtual bool TryGetMetalamaVersion( Compilation compilation, [NotNullWhen( true )] out Version? version )
        => this._projectClassifier.TryGetMetalamaVersion( compilation, out version );

    internal Task<FallibleResultWithDiagnostics<DesignTimeAspectPipelineResultAndState>> ExecuteAsync(
        Compilation compilation,
        AsyncExecutionContext executionContext,
        TestableCancellationToken cancellationToken = default )
        => this.ExecuteAsync( compilation, false, executionContext, cancellationToken );

    private async Task<FallibleResultWithDiagnostics<DesignTimeAspectPipelineResultAndState>> ExecuteAsync(
        Compilation compilation,
        bool autoResumePipeline,
        AsyncExecutionContext executionContext,
        TestableCancellationToken cancellationToken = default )
    {
        var pipeline = await this.GetPipelineAndWaitAsync( compilation, cancellationToken );

        if ( pipeline == null )
        {
            return FallibleResultWithDiagnostics<DesignTimeAspectPipelineResultAndState>.Failed( "Cannot get the pipeline." );
        }

        return await pipeline.ExecuteAsync( compilation, autoResumePipeline, executionContext, cancellationToken );
    }

    public virtual void Dispose()
    {
        foreach ( var designTimeAspectPipeline in this.AllPipelines )
        {
            designTimeAspectPipeline.Dispose();
        }

        this._eventHub?.ExternalBuildCompletedEvent.UnregisterHandler( this.OnExternalBuildCompletedAsync );
        this._pipelinesByProjectKey.Clear();
    }

    internal virtual async ValueTask<DesignTimeAspectPipeline?> GetPipelineAndWaitAsync( Compilation compilation, CancellationToken cancellationToken )
    {
        var projectKey = compilation.GetProjectKey();

        DesignTimeAspectPipeline? pipeline;

        while ( !this._pipelinesByProjectKey.TryGetValue( projectKey, out pipeline ) )
        {
            if ( !this.TryGetMetalamaVersion( compilation, out _ ) )
            {
                this._logger.Trace?.Log( "Metalama is not enabled for this project." );

                return null;
            }

            this._logger.Trace?.Log( $"Awaiting for the pipeline '{projectKey}'." );

            // The continuations run asynchronously because the listeners are completed while the lock on
            // _pipelinesByProjectKey is held, and a synchronous continuation would run arbitrary code under that lock.
            var taskCompletionSource = new TaskCompletionSource<DesignTimeAspectPipeline>( TaskCreationOptions.RunContinuationsAsynchronously );

            var listenerId = Interlocked.Increment( ref this._nextPipelineListenerId );

            // The registration covers the whole wait, not only the registration of the listener. It previously
            // covered only the latter, so a cancelled token did not end the wait and the caller was never released.
            // TrySetCanceled is used rather than SetCanceled because the listener may already have been completed by
            // the creation of a pipeline. See issue #1793.
#if NET6_0_OR_GREATER
            await using ( cancellationToken.Register( () => taskCompletionSource.TrySetCanceled( cancellationToken ) ) )
#else
            using ( cancellationToken.Register( () => taskCompletionSource.TrySetCanceled() ) )
#endif
            {
                this._newPipelineListeners[listenerId] = taskCompletionSource;

                try
                {
                    await taskCompletionSource.Task;
                }
                finally
                {
                    this._newPipelineListeners.TryRemove( listenerId, out _ );
                }
            }
        }

        return pipeline;
    }

    public bool TryGetPipeline( ProjectKey projectKey, [NotNullWhen( true )] out DesignTimeAspectPipeline? pipeline )
    {
        if ( !this._pipelinesByProjectKey.TryGetValue( projectKey, out pipeline ) )
        {
            this._logger.Trace?.Log( $"Cannot get the pipeline for project '{projectKey}': it has not been created yet." );

            return false;
        }

        return true;
    }

    async ValueTask<FallibleResultWithDiagnostics<AspectPipelineConfiguration>> IAspectPipelineConfigurationProvider.GetConfigurationAsync(
        PartialCompilation compilation,
        AsyncExecutionContext executionContext,
        TestableCancellationToken cancellationToken )
    {
        var pipeline = await this.GetPipelineAndWaitAsync( compilation.Compilation, cancellationToken );

        if ( pipeline == null )
        {
            return FallibleResultWithDiagnostics<AspectPipelineConfiguration>.Failed( ImmutableArray<Diagnostic>.Empty );
        }

        var configuration = await pipeline.GetConfigurationAsync( compilation, true, executionContext, cancellationToken );

        if ( configuration.IsSuccessful )
        {
            var transitiveAspectManifestProvider = await pipeline.GetDesignTimeProjectVersionAsync(
                compilation.Compilation,
                false,
                executionContext,
                cancellationToken );

            if ( !transitiveAspectManifestProvider.IsSuccessful )
            {
                return transitiveAspectManifestProvider.CastFailure<AspectPipelineConfiguration>();
            }

            configuration = configuration.Value.WithServiceProvider(
                configuration.Value.ServiceProvider.WithService( transitiveAspectManifestProvider.Value ) );
        }

        return configuration;
    }
}