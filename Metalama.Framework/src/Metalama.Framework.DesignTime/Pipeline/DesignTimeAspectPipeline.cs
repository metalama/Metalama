// Copyright (c) 2020-2025 SharpCrafters s.r.o. and contributors.
// SharpCrafters s.r.o. licenses this file to you under either the MIT license or a proprietary license, depending on the repository from which it was obtained.
// Refer to LICENSE.md in the repository root for complete details.

using Metalama.Framework.Aspects;
using Metalama.Framework.Code;
using Metalama.Framework.DesignTime.Contracts.EntryPoint;
using Metalama.Framework.DesignTime.Contracts.Pipeline;
using Metalama.Framework.DesignTime.Diagnostics;
using Metalama.Framework.DesignTime.Pipeline.Dependencies;
using Metalama.Framework.DesignTime.Pipeline.Diff;
using Metalama.Framework.DesignTime.Rpc;
using Metalama.Framework.DesignTime.Rpc.Notifications;
using Metalama.Framework.DesignTime.Utilities;
using Metalama.Framework.Eligibility;
using Metalama.Framework.Engine;
using Metalama.Framework.Engine.Aspects;
using Metalama.Framework.Engine.CodeModel;
using Metalama.Framework.Engine.CompileTime;
using Metalama.Framework.Engine.Diagnostics;
using Metalama.Framework.Engine.Options;
using Metalama.Framework.Engine.Pipeline;
using Metalama.Framework.Engine.Pipeline.DesignTime;
using Metalama.Framework.Engine.Pipeline.LiveTemplates;
using Metalama.Framework.Engine.SerializableIds;
using Metalama.Framework.Engine.Services;
using Metalama.Framework.Engine.Templating;
using Metalama.Framework.Engine.Utilities;
using Metalama.Framework.Engine.Utilities.Caching;
using Metalama.Framework.Engine.Utilities.Diagnostics;
using Metalama.Framework.Engine.Utilities.Roslyn;
using Metalama.Framework.Engine.Utilities.Threading;
using Metalama.Framework.Services;
using SharpCrafters.Backstage.Telemetry;
using SharpCrafters.Common.Testing.Hooks;
using Microsoft.CodeAnalysis;
using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;

namespace Metalama.Framework.DesignTime.Pipeline;

/// <summary>
/// The design-time implementation of <see cref="AspectPipeline"/>.
/// </summary>
/// Must be public because of testing.
public sealed partial class DesignTimeAspectPipeline : BaseDesignTimeAspectPipeline
{
    private static readonly string _sourceGeneratorAssemblyName = typeof(DesignTimeAspectPipelineFactory).Assembly.GetName().Name.AssertNotNull();

    private readonly WeakCache<Compilation, FallibleResultWithDiagnostics<DesignTimeAspectPipelineResultAndState>> _compilationResultCache = new();
    private readonly RecursiveFileSystemWatcher? _fileSystemWatcher;
    private readonly ConcurrentQueue<Func<AsyncExecutionContext, ValueTask>> _jobQueue = new();
    private readonly IDesignTimeAspectPipelineObserver? _observer;
    private readonly SemaphoreSlim _sync = new( 1, 1 );
    private readonly IDesignTimeEntryPointConsumer? _entryPointConsumer;
    private readonly AnalysisProcessEventHub? _eventHub;

    /// <summary>
    /// The optional test synchronization service. It is never registered in production, in which case every
    /// synchronization point is skipped.
    /// </summary>
    private readonly ITestSynchronizationProvider? _testSyncProvider;
    private readonly DesignTimeAspectPipelineFactory _pipelineFactory;
    private readonly ITaskRunner _taskRunner;
    private readonly ProjectVersionProvider _projectVersionProvider;
    private readonly IUserDiagnosticRegistrationService? _userDiagnosticsRegistrationService;
    private readonly DesignTimeExceptionHandler _exceptionHandler;
    private readonly CancellationToken _applicationExitingToken;

    /// <summary>
    /// Cancelled when the pipeline is disposed, or when the application exits. The asynchronous operations of the
    /// pipeline observe this token, so that an operation that is still in flight when the pipeline is disposed ends
    /// with an <see cref="OperationCanceledException"/> instead of failing on a resource of the disposed pipeline.
    /// See #2085.
    /// </summary>
    private readonly CancellationTokenSource _disposeCancellationTokenSource;

    /// <inheritdoc cref="_disposeCancellationTokenSource"/>
    private readonly CancellationToken _disposeCancellationToken;

    /// <summary>
    /// Zero until <see cref="Dispose(bool)"/> runs, then one. The factory and the tests may dispose a pipeline more
    /// than once.
    /// </summary>
    private int _isDisposed;

    private bool _mustProcessQueue;

    // This field should not be changed directly, but only through the SetState method.
    private PipelineState _currentState;

    // The pipeline result and the failure flag of _currentState, published as one reference so that a reader that does not
    // hold the lock reads both values from the same state. PipelineState is a struct of several fields, so a copy of
    // _currentState can be torn. This field is changed only by SetState.
    private volatile ResultAndFailure _resultAndFailure;

    private ulong _aspectClassesHashCode;
    private ulong _aspectInstancesHashCode;

    private int _pipelineExecutionCount;

    internal ProjectKey ProjectKey { get; }

    /// <summary>
    /// Gets the telemetry context of the project, or <see langword="null"/> when the telemetry service is not available.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The context is opened once, when the pipeline is created, for the directory of the project. The
    /// <see cref="DesignTimeAspectPipelineFactory"/> creates a new pipeline when the options of the project change, so a new
    /// context is opened when the project directory changes. This is the equivalent of the context that the compiler opens for
    /// each project. See #2421.
    /// </para>
    /// <para>
    /// The context is registered untyped in the service provider of the project, because it is a type of Backstage and not a
    /// service of the engine, and it is registered in the <see cref="DesignTimeExceptionHandler"/>, which reports the exceptions
    /// of the project to it. The context references no compilation, so the pipeline can hold it.
    /// </para>
    /// </remarks>
    internal ITelemetryContext? TelemetryContext { get; }

    /// <summary>
    /// Gets the number of times the pipeline has been executed. Useful for testing purposes.
    /// </summary>
    internal int PipelineExecutionCount => this._pipelineExecutionCount;

    // ReSharper disable once InconsistentlySynchronizedField
    internal DesignTimeAspectPipelineStatus Status => this._currentState.Status;

    internal DependencyGraph Dependencies => this._currentState.Dependencies;

    internal ImmutableArray<PortableExecutableReference> MetadataReferences { get; }

