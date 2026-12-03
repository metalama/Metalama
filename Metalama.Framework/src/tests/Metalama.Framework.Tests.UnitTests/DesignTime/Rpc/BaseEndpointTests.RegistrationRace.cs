// Copyright (c) 2020-2025 SharpCrafters s.r.o. and contributors.
// SharpCrafters s.r.o. licenses this file to you under either the MIT license or a proprietary license, depending on the repository from which it was obtained.
// Refer to LICENSE.md in the repository root for complete details.

#pragma warning disable VSTHRD003 // Avoid awaiting foreign Tasks - acceptable in test code

using Metalama.Framework.Engine.Utilities.Threading;
using System;
using System.Threading.Tasks;
using Xunit;

// ReSharper disable AccessToDisposedClosure

namespace Metalama.Framework.Tests.UnitTests.DesignTime.Rpc;

public sealed partial class BaseEndpointTests
{
    /// <summary>
    /// Regression test for #2442. The body of a background task can run, and can signal other threads, before
    /// <c>ExecuteBackgroundTask</c> returns. The test suspends the scheduling thread right after the task has started,
    /// while the task body is still running, and asserts that <c>WhenBackgroundTasksCompletedAsync</c> already sees the task.
    /// Before the fix, the task was registered only after <c>Task.Run</c> returned, so <c>WhenBackgroundTasksCompletedAsync</c>
    /// found no task and completed immediately.
    /// </summary>
    [Fact]
    public async Task ExecuteBackgroundTask_TaskRunningBeforeSchedulingReturns_IsAwaited()
    {
        using var testContext = this.CreateRpcTestContext();
        var ct = testContext.CancellationToken;

        // ReSharper disable once UseAwaitUsing
        using var cancellationRegistration = ct.Register( () => testContext.SyncProvider.ReleaseAll() );

        var pipeName = $"{nameof(BaseEndpointTests)}_{Guid.NewGuid()}";

        using var endpoint = new TestServerEndpoint( testContext.ServiceProvider, pipeName );

        const string description = "RegistrationRaceTask";
        var afterBackgroundTaskStarted = $"BaseEndpoint.AfterBackgroundTaskStarted:{description}";

        var taskStarted = new TaskCompletionSource<bool>( TaskCreationOptions.RunContinuationsAsynchronously );
        var taskBlocker = new TaskCompletionSource<bool>( TaskCreationOptions.RunContinuationsAsynchronously );

        // (1) Schedule the task from another thread. The scheduling thread is suspended at AfterBackgroundTaskStarted,
        // after the task has started.
        testContext.SyncProvider.EnableSyncPoint( afterBackgroundTaskStarted );

        var schedulingTask = Task.Run(
            () => endpoint.ExecuteBackgroundTaskForTest(
                async _ =>
                {
                    taskStarted.SetResult( true );
                    await taskBlocker.Task.WithCancellation( ct );
                },
                description ),
            ct );

        await testContext.SyncProvider.WaitForSyncPointReachedAsync( afterBackgroundTaskStarted, ct );

        // (2) The task body is running and has signaled this thread. The scheduling thread has not returned yet.
        await taskStarted.Task.WithCancellation( ct );

        // (3) The task is still running, so WhenBackgroundTasksCompletedAsync must not complete.
        var waitTask = endpoint.WhenBackgroundTasksCompletedAsync( ct );

        Assert.False(
            waitTask.IsCompleted,
            "WhenBackgroundTasksCompletedAsync completed while a background task was running: the task was not registered before it started." );

        // (4) Release the scheduling thread and the task.
        testContext.SyncProvider.ReleaseSyncPoint( afterBackgroundTaskStarted );
        await schedulingTask.WithCancellation( ct );

        taskBlocker.SetResult( true );
        await waitTask.WithCancellation( ct );
    }
}
