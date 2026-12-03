// Copyright (c) 2020-2025 SharpCrafters s.r.o. and contributors.
// SharpCrafters s.r.o. licenses this file to you under either the MIT license or a proprietary license, depending on the repository from which it was obtained.
// Refer to LICENSE.md in the repository root for complete details.

using MessagePack;
using MessagePack.Resolvers;
using Microsoft.VisualStudio.Threading;
using SharpCrafters.Backstage.Diagnostics;
using SharpCrafters.Common.Testing.Hooks;
using StreamJsonRpc;
using System.Collections.Concurrent;
using System.Diagnostics;

namespace Metalama.Framework.DesignTime.Rpc;

/// <summary>
/// A base class for RPC clients and servers.
/// </summary>
public abstract class BaseEndpoint : IDisposable
{
    private readonly CancellationTokenSource _disposeCancellationSource = new();
    private readonly ConcurrentDictionary<int, (Task Task, string Description)> _backgroundTasks = new();

    protected ITestSynchronizationProvider? TestSyncProvider { get; }

    private int _nextBackgroundTaskId;

    protected TaskCompletionSource<bool> InitializedTask { get; } = new();

    protected internal IRpcExceptionHandler? ExceptionHandler { get; }

    protected ILogger Logger { get; }

    internal ILoggerFactory LoggerFactory { get; }

    /// <summary>
    /// Gets the name of the principal pipe. Server endpoints can have several pipes, each with a different set of services (when added dynamically).
    /// In this case, the name of the additional pipes is formed by adding a suffix to the <see cref="PipeName"/> property.
    /// </summary>
    public string PipeName { get; }

    protected BaseEndpoint(
        IServiceProvider serviceProvider,
        string pipeName )
    {
        this.LoggerFactory = serviceProvider.GetLoggerFactory();
        this.Logger = serviceProvider.GetLoggerFactory().GetLogger( this.GetType().Name );
        this.PipeName = pipeName;
        this.ExceptionHandler = (IRpcExceptionHandler?) serviceProvider.GetService( typeof(IRpcExceptionHandler) );
        this.TestSyncProvider = serviceProvider.GetService( typeof(ITestSynchronizationProvider) ) as ITestSynchronizationProvider;
    }

    public async ValueTask WaitUntilInitializedAsync( CancellationToken cancellationToken = default )
    {
        if ( this.InitializedTask.Task.Status == TaskStatus.RanToCompletion )
        {
            return;
        }

        // Take the stack trace before any yield.
        var delayTask = Task.Delay( 1000, cancellationToken );

        if ( await Task.WhenAny( delayTask, this.InitializedTask.Task ) == delayTask )
        {
            string stackTrace;

            try
            {
                stackTrace = new StackTrace().ToString();
            }
            catch
            {
                stackTrace = "(cannot get a stack trace)";
            }

            this.Logger.Warning?.Log(
                $"Waiting for the endpoint '{this.PipeName}' to be initialized is taking a long time " + Environment.NewLine
                                                                                                       + stackTrace );
        }

        try
        {
            await this.InitializedTask.Task.WithCancellation( cancellationToken );

            this.Logger.Trace?.Log( $"Endpoint '{this.PipeName}' is now initialized." );
        }
        catch ( OperationCanceledException )
        {
            this.Logger.Warning?.Log( $"Waiting for the endpoint '{this.PipeName}' to be initialized: wait cancelled." );

            throw;
        }
    }

    // Use TypelessObjectResolver with CompositeResolver to handle both polymorphic types
    // (abstract-typed properties such as RpcEventEnvelope.Data: RpcEventData) and immutable collections.
    // StandardResolver includes formatters for ImmutableArray<T>, etc. Exposed as `internal` so MessagePackHelper
    // can use the exact same options when serialising RPC contract types from production code paths or tests.
    //
    // The options are wrapped in RpcContractMessagePackOptions, which enforces a type allow-list on the typeless
    // deserialization path: only [RpcContract] types can be resolved from a type name on the wire. This removes the
    // unsafe-deserialization (gadget-chain) primitive inherent to TypelessObjectResolver without losing the
    // polymorphism the protocol relies on. See issue #1651.
    internal static MessagePackSerializerOptions MessagePackOptions { get; } =
        new RpcContractMessagePackOptions(
            MessagePackSerializerOptions.Standard.WithResolver(
                CompositeResolver.Create(
                    TypelessObjectResolver.Instance,
                    StandardResolver.Instance ) ) );

    protected JsonRpc CreateRpc( Stream stream )
    {
        var formatter = new MessagePackFormatter();
        formatter.SetMessagePackSerializerOptions( MessagePackOptions );

        var handler = new LengthHeaderMessageHandler( stream, stream, formatter );

        var rpc = new JsonRpc( handler );

        // Forward StreamJsonRpc internal trace events (request/response dispatch, argument-deserialization
        // failures, connection lifecycle) to the endpoint's ILogger. SourceLevels.Information enables
        // Information AND all higher-severity events (Warning, Error, Critical); LoggerTraceListener routes
        // each event to the matching ILogger writer and short-circuits formatting when the writer is null,
        // so verbose StreamJsonRpc events cost nothing when the corresponding Metalama log levels aren't
        // enabled. Always-on so Warning/Error events surface in production logs even when Trace is off.
        rpc.TraceSource.Switch.Level = SourceLevels.Information;
        rpc.TraceSource.Listeners.Add( new LoggerTraceListener( this.Logger ) );

        return rpc;
    }