    internal DesignTimeAspectPipeline(
        DesignTimeAspectPipelineFactory pipelineFactory,
        IProjectOptions projectOptions,
        ProjectKey projectKey,
        ImmutableArray<PortableExecutableReference> metadataReferences )
        : base( GetServiceProvider( pipelineFactory.ServiceProvider, projectOptions, metadataReferences ) )
    {
        this.ProjectKey = projectKey;
        this.TelemetryContext = (ITelemetryContext?) this.ServiceProvider.Underlying.GetService( typeof(ITelemetryContext) );
        this.MetadataReferences = metadataReferences;
        this._pipelineFactory = pipelineFactory;
        this._entryPointConsumer = (IDesignTimeEntryPointConsumer?) this.ServiceProvider.Global.Underlying.GetService( typeof(IDesignTimeEntryPointConsumer) );
        this._projectVersionProvider = this.ServiceProvider.Global.GetRequiredService<ProjectVersionProvider>();
        this._observer = this.ServiceProvider.GetService<IDesignTimeAspectPipelineObserver>();
        this._eventHub = this.ServiceProvider.Global.GetService<AnalysisProcessEventHub>();
        this._exceptionHandler = this.ServiceProvider.Global.GetRequiredService<DesignTimeExceptionHandler>();

        if ( this.TelemetryContext != null )
        {
            this._exceptionHandler.RegisterProjectTelemetryContext( projectKey, this.TelemetryContext );
        }
        this._applicationExitingToken = this.ServiceProvider.Global.GetRequiredService<ApplicationExitManager>().Token;
        this._disposeCancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource( this._applicationExitingToken );
        this._disposeCancellationToken = this._disposeCancellationTokenSource.Token;
        this._testSyncProvider = this.ServiceProvider.Global.Underlying.GetService( typeof(ITestSynchronizationProvider) ) as ITestSynchronizationProvider;

        if ( this._eventHub != null )
        {
            this._eventHub.CompilationResultChangedEvent.RegisterHandler( this.OnOtherPipelineCompilationResultChanged );
            this._eventHub.PipelineStatusChangedEvent.RegisterHandler( this.OnOtherPipelineStatusChangedAsync );
        }

        this._taskRunner = this.ServiceProvider.Global.GetRequiredService<ITaskRunner>();
        this._userDiagnosticsRegistrationService = this.ServiceProvider.Global.GetService<IUserDiagnosticRegistrationService>();

        if ( this._userDiagnosticsRegistrationService == null )
        {
            this.Logger.Warning?.Log( "Cannot get a UserDiagnosticRegistrationService." );
        }

        this._currentState = new PipelineState( this );
        this._resultAndFailure = new ResultAndFailure( this._currentState.PipelineResult, this._currentState.IsFailed );

        // The design-time pipeline contains project-scoped services for performance reasons: the pipeline may be called several
        // times with the same compilation.

        if ( string.IsNullOrEmpty( this.ProjectOptions.BuildTouchFile ) )
        {
            return;
        }

        this.Logger.Trace?.Log( $"BuildTouchFile={this.ProjectOptions.BuildTouchFile}" );

        // Initialize FileSystemWatcher.
        var watchedFilter = Path.GetFileName( this.ProjectOptions.BuildTouchFile ).AssertNotNull();
        var watchedDirectory = Path.GetDirectoryName( this.ProjectOptions.BuildTouchFile );

        if ( watchedDirectory != null )
        {
            this._fileSystemWatcher = new RecursiveFileSystemWatcher(
                watchedDirectory,
                watchedFilter,
                e => this._exceptionHandler.ReportException( e, this.ProjectKey, this.ProjectOptions, this.Logger ) );

            this._fileSystemWatcher.Changed += this.OnTouchFileChanged;
            this._fileSystemWatcher.EnableRaisingEvents = true;
        }
    }

    private void OnOtherPipelineCompilationResultChanged( CompilationResultChangedEventData data )
    {
        if ( this.Status != DesignTimeAspectPipelineStatus.Ready )
        {
            return;
        }

        var dependencies = this._currentState.Dependencies;

        if ( dependencies.IsUninitialized )
        {
            return;
        }

        if ( !dependencies.DependenciesByMasterProject.TryGetValue( data.ProjectKey, out var dependenciesInThisProject ) )
        {
            return;
        }

        this.Logger.Trace?.Log( $"Processing change notification from dependent project '{data.ProjectKey}'." );

        if ( !data.IsPartialCompilation || data.SyntaxTreePaths.Any( p => dependenciesInThisProject.DependenciesByMasterDocumentKey.ContainsKey( DocumentKey.FromPath( p ) ) ) )
        {
            this.Logger.Trace?.Log( $"Processing change notification from dependent project '{data.ProjectKey}': the current project may be affected." );
            this._eventHub?.OnProjectDirty( this.ProjectKey );
        }
        else
        {
            this.Logger.Trace?.Log( $"Processing change notification from dependent project '{data.ProjectKey}': the current project is not affected." );
        }
    }

    private Task OnOtherPipelineStatusChangedAsync( DesignTimePipelineStatusChangedEventArgs arg )
        => this.OnOtherPipelineStatusChangedAsync( AsyncExecutionContext.Get( $"{this.ProjectKey}:PipelineStatusChangedEvent" ), arg );

    private async Task OnOtherPipelineStatusChangedAsync( AsyncExecutionContext executionContext, DesignTimePipelineStatusChangedEventArgs args )
    {
        if ( this._currentState.ProjectVersion?.ReferencedProjectVersions.ContainsKey( args.Pipeline.ProjectKey ) == true )
        {
            if ( args.IsPausing && this.Status != DesignTimeAspectPipelineStatus.Paused )
            {
                this.Logger.Trace?.Log( $"Pausing '{this.ProjectKey}' because the dependent project '{args.Pipeline.ProjectKey}' has paused." );

                await this.ExecuteIfLockAvailableOrEnqueueAsync( context => this.SetStateAsync( this._currentState.Pause(), context ), executionContext );
            }
            else if ( args.IsResuming && this.Status != DesignTimeAspectPipelineStatus.Default )
            {
                this.Logger.Trace?.Log( $"Resuming '{this.ProjectKey}' because the dependent project '{args.Pipeline.ProjectKey}' has resumed." );
                await this.ExecuteIfLockAvailableOrEnqueueAsync( this.ResumeCoreAsync, executionContext );
            }
        }
    }

    private static ServiceProvider<IProjectService> GetServiceProvider(
        ServiceProvider<IGlobalService> serviceProvider,
        IProjectOptions projectOptions,
        ImmutableArray<PortableExecutableReference> metadataReferences )
    {
        var projectServiceProvider = serviceProvider.WithProjectScopedServices( projectOptions, metadataReferences );

        // Open the telemetry context of the project before any work, as the compiler does, and expose it untyped, because it
        // is a type of Backstage and not a service of the engine. See #2421.
        var telemetryContext = serviceProvider.GetService<DesignTimeExceptionHandler>().AssertNotNull().OpenProjectTelemetryContext( projectOptions );

        if ( telemetryContext != null )
        {
            projectServiceProvider = projectServiceProvider.WithUntypedService( typeof(ITelemetryContext), telemetryContext );
        }

        return projectServiceProvider;
    }

    private async ValueTask SetStateAsync( PipelineState state, AsyncExecutionContext executionContext )
    {
#if DEBUG
        executionContext.RequireObject( this );
#endif

        var oldStatus = this._currentState.Status;
        var oldResultAndFailure = this._resultAndFailure;

        this._currentState = state;

        if ( !ReferenceEquals( oldResultAndFailure.Result, state.PipelineResult ) || oldResultAndFailure.IsFailed != state.IsFailed )
        {
            this._resultAndFailure = new ResultAndFailure( state.PipelineResult, state.IsFailed );
        }

        if ( oldResultAndFailure.IsFailed != state.IsFailed && this._eventHub != null )
        {
            // The failure of the pipeline concerns every document of the project, and it is not always followed by the
            // notification of an execution. The notification therefore covers the whole project. See #2453.
            this._eventHub.PublishCompilationResultChangedNotification( new CompilationResultChangedEventData( this.ProjectKey, false, default ) );
        }

        if ( oldStatus != state.Status && this._eventHub != null )
        {
            await this._eventHub.OnPipelineStatusChangedEventAsync( new DesignTimePipelineStatusChangedEventArgs( this, oldStatus, state.Status ) );
        }

        // Recomputing configuration when compile-time code changes goes old -> invalid -> new.
        // We want to ignore the intermediate invalid state here.
        var newAspectClassesHashCode = state.Configuration is { IsSuccessful: true } configuration
            ? configuration.Value.AspectClassesHashCode ^ HashUtilities.HashStrings( configuration.Value.FabricTypeNames )
            : 0;

        if ( newAspectClassesHashCode != 0 && this._aspectClassesHashCode != newAspectClassesHashCode )
        {
            this._aspectClassesHashCode = newAspectClassesHashCode;
            this._eventHub?.OnAspectClassesChanged( this.ProjectKey );
        }

        var newAspectInstancesHashCode = state.PipelineResult.AspectInstancesHashCode;

        if ( newAspectInstancesHashCode != 0 && this._aspectInstancesHashCode != newAspectInstancesHashCode )
        {
            this._aspectInstancesHashCode = newAspectInstancesHashCode;
            this._eventHub?.OnAspectInstancesChanged( this.ProjectKey );
        }
    }

    // It's ok if we return an obsolete project in the use cases of this property.
    internal IReadOnlyCollection<IAspectClass>? AspectClasses
    {
        get
        {
            if ( this._currentState.Configuration is not { IsSuccessful: true } )
            {
                return null;
            }

            return this._currentState.Configuration.Value.Value.AspectClasses;
        }
    }

    internal ImmutableArray<string>? Fabrics
    {
        get
        {
            if ( this._currentState.Configuration is not { IsSuccessful: true } )
            {
                return null;
            }

            return this._currentState.Configuration.Value.Value.FabricTypeNames;
        }
    }

    // The configuration of an already-configured pipeline, exposed so that a downstream pipeline's
    // CompileTimeProjectRepository.Builder can reuse this pipeline's CompileTimeProject (issue #1611)
    // instead of recursively building a second physical projection of the same logical upstream.
    // Returns null if the pipeline has not been configured yet or configuration was unsuccessful.
    // Atomic single-read of _currentState.Configuration: SetStateAsync may reassign _currentState
    // concurrently with this getter, so we must not read the field twice (a "successful" check on
    // the first read could be invalidated by a reassignment before the second read).
    internal AspectPipelineConfiguration? CurrentConfiguration
        => this._currentState.Configuration is { IsSuccessful: true } configuration
            ? configuration.Value
            : null;

#pragma warning disable VSTHRD100
    private async void OnTouchFileChanged( object sender, FileSystemEventArgs e )
    {
        if ( this.Status != DesignTimeAspectPipelineStatus.Paused )
        {
            return;
        }

        try
        {
            // There was an external build. Touch the files to re-run the analyzer.
            this.Logger.Trace?.Log( $"Detected an external build for project '{this.ProjectKey}'." );

            await this.ResumeAsync( AsyncExecutionContext.Get(), false, this._disposeCancellationToken );

            // Raise the event.
            if ( this._eventHub != null )
            {
                await this._eventHub.OnExternalBuildCompletedEventAsync( this.ProjectKey );
            }
        }
        catch ( OperationCanceledException ) when ( this._disposeCancellationToken.IsCancellationRequested )
        {
            // The pipeline was disposed, or the application is exiting, while the build was being processed.
            this.Logger.Trace?.Log( $"The processing of the external build for project '{this.ProjectKey}' was cancelled." );
        }
        catch ( Exception exception )
        {
            this._exceptionHandler.ReportException( exception, this.ProjectKey, this.ProjectOptions );
        }
        finally
        {
            // Test synchronization point: lets a test wait until a handler that found the pipeline paused has completed,
            // because the handler is not awaitable.
            if ( this._testSyncProvider != null )
            {
                await this._testSyncProvider.SyncPointAsync( "DesignTimeAspectPipeline.OnTouchFileChanged.Completed", this._applicationExitingToken );
            }
        }
    }
#pragma warning restore VSTHRD100

    internal async Task ResumeAsync( AsyncExecutionContext executionContext, bool executePipelineNow, CancellationToken cancellationToken = default )
    {
        this.Logger.Trace?.Log( $"Resuming the pipeline for project '{this.ProjectKey}'." );

        using ( await this.WithLockAsync( executionContext, cancellationToken ) )
        {
            try
            {
                if ( this.Status != DesignTimeAspectPipelineStatus.Paused )
                {
                    this.Logger.Trace?.Log( $"A Resume request was requested for project '{this.ProjectKey}', but the pipeline was not paused." );

                    return;
                }

                await this.ResumeCoreAsync( executionContext );

                if ( executePipelineNow && this.LastProjectVersion != null )
                {
                    await this.ExecuteAsync( this.LastProjectVersion.Compilation, executionContext, cancellationToken.ToTestable() );
                }
            }
            finally
            {
                await this.ProcessJobQueueAsync( executionContext );
            }
        }
    }

    private async ValueTask ResumeCoreAsync( AsyncExecutionContext executionContext )
    {
        // Notify the IDE that errors have been removed on compile-time syntax trees.
        if ( this.MustReportPausedPipelineAsErrors )
        {
            if ( this._currentState.CompileTimeSyntaxTrees != null )
            {
                var notification = new CompilationResultChangedEventData(
                    this.ProjectKey,
                    true,
                    this._currentState.CompileTimeSyntaxTrees.Keys.Select( k => k.Path ).ToImmutableArray() );

                this._eventHub?.PublishCompilationResultChangedNotification( notification );
            }
        }

        // Reset the pipeline.
        await this.SetStateAsync( this._currentState.Reset(), executionContext );

        // Notify that the pipeline must be executed again.
        this._jobQueue.Enqueue(
            _ =>
            {
                this._eventHub?.OnProjectDirty( this.ProjectKey );

                return default;
            } );
    }

    public async ValueTask<FallibleResultWithDiagnostics<AspectPipelineConfiguration>> GetConfigurationAsync(
        PartialCompilation compilation,
        bool ignoreStatus,
        AsyncExecutionContext executionContext,
        TestableCancellationToken cancellationToken )
    {
        using ( await this.WithLockAsync( executionContext, cancellationToken ) )
        {
            try
            {
                if ( ignoreStatus )
                {
                    await this.InvalidateCacheAsync( compilation.Compilation, executionContext, cancellationToken );
                }

                var state = this._currentState;

                var getConfigurationResult = PipelineState.GetConfiguration(
                    ref state,
                    compilation.Compilation,
                    ignoreStatus,
                    cancellationToken );

                await this.SetStateAsync( state, executionContext );

                return getConfigurationResult;
            }
            finally
            {
                await this.ProcessJobQueueAsync( executionContext );
            }
        }
    }

    internal bool MustReportPausedPipelineAsErrors => this._eventHub is not { IsUserInterfaceAttached: true };

    protected override void Dispose( bool disposing )
    {
        if ( Interlocked.Exchange( ref this._isDisposed, 1 ) != 0 )
        {
            return;
        }

        // Cancel the operations that are still in flight before releasing any resource, so that they end with an
        // OperationCanceledException instead of failing on a resource of the disposed pipeline. See #2085.
        this._disposeCancellationTokenSource.Cancel();
        this._disposeCancellationTokenSource.Dispose();

        base.Dispose( disposing );
        this._fileSystemWatcher?.Dispose();

        if ( this.TelemetryContext != null )
        {
            this._exceptionHandler.UnregisterProjectTelemetryContext( this.ProjectKey, this.TelemetryContext );
        }

        // The semaphore is deliberately not disposed. SemaphoreSlim.Dispose is not safe to call while another thread
        // waits on the semaphore, and a cancelled operation may still be waiting. The semaphore holds no unmanaged
        // resource, because AvailableWaitHandle is never used.

        if ( this._eventHub != null )
        {
            this._eventHub.PipelineStatusChangedEvent.UnregisterHandler( this.OnOtherPipelineStatusChangedAsync );
            this._eventHub.CompilationResultChangedEvent.UnregisterHandler( this.OnOtherPipelineCompilationResultChanged );
        }
    }

    private async ValueTask<ProjectVersion> InvalidateCacheAsync(
        Compilation compilation,
        AsyncExecutionContext executionContext,
        TestableCancellationToken cancellationToken )
    {
        var newState = await this._currentState.InvalidateCacheForNewCompilationAsync(
            compilation,
            true,
            cancellationToken );

        await this.SetStateAsync( newState, executionContext );

        return newState.ProjectVersion.AssertNotNull();
    }

    internal async ValueTask ResetCacheAsync( AsyncExecutionContext executionContext, CancellationToken cancellationToken )
    {
        // Test synchronization point: lets a test dispose the pipeline while a cache reset is pending.
        if ( this._testSyncProvider != null )
        {
            await this._testSyncProvider.SyncPointAsync( "DesignTimeAspectPipeline.ResetCacheAsync.BeforeLock", cancellationToken );
        }

        Lock @lock;

        try
        {
            @lock = await this.WithLockAsync( executionContext, cancellationToken );
        }
        catch ( OperationCanceledException ) when ( this._disposeCancellationToken.IsCancellationRequested && !cancellationToken.IsCancellationRequested )
        {
            // The pipeline was disposed while the reset was pending. It has no cache to reset, and the caller must
            // still reset the other pipelines.
            this.Logger.Trace?.Log( $"The cache of project '{this.ProjectKey}' is not reset because the pipeline was disposed." );

            return;
        }

        using ( @lock )
        {
            try
            {
                await this.SetStateAsync( this._currentState.Reset(), executionContext );

                this._eventHub?.OnProjectDirty( this.ProjectKey );
            }
            finally
            {
                await this.ProcessJobQueueAsync( executionContext );
            }
        }
    }