    public override string ToString() => $"{this.GetType().Name}({this.PipeName})";

    /// <summary>
    /// Reports an exception caught at an RPC or thread boundary to the logger and the <see cref="IRpcExceptionHandler"/>.
    /// Never throws.
    /// </summary>
    protected internal void ReportException( Exception e, ILogger? logger = null )
        => RpcEventInvoker.Report( e, logger ?? this.Logger, this.ExceptionHandler, this.DisposeCancellationToken.IsCancellationRequested );

    /// <summary>
    /// Observes a task that has already been started and is not awaited, and reports its exception, if any, through
    /// <see cref="ReportException"/>. Unlike <see cref="ExecuteBackgroundTask"/>, the task is not scheduled again, so the
    /// order in which the caller started its tasks is preserved.
    /// </summary>
    protected internal void ObserveBackgroundTask( Task task, string description, ILogger? logger = null )
    {
        _ = ObserveAsync();

        async Task ObserveAsync()
        {
            try
            {
                await task.ConfigureAwait( false );
            }
            catch ( OperationCanceledException ) when ( this.DisposeCancellationToken.IsCancellationRequested )
            {
                // The endpoint is being disposed.
            }
            catch ( Exception e )
            {
                (logger ?? this.Logger).Warning?.Log( $"Background task '{description}' failed." );
                this.ReportException( e, logger );
            }
        }
    }

    /// <summary>
    /// Executes a background type without awaiting for the result. Reports exceptions to the logger and the <see cref="IRpcExceptionHandler"/>.
    /// </summary>
    protected void ExecuteBackgroundTask( Func<CancellationToken, Task> action, string description, bool registerTask = true )
    {
        var taskId = Interlocked.Increment( ref this._nextBackgroundTaskId );

        this.Logger.Trace?.Log( $"Scheduling background task {taskId}: '{description}'." );

        // The task is created without being started, so that it can be registered before its body runs. Otherwise, the body could
        // signal other threads, which could then call WhenBackgroundTasksCompletedAsync before the task is registered.
        var startTask = new Task<Task>( RunAsync );
        var task = startTask.Unwrap();

        if ( registerTask )
        {
            this._backgroundTasks.TryAdd( taskId, (task, description) );
        }

        startTask.Start( TaskScheduler.Default );

        // Test synchronization point: suspends the scheduling thread after the task has started. No-op in production (TestSyncProvider is null).
        this.TestSyncProvider?.SyncPoint( $"BaseEndpoint.AfterBackgroundTaskStarted:{description}", this.DisposeCancellationToken );

        async Task RunAsync()
        {
            try
            {
                // The task always starts, so that the finally block removes the registration. When the endpoint is disposed
                // before the task starts, the action is skipped.
                if ( this.DisposeCancellationToken.IsCancellationRequested )
                {
                    return;
                }

                await action( this.DisposeCancellationToken );
                this.Logger.Trace?.Log( $"Background task {taskId} has completed." );
            }
            catch ( Exception e ) when ( this.ExceptionHandler != null )
            {
                this.Logger.LogException( e );
                this.ExceptionHandler?.OnException( e, this.Logger, this.DisposeCancellationToken.IsCancellationRequested );
            }
            finally
            {
                if ( registerTask )
                {
                    this._backgroundTasks.TryRemove( taskId, out _ );
                }
            }
        }
    }

    protected CancellationToken DisposeCancellationToken => this._disposeCancellationSource.Token;

    protected virtual void Dispose( bool disposing )
    {
        // When the constructor has failed, the finalizer calls this method on an object whose fields can be null.
        this.Logger?.Trace?.Log( $"Disposing endpoint '{this.PipeName}'." );

        try
        {
            this._disposeCancellationSource?.Cancel();
        }
        catch ( Exception e )
        {
            this.Logger?.LogException( e );
        }

        GC.SuppressFinalize( this );
    }

    // ReSharper disable InconsistentlySynchronizedField
    /// <summary>
    /// Waits until all background tasks have completed. This method loops until no tasks remain,
    /// ensuring that tasks scheduled during the completion of other tasks are also awaited.
    /// </summary>
    public async Task WhenBackgroundTasksCompletedAsync( CancellationToken cancellationToken )
    {
        while ( true )
        {
            var tasks = this._backgroundTasks.Values.ToArray();

            if ( tasks.Length == 0 )
            {
                return;
            }

            await Task.WhenAll( tasks.Select( t => t.Task ) )
                .WithCancellation( cancellationToken )
                .WarnIfLongAsync(
                    this.Logger,
                    $"Awaiting for background task(s):{string.Join( ", ", tasks.Select( x => x.Description ) )}",
                    cancellationToken );
        }
    }

    // ReSharper restore once InconsistentlySynchronizedField

    public void Dispose() => this.Dispose( true );

    ~BaseEndpoint()
    {
        // An exception that escapes a finalizer is unhandled and terminates the process, so the finalizer must not throw.
        try
        {
            this.Dispose( false );
        }
        catch ( Exception e )
        {
            // The logger is null when the constructor has failed, and it can be unusable on the finalizer thread.
            try
            {
                this.Logger?.Error?.Log( $"Finalizing the endpoint '{this.PipeName}' failed: {e}" );
            }
            catch
            {
                // The exception cannot be reported.
            }
        }
    }
}