    private async Task<FallibleResultWithDiagnostics<DesignTimeAspectPipelineResultAndState>> ExecutePartialAsync(
        PartialCompilation partialCompilation,
        DesignTimeProjectVersion projectVersion,
        AsyncExecutionContext executionContext,
        TestableCancellationToken cancellationToken )
    {
        var result = await PipelineState.ExecuteAsync( this._currentState, partialCompilation, projectVersion, cancellationToken );

        // Intentionally updating the state atomically after execution of the method, so the state is
        // not affected by a cancellation.
        await this.SetStateAsync( result.NewState, executionContext );

        if ( !result.CompilationResult.IsSuccessful )
        {
            return FallibleResultWithDiagnostics<DesignTimeAspectPipelineResultAndState>.Failed( result.CompilationResult.Diagnostics );
        }
        else
        {
            return FallibleResultWithDiagnostics<DesignTimeAspectPipelineResultAndState>.Succeeded(
                result.CompilationResult.Value,
                result.CompilationResult.Diagnostics );
        }
    }

    internal FallibleResultWithDiagnostics<DesignTimeAspectPipelineResultAndState> Execute(
        Compilation compilation,
        TestableCancellationToken cancellationToken = default )
        => this._taskRunner.RunSynchronously( () => this.ExecuteAsync( compilation, AsyncExecutionContext.Get(), cancellationToken ), cancellationToken );

    // This method is for testing only.
    public bool TryExecute(
        Compilation compilation,
        TestableCancellationToken cancellationToken,
        [NotNullWhen( true )] out DesignTimeAspectPipelineResultAndState? compilationResult )
    {
        var result = this._taskRunner.RunSynchronously(
            () => this.ExecuteAsync( compilation, AsyncExecutionContext.Get(), cancellationToken ),
            cancellationToken );

        if ( !result.IsSuccessful )
        {
            compilationResult = null;

            return false;
        }
        else
        {
            compilationResult = result.Value;

            return true;
        }
    }

    /// <summary>
    /// Adds a reference whose Metalama version the design-time support cannot consume, as a reference that
    /// contributes no aspect.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Degrading rather than failing is deliberate. The build is unaffected: the compile-time pipeline reads the
    /// embedded compile-time project of the older version and applies its aspects. Only the transitive aspects of
    /// this one reference cannot be obtained in the IDE. Failing the whole call would instead abort the pipeline of
    /// the consuming project, costing the user the design-time support of their own aspects as well (issue #1757).
    /// </para>
    /// <para>
    /// Nothing is reported here. A diagnostic produced on this path never reaches the user, because design-time
    /// diagnostics surface through the analyzer, which reads a successful pipeline result. The user is warned by
    /// <c>LAMA0081</c>, reported by the compile-time pipeline, where the diagnostic reliably surfaces.
    /// </para>
    /// </remarks>
    private void SkipReferenceUnsupportedAtDesignTime(
        List<DesignTimeProjectReference> compilationReferences,
        IProjectVersion reference,
        Version metalamaVersion )
    {
        this.Logger.Warning?.Log(
            $"The reference '{reference.ProjectKey}' was compiled with Metalama {metalamaVersion}, which the design-time support "
            + $"cannot consume. Its aspects will not be available in the IDE. See LAMA0081." );

        compilationReferences.Add( new DesignTimeProjectReference( reference.ProjectKey ) );
    }

    /// <summary>
    /// Records a reference whose design-time pipeline could not be obtained, so that it contributes no aspect instead of
    /// failing the whole call.
    /// </summary>
    /// <remarks>
    /// Reports nothing, for the same reason as <see cref="SkipReferenceUnsupportedAtDesignTime"/>: a diagnostic produced
    /// on this path does not reach the user. The condition is not necessarily a defect either, since a host without a
    /// workspace legitimately cannot resolve a project reference to a project.
    /// </remarks>
    private void SkipReferenceWithoutPipeline( List<DesignTimeProjectReference> compilationReferences, IProjectVersion reference )
    {
        this.Logger.Warning?.Log(
            $"No design-time pipeline could be obtained for the reference '{reference.ProjectKey}'. Its aspects will not be available in the IDE." );

        compilationReferences.Add( new DesignTimeProjectReference( reference.ProjectKey ) );
    }

    internal async ValueTask<FallibleResultWithDiagnostics<DesignTimeProjectVersion>> GetDesignTimeProjectVersionAsync(
        Compilation compilation,
        bool autoResumePipeline,
        AsyncExecutionContext executionContext,
        TestableCancellationToken cancellationToken )
    {
        var pipelineStatus = this.Status;

        var compilationVersion = await this._projectVersionProvider.GetCompilationVersionAsync(
            this._currentState.ProjectVersion?.Compilation,
            compilation,
            cancellationToken );

        List<DesignTimeProjectReference> compilationReferences = new();

        foreach ( var reference in compilationVersion.ReferencedProjectVersions.Values )
        {
            if ( this._pipelineFactory.TryGetMetalamaVersion( reference.Compilation, out var metalamaVersion ) )
            {
                if ( metalamaVersion == EngineAssemblyMetadataReader.Instance.AssemblyVersion )
                {
                    // This is a Metalama reference of the current version. We need to compile the dependency.

                    if ( !this._pipelineFactory.TryGetPipeline( reference.ProjectKey, out var pipeline ) )
                    {
                        // There is currently no pipeline for this project.
                        // Calling _pipelineFactory.ExecuteAsync would wait for it to be created,
                        // which only happens when some other code calls GetOrCreatePipelineAsync.
                        // This is not guanteed to happen, so we have to create the pipeline ourselves here.

                        var pipelineResult = await this._pipelineFactory.GetOrCreatePipelineAsync( reference, cancellationToken );

                        if ( !pipelineResult.IsSuccessful )
                        {
                            // Degrade to a reference contributing no aspect rather than failing this project's whole
                            // call. Failing propagated one unresolvable reference into the loss of every design-time
                            // feature of the consuming project, including the diagnostics that would explain it. There
                            // are ordinary reasons to land here: the host may have no workspace at all, which is the
                            // case for a plain analyzer in an IDE without the Metalama extension, or the reference's
                            // ProjectKey may be shared by several projects and therefore designate none of them. The
                            // reference is still consumed through its serialized manifest, exactly as a reference
                            // built by another version of Metalama is. The remedy is the one of issue #1757.
                            this.SkipReferenceWithoutPipeline( compilationReferences, reference );

                            continue;
                        }

                        pipeline = pipelineResult.Value;
                    }

                    var referenceResult = await pipeline.ExecuteAsync(
                        reference.Compilation,
                        autoResumePipeline,
                        executionContext,
                        cancellationToken );

                    if ( !referenceResult.IsSuccessful )
                    {
                        this.Logger.Warning?.Log(
                            $"GetDesignTimeProjectVersionAsync('{this.ProjectKey}'): the pipeline for the reference '{reference.ProjectKey}' failed." );

                        return FallibleResultWithDiagnostics<DesignTimeProjectVersion>.Failed(
                            referenceResult.Diagnostics,
                            $"The pipeline for the reference '{reference.ProjectKey}' failed: {referenceResult.DebugReason}" );
                    }

                    // Carry the reference's manifest only when it exports something to inherit, which is what makes
                    // this the common fast path: a Metalama project exporting no inheritable aspect, option,
                    // annotation or validator carries neither the live nor the serialized form, so nothing is
                    // serialized here and nothing is deserialized or merged on the consumer's side. Dropping the live
                    // manifest along with it is safe. The Extensions collection of a project with nothing to inherit
                    // holds no exported result, although it can hold project-local results (ContributorKind.IsProjectTransitive is false),
                    // which a referencing project does not receive. DesignTimeProjectVersion.ReferencedExtensions therefore
                    // loses nothing.
                    //
                    // The serialized form is compilation-neutral by definition: compile-time types are always written
                    // as their run-time names. It is produced by the *referenced* project's service provider because
                    // only its closure can name (resolve) that project's own compile-time copy of a shared, possibly
                    // multi-targeted assembly; the consuming project's provider would fail to serialize types bound
                    // to a copy that is not in its closure. The consumer then deserializes those bytes with its own
                    // provider, which binds the run-time names to its own compile-time copy (issue #1710). A
                    // successful result always carries the reference pipeline's configuration, even when the pipeline
                    // is paused, so the serialized manifest is always available alongside the live one.
                    compilationReferences.Add(
                        referenceResult.Value.Result.HasTransitiveAspectManifestContent
                            ? new DesignTimeProjectReference(
                                referenceResult.Value.ProjectVersion.ProjectKey,
                                referenceResult.Value.Result,
                                referenceResult.Value.Result.SerializedTransitiveAspectManifestWithoutValidators )
                            : new DesignTimeProjectReference( referenceResult.Value.ProjectVersion.ProjectKey ) );

                    if ( referenceResult.Value.Status == DesignTimeAspectPipelineStatus.Paused )
                    {
                        pipelineStatus = DesignTimeAspectPipelineStatus.Paused;
                    }
                }
                else
                {
                    // We have a reference to a different version of Metalama.

                    var entryPointConsumer = this._entryPointConsumer.AssertNotNull();

                    // A reference produced by a Metalama of a different design-time contracts generation can never be
                    // served in this process, so it must not be waited for. #1605 rotated every GUID of
                    // Metalama.Framework.DesignTime.Contracts and the AppDomain slot through which
                    // DesignTimeEntryPointManager registers itself, which means that generation v1 (up to 2026.0.x) and
                    // generation v2 (2026.1 and later) cannot observe each other's registrations. That is by design;
                    // what must not happen is the unbounded wait that used to follow, because this method holds the
                    // lock on the current project and would therefore suspend its design-time experience indefinitely
                    // (issue #1757).
                    if ( !DesignTimeCompatibility.IsSupportedAtDesignTime( metalamaVersion ) )
                    {
                        this.SkipReferenceUnsupportedAtDesignTime( compilationReferences, reference, metalamaVersion );

                        continue;
                    }

                    // Same contracts generation, so the entry point is expected to register, but possibly not yet:
                    // the other version's analyzer may still be initializing. How long that legitimately takes is not
                    // something this code can know, since a large solution under an IDE that loads projects in the
                    // background and on demand can take arbitrarily long, so the wait is governed by the caller's
                    // cancellation token rather than by a timeout chosen here. A design-time request that is
                    // abandoned cancels that token and is retried later, by which time the entry point has usually
                    // registered.
                    var serviceProvider = await entryPointConsumer.GetServiceProviderAsync( metalamaVersion, cancellationToken );

                    // InvalidCompilerServiceProvider, which the entry point manager returns when the contract
                    // versions of a same-generation peer do not match, answers null for every service.
                    if ( serviceProvider?.GetService( typeof(ITransitiveCompilationService) ) is not ITransitiveCompilationService
                        transitiveCompilationService )
                    {
                        this.Logger.Warning?.Log(
                            $"The design-time entry point of Metalama {metalamaVersion} does not provide {nameof(ITransitiveCompilationService)}." );

                        this.SkipReferenceUnsupportedAtDesignTime( compilationReferences, reference, metalamaVersion );

                        continue;
                    }

                    var resultArray = new ITransitiveCompilationResult?[1];
                    await transitiveCompilationService.GetTransitiveAspectManifestAsync( reference.Compilation, resultArray, cancellationToken );

                    var result = resultArray[0].AssertNotNull();

                    if ( result.IsSuccessful != true )
                    {
                        this.Logger.Warning?.Log( $"Failed to process the reference to '{reference.ProjectKey}': cannot get the transitive aspect manifest." );

                        return FallibleResultWithDiagnostics<DesignTimeProjectVersion>.Failed(
                            result.Diagnostics.ToImmutableArray(),
                            $"GetTransitiveAspectManifest failed for '{reference.ProjectKey}'" );
                    }
                    else
                    {
                        // Require the referenced project to have a valid configuration for the current Metalama
                        // version before accepting its manifest. The consuming project resolves the manifest's
                        // run-time type names through its own compile-time closure, which contains this reference,
                        // so a reference the current version cannot configure would fail later as a binding error
                        // reported against the consumer. Failing here reports it against the reference instead.

                        var pipelineResult = await this._pipelineFactory.GetOrCreatePipelineAsync( reference, cancellationToken );

                        if ( !pipelineResult.IsSuccessful )
                        {
                            return pipelineResult.CastFailure<DesignTimeProjectVersion>();
                        }

                        var pipeline = pipelineResult.Value;

                        var configuration = await pipeline.GetConfigurationAsync(
                            PartialCompilation.CreateComplete( reference.Compilation ),
                            false,
                            executionContext,
                            cancellationToken );

                        if ( !configuration.IsSuccessful )
                        {
                            return FallibleResultWithDiagnostics<DesignTimeProjectVersion>.Failed(
                                configuration.Diagnostics,
                                $"Cannot get configuration: {configuration.DebugReason}" );
                        }

                        // A cross-version reference carries the serialized manifest alone: the producer's live
                        // result is an object of the other version's Metalama.Framework.Engine and cannot cross.
                        compilationReferences.Add(
                            new DesignTimeProjectReference(
                                reference.ProjectKey,
                                serializedTransitiveAspectManifest: GetCrossVersionManifest( result ) ) );

                        if ( result.IsPipelinePaused )
                        {
                            pipelineStatus = DesignTimeAspectPipelineStatus.Paused;
                        }
                    }
                }
            }
            else
            {
                // It is a non-Metalama reference.
                var projectKey = reference.Compilation.GetProjectKey();

                var projectReference = new DesignTimeProjectReference( projectKey );
                compilationReferences.Add( projectReference );
            }
        }

        return new DesignTimeProjectVersion( compilationVersion, compilationReferences, pipelineStatus );
    }

    /// <summary>
    /// Wraps the manifest received from a cross-version reference, taking the content hash from the producer when it
    /// reports one.
    /// </summary>
    /// <remarks>
    /// The hash is what <c>TransitiveManifestDeserializationCache</c> keys on downstream, so supplying it here is
    /// what lets an unchanged reference skip being deserialized again. A producer older than
    /// <see cref="ITransitiveCompilationResult2"/> reports none, and the bytes are hashed on first use as before.
    /// That is the only case in which the ordering rule, a referencing project never being older than the project it
    /// references, puts the older Metalama on the producing side.
    /// </remarks>
    private static SerializedTransitiveAspectManifest? GetCrossVersionManifest( ITransitiveCompilationResult result )
    {
        if ( result.Manifest is not { Length: > 0 } bytes )
        {
            return null;
        }

        return SerializedTransitiveAspectManifest.Create(
            bytes.ToImmutableArray(),
            result is ITransitiveCompilationResult2 { ManifestHash: var hash } ? hash : null );
    }

    public ValueTask<FallibleResultWithDiagnostics<DesignTimeAspectPipelineResultAndState>> ExecuteAsync(
        Compilation compilation,
        AsyncExecutionContext executionContext,
        TestableCancellationToken cancellationToken = default )
        => this.ExecuteAsync( compilation, false, executionContext, cancellationToken );

    public async ValueTask<FallibleResultWithDiagnostics<DesignTimeAspectPipelineResultAndState>> ExecuteAsync(
        Compilation compilation,
        bool autoResumePipeline,
        AsyncExecutionContext executionContext,
        TestableCancellationToken cancellationToken = default )
    {
        async Task AutoResumeAsync()
        {
            if ( this.Status == DesignTimeAspectPipelineStatus.Paused && autoResumePipeline )
            {
                await this.ResumeCoreAsync( executionContext );
            }
        }

        // The compile-time reference assemblies are resolved here, before anything else needs them, because this is the
        // first point of the design-time pipeline that can carry diagnostics. Resolving them runs a nested build, which
        // fails for reasons that belong to the environment. Returning the failure lets TheDiagnosticAnalyzer report it
        // in the editor, whereas throwing would escape the source generator and be reported as CS8785, which tells the
        // user only that a generator failed. See issue #1744.
        var referenceAssemblyDiagnostics = new DiagnosticBag();

        if ( !this.TryResolveReferenceAssemblies( referenceAssemblyDiagnostics ) )
        {
            // The failure is stored in the state, so that the services that read the state, such as CodeLens, do not display
            // its result as valid. See #2453.
            using ( await this.WithLockAsync( executionContext, cancellationToken ) )
            {
                try
                {
                    await this.SetExecutionFailureAsync( true, executionContext );
                }
                finally
                {
                    // Jobs enqueued while the lock is held must run before it is released.
                    await this.ProcessJobQueueAsync( executionContext );
                }
            }

            return FallibleResultWithDiagnostics<DesignTimeAspectPipelineResultAndState>.Failed( referenceAssemblyDiagnostics.ToImmutableArray() );
        }

        if ( this._compilationResultCache.TryGetValue( compilation, out var compilationResult ) )
        {
            if ( !compilationResult.IsSuccessful )
            {
                this.Logger.Trace?.Log( "Returning a cached but failed compilation." );
            }

            return compilationResult;
        }

        try
        {
            using ( await this.WithLockAsync( executionContext, cancellationToken ) )
            {
                try
                {
                    if ( this._compilationResultCache.TryGetValue( compilation, out compilationResult ) )
                    {
                        return compilationResult;
                    }

                    var projectVersion = await this.GetDesignTimeProjectVersionAsync( compilation, autoResumePipeline, executionContext, cancellationToken );

                    if ( !projectVersion.IsSuccessful )
                    {
                        // A dependency could not be compiled.
                        this.Logger.Warning?.Log( $"ExecuteAsync('{this.ProjectKey}'): cannot compile a referenced project." );

                        await this.SetExecutionFailureAsync( true, executionContext );

                        return FallibleResultWithDiagnostics<DesignTimeAspectPipelineResultAndState>.Failed(
                            projectVersion.Diagnostics,
                            $"Cannot compile a referenced project: {projectVersion.DebugReason}" );
                    }

                    // If a dependency project was paused, we must pause too.
                    if ( this.Status != DesignTimeAspectPipelineStatus.Paused
                         && projectVersion.Value.PipelineStatus == DesignTimeAspectPipelineStatus.Paused )
                    {
                        await this.SetStateAsync( this._currentState.Pause(), executionContext );
                    }

                    await AutoResumeAsync();

                    Compilation? compilationToAnalyze = null;

                    if ( this.Status != DesignTimeAspectPipelineStatus.Paused )
                    {
                        // Invalidate the cache for the new compilation.
                        var compilationVersion = await this.InvalidateCacheAsync(
                            compilation,
                            executionContext,
                            cancellationToken );

                        await AutoResumeAsync();

                        compilationToAnalyze = compilationVersion.CompilationToAnalyze;

                        if ( this.Logger.Trace != null )
                        {
                            if ( compilationToAnalyze != compilation )
                            {
                                this.Logger.Trace?.Log(
                                    $"Cache hit: the original compilation is {DebuggingHelper.GetObjectId( compilation )}, but we will analyze the cached compilation {DebuggingHelper.GetObjectId( compilationToAnalyze )}" );
                            }
                        }
                    }
                    else
                    {
                        // If the pipeline is paused, there is no need to track changes because the pipeline will be fully invalidated anyway
                        // when it will be resumed.
                    }

                    if ( this.Status != DesignTimeAspectPipelineStatus.Paused )
                    {
                        PartialCompilation partialCompilation;
                        ImmutableArray<string> removedSyntaxTreePaths;

                        if ( this.Status == DesignTimeAspectPipelineStatus.Default )
                        {
                            partialCompilation = PartialCompilation.CreateComplete( compilationToAnalyze! );
                            removedSyntaxTreePaths = ImmutableArray<string>.Empty;
                        }
                        else
                        {
                            var dirtySyntaxTrees = this.GetDirtySyntaxTrees( compilationToAnalyze! );

                            // The removed trees must be read before the execution, which discards their results.
                            removedSyntaxTreePaths = this.GetRemovedSyntaxTreePaths( compilationToAnalyze! );

                            // Even if there is no dirty syntax tree, we may need to update the cache, e.g. because of removed trees.
                            partialCompilation = PartialCompilation.CreatePartial( compilationToAnalyze!, dirtySyntaxTrees );
                        }

                        // Execute the pipeline, and update the cache.
                        Interlocked.Increment( ref this._pipelineExecutionCount );

                        var executionResult = await this.ExecutePartialAsync(
                            partialCompilation,
                            projectVersion.Value,
                            executionContext,
                            cancellationToken );

                        if ( !executionResult.IsSuccessful )
                        {
                            compilationResult = FallibleResultWithDiagnostics<DesignTimeAspectPipelineResultAndState>.Failed( executionResult.Diagnostics );

                            if ( !this._compilationResultCache.TryAdd( compilation, compilationResult ) )
                            {
                                // TODO: there seems to be some race which I cannot solve, but it is better not to fail in this case.
                                this.Logger.Warning?.Log( $"Results of compilation '{this.ProjectKey}' were already in the cache." );
                            }

                            return compilationResult;
                        }

                        this.PublishCompilationResultChangedNotification( partialCompilation, removedSyntaxTreePaths );

                        // Return the result from the cache.
                        compilationResult = new DesignTimeAspectPipelineResultAndState(
                            this._currentState.ProjectVersion.AssertNotNull(),
                            this._currentState.PipelineResult,
                            this._currentState.Status,
                            this._currentState.Configuration!.Value.Value );

                        if ( !this._compilationResultCache.TryAdd( compilation, compilationResult ) )
                        {
                            // TODO: there seems to be some race which I cannot solve, but it is better not to fail in this case.
                            this.Logger.Warning?.Log( $"Results of compilation '{this.ProjectKey}' were already in the cache." );
                        }

                        return compilationResult;
                    }
                    else
                    {
                        this.Logger.Trace?.Log(
                            $"DesignTimeAspectPipeline.ExecuteAsync('{compilation.AssemblyName}', CompilationId = {DebuggingHelper.GetObjectId( compilation )}): "
                            + $"the pipeline is paused, returning from cache only." );

                        // If the pipeline is paused, we only serve pipeline results from the cache.

                        if ( this._currentState.ProjectVersion != null )
                        {
                            if ( this._currentState.PipelineResult.Configuration == null )
                            {
                                compilationResult = FallibleResultWithDiagnostics<DesignTimeAspectPipelineResultAndState>.Failed(
                                    ImmutableArray<Diagnostic>.Empty,
                                    "The pipeline was paused while there were compile-time errors." );
                            }
                            else
                            {
                                compilationResult = new DesignTimeAspectPipelineResultAndState(
                                    this._currentState.ProjectVersion,
                                    this._currentState.PipelineResult,
                                    this._currentState.Status,
                                    this._currentState.PipelineResult.Configuration );
                            }
                        }
                        else
                        {
                            // The pipeline was paused before being first executed.
                            compilationResult = FallibleResultWithDiagnostics<DesignTimeAspectPipelineResultAndState>.Failed(
                                ImmutableArray<Diagnostic>.Empty,
                                "The pipeline was paused in the middle of execution." );
                        }

                        return compilationResult;
                    }
                }
                finally
                {
                    await this.ProcessJobQueueAsync( executionContext );
                }
            }
        }
        catch ( OperationCanceledException )
        {
            this.Logger.Warning?.Log(
                $"DesignTimeAspectPipeline.ExecuteAsync('{compilation.AssemblyName}', CompilationId = {DebuggingHelper.GetObjectId( compilation )}): cancelled." );

            throw;
        }
    }

    /// <summary>
    /// Gets the paths of the documents that have an invalidated result in the cache but no syntax tree in a given
    /// compilation, that is, the documents that have been removed from the project since the last execution of the pipeline.
    /// </summary>
    private ImmutableArray<string> GetRemovedSyntaxTreePaths( Compilation compilation )
    {
        var syntaxTrees = compilation.GetIndexedSyntaxTrees();

        return this._currentState.PipelineResult.InvalidatedDocumentKeys
            .Where( documentKey => !syntaxTrees.ContainsKey( documentKey ) )
            .Select( documentKey => documentKey.Path )
            .ToImmutableArray();
    }

    /// <summary>
    /// Publishes a <see cref="CompilationResultChangedEventData"/> notification after an execution of the pipeline,
    /// unless the execution has not changed the result.
    /// </summary>
    /// <param name="partialCompilation">The compilation that has been processed by the pipeline.</param>
    /// <param name="removedSyntaxTreePaths">The paths of the documents that have been removed from the project before this execution.</param>
    /// <remarks>
    /// <para>
    /// Roslyn creates a new <see cref="Compilation"/> instance for each run of the analyzers, even when no document has
    /// changed. Such an instance is not in the result cache, so the pipeline executes on a partial compilation that has
    /// no syntax tree. The result of this execution is the same as the previous one. A notification would cause every
    /// subscriber to refresh without a reason. See issue #2440.
    /// </para>
    /// <para>
    /// The paths of the removed documents are reported together with the paths of the processed syntax trees. A
    /// subscriber can therefore distinguish the removal of a document from the absence of change.
    /// </para>
    /// </remarks>
    private void PublishCompilationResultChangedNotification( PartialCompilation partialCompilation, ImmutableArray<string> removedSyntaxTreePaths )
    {
        if ( this._eventHub == null )
        {
            return;
        }

        CompilationResultChangedEventData notification;

        if ( !partialCompilation.IsPartial )
        {
            notification = new CompilationResultChangedEventData( this.ProjectKey, false, default );
        }
        else if ( partialCompilation.SyntaxTreeCollection.Count == 0 && removedSyntaxTreePaths.IsEmpty )
        {
            this.Logger.Trace?.Log(
                $"DesignTimeAspectPipeline.ExecuteAsync('{this.ProjectKey}', CompilationId = {DebuggingHelper.GetObjectId( partialCompilation.Compilation )}): "
                + "no change notification is published because no syntax tree has changed." );

            return;
        }
        else
        {
            notification = new CompilationResultChangedEventData(
                this.ProjectKey,
                true,
                partialCompilation.SyntaxTreeCollection.Select( t => t.FilePath ).Concat( removedSyntaxTreePaths ).ToImmutableArray() );
        }

        this._eventHub.PublishCompilationResultChangedNotification( notification );
    }

    private List<SyntaxTree> GetDirtySyntaxTrees( Compilation compilation )
    {
        // Computes the set of semantic models that need to be processed.

        List<SyntaxTree> uncachedSyntaxTrees = new();

        foreach ( var syntaxTree in compilation.SyntaxTrees )
        {
            if ( syntaxTree.FilePath.StartsWith( _sourceGeneratorAssemblyName, StringComparison.Ordinal ) )
            {
                // This is our own generated file. Don't include.
                continue;
            }

            if ( this._currentState.PipelineResult.IsSyntaxTreeDirty( syntaxTree ) )
            {
                uncachedSyntaxTrees.Add( syntaxTree );
            }
        }

        return uncachedSyntaxTrees;
    }

    /// <summary>
    /// Determines whether a compile-time syntax tree is outdated. This happens when the syntax
    /// tree has changed compared to the cached configuration of this pipeline. This method is used to
    /// determine whether an error must displayed in the editor.  
    /// </summary>
    internal bool IsCompileTimeSyntaxTreeOutdated( DocumentKey documentKey )
        => this._currentState.CompileTimeSyntaxTrees is { } compileTimeSyntaxTrees
           && compileTimeSyntaxTrees.TryGetValue( documentKey, out var isValid )
           && !isValid;

    private IReadOnlyList<DesignTimeAspectInstance>? GetAspectInstancesOnSymbol( ISymbol symbol )
    {
        // Check the aspects already on the declaration.
        var filePath = symbol.GetPrimaryDeclarationSyntax()?.SyntaxTree.FilePath;

        if ( filePath == null )
        {
            return null;
        }

        var symbolId = symbol.GetSerializableId();

        if ( !this._currentState.PipelineResult.SyntaxTreeResults.TryGetValue( DocumentKey.FromPath( filePath ), out var result ) )
        {
            return null;
        }

        return result.AspectInstances.Where( i => i.TargetDeclarationId == symbolId ).ToReadOnlyList();
    }

    public IReadOnlyList<AspectClass> GetEligibleAspects( Compilation compilation, ISymbol symbol, TestableCancellationToken cancellationToken )
    {
        var classes = this.AspectClasses;

        if ( classes == null )
        {
            return Array.Empty<AspectClass>();
        }

        // We are not implementing this method as an enumerator for the ease of debugging.
        var result = new List<AspectClass>();

        var compilationContext = compilation.GetCompilationContext();

        var currentAspectInstances = this.GetAspectInstancesOnSymbol( symbol )
                                     ?? Array.Empty<DesignTimeAspectInstance>();

        IDeclaration? declaration = null;

        foreach ( var aspectClass in classes.OfType<AspectClass>() )
        {
            cancellationToken.ThrowIfCancellationRequested();

            this.Logger.Trace?.Log( $"Considering the eligibility of aspect '{aspectClass.ShortName}' on '{symbol}'." );

            // Check if there is already an instance of this aspect class on the target.
            if ( currentAspectInstances.Any( i => i.AspectClassFullName == aspectClass.FullName ) )
            {
                this.Logger.Trace?.Log( "The aspect is not eligible because it has already been added to the symbol." );

                continue;
            }

            // Check if the aspect class is accessible from the symbol.

            if ( !compilationContext.SerializableTypeIdResolver.TryResolveId( aspectClass.TypeId, out var aspectClassSymbol ) )
            {
                // This situation may happen during edits (see #34704).
                this.Logger.Trace?.Log( $"The aspect is not eligible because '{aspectClass.TypeId}' cannot be resolved." );

                continue;
            }

            var enclosingSymbol = (ISymbol?) symbol.GetClosestContainingType() ?? symbol.ContainingAssembly ?? symbol as IAssemblySymbol;

            if ( enclosingSymbol == null )
            {
                this.Logger.Trace?.Log( $"The aspect is not eligible because we cannot get the enclosing type or assembly of '{symbol}'." );

                continue;
            }

            if ( !compilation.IsSymbolAccessibleWithin( aspectClassSymbol, enclosingSymbol ) )
            {
                this.Logger.Trace?.Log( "The aspect is not eligible because it is not accessible from the symbol." );

                continue;
            }

            if ( !aspectClass.IsAbstract && aspectClass.IsEligibleFast( symbol ) )
            {
                // We have a candidate. Create an IDeclaration if we haven't done it yet.
                if ( declaration == null )
                {
                    var projectModel = new ProjectModel( compilation, this.ServiceProvider );

                    var compilationModel = CompilationModel.CreateInitialInstance(
                        projectModel,
                        PartialCompilation.CreatePartial( compilation, Array.Empty<SyntaxTree>() ),
                        new PipelineResultBasedAspectRepository( this._currentState.PipelineResult ) );

                    declaration = compilationModel.Factory.GetDeclaration( symbol );
                }

                // Filter with eligibility.
                var eligibleScenarios = aspectClass.GetEligibility( declaration );

                if ( eligibleScenarios.IncludesAny( EligibleScenarios.All ) )
                {
                    result.Add( aspectClass );
                }
            }
        }

        return result;
    }

    private async ValueTask ExecuteIfLockAvailableOrEnqueueAsync( Func<AsyncExecutionContext, ValueTask> action, AsyncExecutionContext executionContext )
    {
        using ( var @lock = await this.WithLockAsync( executionContext, 0, this._applicationExitingToken ) )
        {
            if ( @lock.IsAcquired )
            {
                await action( executionContext );

                await this.ProcessJobQueueAsync( executionContext );
            }
            else
            {
                this._jobQueue.Enqueue( action );

                // Enqueue a task to process the action when the lock will be available. The task is not awaited, so
                // its exception is reported here or it would be lost. See #2317.
                _ = this.ProcessJobQueueWhenLockAvailableAndReportAsync();
            }
        }
    }

    private async Task ProcessJobQueueWhenLockAvailableAndReportAsync()
    {
        try
        {
            await this.ProcessJobQueueWhenLockAvailableAsync();
        }
        catch ( OperationCanceledException ) when ( this._applicationExitingToken.IsCancellationRequested || this._disposeCancellationToken.IsCancellationRequested )
        {
            // The application is exiting or the pipeline is disposed.
        }
        catch ( Exception e )
        {
            this._exceptionHandler.ReportException( e, this.ProjectKey, this.ProjectOptions );
        }
    }

    internal async Task ProcessJobQueueWhenLockAvailableAsync()
    {
        var executionContext = AsyncExecutionContext.Get();

        using ( await this.WithLockAsync( executionContext, this._applicationExitingToken ) )
        {
            await this.ProcessJobQueueAsync( executionContext );
        }
    }

    private async ValueTask ProcessJobQueueAsync( AsyncExecutionContext executionContext )
    {
        while ( this._mustProcessQueue )
        {
            this._mustProcessQueue = false;

            while ( this._jobQueue.TryDequeue( out var job ) )
            {
                await job( executionContext );
            }
        }
    }

    private ValueTask<Lock> WithLockAsync( AsyncExecutionContext executionContext, CancellationToken cancellationToken )
        => this.WithLockAsync( executionContext, -1, cancellationToken );

    private async ValueTask<Lock> WithLockAsync( AsyncExecutionContext executionContext, int timeout, CancellationToken cancellationToken )
    {
        // A disposed pipeline accepts no operation. The check is repeated after the wait, because the pipeline can be
        // disposed while the operation waits for the lock.
        this._disposeCancellationToken.ThrowIfCancellationRequested();

        if ( this._sync.CurrentCount < 1 )
        {
            this.Logger.Trace?.Log( $"Waiting for lock on '{this.ProjectKey}'." );
        }

#if DEBUG
        executionContext.DetectCycle( this );
#endif

        // First wait for a limited amount of time, so we can display a warning in case of large delay.
        var realTimeout = timeout < 0 ? int.MaxValue : timeout;
        var acquired = await this._sync.WaitAsync( Math.Min( 5000, realTimeout ), cancellationToken );

        // Now wait more if needed.
        if ( !acquired )
        {
            this.Logger.Warning?.Log( $"Acquiring the lock on '{this.ProjectKey}' is taking a long time." + Environment.NewLine + new StackTrace() );

            if ( realTimeout > 5000 )
            {
                acquired = await this._sync.WaitAsync( timeout, cancellationToken );
            }
        }

        Action? lockDisposeAction = null;

        if ( acquired && this._disposeCancellationToken.IsCancellationRequested )
        {
            this._sync.Release();
            this._disposeCancellationToken.ThrowIfCancellationRequested();
        }

        if ( acquired )
        {
            this._mustProcessQueue = true;
            this.Logger.Trace?.Log( $"Lock on '{this.ProjectKey}' acquired." );

#if DEBUG

            executionContext.Push( this );

            if ( this.Logger.Warning != null )
            {
                var callStack = new StackTrace();
                var isDisposed = new TaskCompletionSource<bool>();
                lockDisposeAction = () => isDisposed.SetResult( true );

                _ = WarnIfNotDisposedAsync( new WeakReference<DesignTimeAspectPipeline>( this ), isDisposed.Task, callStack );
            }
#endif
        }
        else
        {
            this.Logger.Trace?.Log( $"Lock on '{this.ProjectKey}' not acquired because of a timeout." );
        }

        return new Lock( this, acquired, lockDisposeAction, executionContext );
    }

    private static async Task WarnIfNotDisposedAsync( WeakReference<DesignTimeAspectPipeline> pipelineRef, Task disposedTask, StackTrace stackTrace )
    {
        await Task.WhenAny( Task.Delay( TimeSpan.FromSeconds( 1 ) ), disposedTask );

        if ( !disposedTask.IsCompleted && pipelineRef.TryGetTarget( out var pipeline ) )
        {
            pipeline.Logger.Warning?.Log( $"The following call stack has been holding the lock for '{pipeline.ProjectKey}' for a long time:" );
            pipeline.Logger.Warning?.Log( stackTrace.ToString() );
        }
    }

    private readonly struct Lock : IDisposable
    {
        private readonly DesignTimeAspectPipeline _parent;
        private readonly Action? _disposeAction;
        private readonly AsyncExecutionContext _executionContext;

        public Lock( DesignTimeAspectPipeline sync, bool isAcquired, Action? disposeAction, AsyncExecutionContext executionContext )
        {
            this._parent = sync;
            this.IsAcquired = isAcquired;
            this._disposeAction = disposeAction;
            this._executionContext = executionContext;
        }

        public bool IsAcquired { get; }

        public void Dispose()
        {
            if ( this.IsAcquired )
            {
                if ( this._parent._mustProcessQueue )
                {
                    throw new AssertionFailedException( "Queue not empty." );
                }

                this._parent.Logger.Trace?.Log( $"Releasing lock on '{this._parent.ProjectKey}'." );
                this._parent._sync.Release();

#if DEBUG
                this._executionContext.Pop( this._parent );
#endif
            }

            this._disposeAction?.Invoke();
        }
    }

    internal void ValidateTemplatingCode( SemanticModel semanticModel, Action<Diagnostic> reportDiagnostic, Action<ScopedSuppression>? reportSuppression )
        => TemplatingCodeValidator.Validate(
            this.ServiceProvider,
            semanticModel,
            reportDiagnostic,
            reportSuppression,
            this.IsCompileTimeSyntaxTreeOutdated( semanticModel.SyntaxTree.GetDocumentKey() ),
            true,
            this._applicationExitingToken );

    public async Task<(bool Success, PartialCompilation? Compilation, ImmutableArray<Diagnostic> Diagnostics)> ApplyAspectToCodeAsync(
        string aspectTypeName,
        Compilation inputCompilation,
        ISymbol targetSymbol,
        TestableCancellationToken cancellationToken )
    {
        // Get a compilation _without_ generated code, and map the target symbol.
        var generatedFiles = inputCompilation.SyntaxTrees.Where( SourceGeneratorHelper.IsGeneratedFile );
        var sourceCompilation = inputCompilation.RemoveSyntaxTrees( generatedFiles );

        var sourceSymbol = DocumentationCommentId
            .GetFirstSymbolForDeclarationId( targetSymbol.GetDocumentationCommentId().AssertNotNull(), sourceCompilation )
            .AssertNotNull();

        // TODO: use partial compilation (it does not seem to work).
        var partialCompilation = PartialCompilation.CreateComplete( sourceCompilation );

        DiagnosticBag diagnosticBag = new();

        var getConfigurationResult = await this.GetConfigurationAsync( partialCompilation, true, AsyncExecutionContext.Get(), cancellationToken );

        if ( !getConfigurationResult.IsSuccessful )
        {
            return (false, null, diagnosticBag.ToImmutableArray());
        }

        var configuration = getConfigurationResult.Value;

        var result = await LiveTemplateAspectPipeline.ExecuteAsync(
            configuration.ServiceProvider,
            configuration,
            x => x.AspectClasses.Single( c => c.FullName == aspectTypeName ),
            partialCompilation,
            sourceSymbol,
            diagnosticBag,
            cancellationToken );

        if ( !result.IsSuccessful )
        {
            return (false, null, diagnosticBag.ToImmutableArray());
        }
        else
        {
            return (true, result.Value, diagnosticBag.ToImmutableArray());
        }
    }

    internal DesignTimeAspectPipelineResult AspectPipelineResult => this._currentState.PipelineResult;

    /// <summary>
    /// Gets the result of the pipeline and whether the pipeline failed, from a single read of the current state, so that both
    /// values describe the same state. When the pipeline failed, the result is empty or out of date.
    /// </summary>
    internal (DesignTimeAspectPipelineResult Result, bool IsFailed) GetResultAndFailure()
    {
        var resultAndFailure = this._resultAndFailure;

        return (resultAndFailure.Result, resultAndFailure.IsFailed);
    }

    /// <summary>
    /// Records in the current state whether the preparation of an execution failed. Must be called while the lock is held.
    /// </summary>
    private ValueTask SetExecutionFailureAsync( bool hasExecutionFailure, AsyncExecutionContext executionContext )
        => hasExecutionFailure == this._currentState.HasExecutionFailure
            ? default
            : this.SetStateAsync( this._currentState.WithExecutionFailure( hasExecutionFailure ), executionContext );

    protected override bool TryInitialize(
        IDiagnosticAdder diagnosticAdder,
        Compilation compilation,
        IReadOnlyList<SyntaxTree>? compileTimeTreesHint,
        CancellationToken cancellationToken,
        [NotNullWhen( true )] out AspectPipelineConfiguration? configuration )
    {
        var tryInitialize = base.TryInitialize( diagnosticAdder, compilation, compileTimeTreesHint, cancellationToken, out configuration );

        if ( tryInitialize )
        {
            // Register user diagnostics.
            // If we have a new compile-time project, we need to register user diagnostics.
            if ( configuration!.DiagnosticManifest is { DiagnosticDefinitions.IsEmpty: false } or { SuppressionDefinitions.IsEmpty: false } )
            {
                this._userDiagnosticsRegistrationService?.RegisterDescriptors( configuration.DiagnosticManifest );
            }

            return true;
        }
        else
        {
            return false;
        }
    }

    protected override IDiagnosticExtensionPolicy GetDiagnosticExtensionPolicy() => ConstantDiagnosticExtensionPolicy.PropertiesOnly;

    public override string ToString() => $"{nameof(DesignTimeAspectPipeline)}, Project='{this.ProjectKey}'";

    internal ProjectVersion? LastProjectVersion => this._currentState.ProjectVersion;
}