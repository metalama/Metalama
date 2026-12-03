// Copyright (c) 2020-2025 SharpCrafters s.r.o. and contributors.
// SharpCrafters s.r.o. licenses this file to you under either the MIT license or a proprietary license, depending on the repository from which it was obtained.
// Refer to LICENSE.md in the repository root for complete details.

using Metalama.Framework.DesignTime.Pipeline;
using Metalama.Framework.DesignTime.Rpc.Notifications;
using Metalama.Framework.Tests.UnitTestHelpers.Mocks;
using Metalama.Framework.Tests.UnitTestHelpers.TestClasses;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using Xunit;

namespace Metalama.Framework.Tests.UnitTests.DesignTime.Pipeline;

/// <summary>
/// Tests the <c>CompilationResultChanged</c> notifications that <see cref="DesignTimeAspectPipeline"/> publishes
/// through <see cref="AnalysisProcessEventHub"/>.
/// </summary>
/// <remarks>
/// Roslyn creates a new <see cref="Compilation"/> instance for each analyzer run, even when no document has changed.
/// The pipeline must not report such an instance as a change (issue #2440).
/// </remarks>
public sealed class CompilationResultChangedNotificationTests : DesignTimePipelineTestsBase
{
    private const string _aspectCode = """
                                       using Metalama.Framework.Aspects;

                                       public class Aspect : OverrideMethodAspect
                                       {
                                           public override dynamic? OverrideMethod() => meta.Proceed();
                                       }
                                       """;

    private const string _targetCode = "public class Target { [Aspect] void Method() {} }";

    public CompilationResultChangedNotificationTests( ITestOutputHelper logger ) : base( logger ) { }

    /// <summary>
    /// Executes the pipeline on new <see cref="Compilation"/> instances that share all syntax trees with the
    /// compilation already processed, and asserts that no notification is published.
    /// </summary>
    [Fact]
    public void NewCompilationInstanceWithSameSyntaxTreesDoesNotPublish()
    {
        using var testContext = this.CreateTestContext();

        var compilation = testContext.CreateCSharpCompilation(
            new Dictionary<string, string> { ["Aspect.cs"] = _aspectCode, ["Target.cs"] = _targetCode } );

        using var factory = new TestDesignTimeAspectPipelineFactory( testContext );
        var pipeline = factory.CreatePipeline( compilation );

        // The first execution processes the project and is expected to publish a notification.
        Assert.True( factory.TryExecute( testContext.ProjectOptions, compilation, default, out _ ) );

        var recorder = new NotificationRecorder( factory.EventHub );

        // Each iteration simulates an analyzer run of Roslyn on an unchanged project.
        for ( var i = 0; i < 3; i++ )
        {
            var sameContentCompilation = compilation.Clone();

            Assert.NotSame( compilation, sameContentCompilation );
            Assert.True( factory.TryExecute( testContext.ProjectOptions, sameContentCompilation, default, out _ ) );
        }

        this.TestOutput.WriteLine( $"Pipeline status: {pipeline.Status}, executions: {pipeline.PipelineExecutionCount}." );
        recorder.WriteTo( this.TestOutput );

        Assert.Empty( recorder.Notifications );

        GC.KeepAlive( recorder );
    }

    /// <summary>
    /// Executes the pipeline on a compilation where one syntax tree has changed, and asserts that the published
    /// notification is partial and reports the path of that tree.
    /// </summary>
    /// <remarks>
    /// This test checks that the fix for the unchanged case does not suppress the notification of a real change.
    /// </remarks>
    [Fact]
    public void ChangedSyntaxTreeIsPublished()
    {
        using var testContext = this.CreateTestContext();

        var compilation = testContext.CreateCSharpCompilation(
            new Dictionary<string, string> { ["Aspect.cs"] = _aspectCode, ["Target.cs"] = _targetCode } );

        using var factory = new TestDesignTimeAspectPipelineFactory( testContext );
        factory.CreatePipeline( compilation );

        Assert.True( factory.TryExecute( testContext.ProjectOptions, compilation, default, out _ ) );

        // Execute a second time on an unchanged compilation so that the pipeline has reached its steady state.
        Assert.True( factory.TryExecute( testContext.ProjectOptions, compilation.Clone(), default, out _ ) );

        var recorder = new NotificationRecorder( factory.EventHub );

        var oldTree = compilation.SyntaxTrees.Single( t => t.FilePath.EndsWith( "Target.cs", StringComparison.Ordinal ) );

        var newTree = CSharpSyntaxTree.ParseText(
            "public class Target { [Aspect] void Method() {} void OtherMethod() {} }",
            (CSharpParseOptions) oldTree.Options,
            oldTree.FilePath,
            cancellationToken: TestContext.Current.CancellationToken );

        var changedCompilation = compilation.ReplaceSyntaxTree( oldTree, newTree );

        Assert.True( factory.TryExecute( testContext.ProjectOptions, changedCompilation, default, out _ ) );

        recorder.WriteTo( this.TestOutput );

        var notification = Assert.Single( recorder.Notifications );
        Assert.True( notification.IsPartialCompilation );
        Assert.Equal( [oldTree.FilePath], notification.SyntaxTreePaths );

        GC.KeepAlive( recorder );
    }

    /// <summary>
    /// Executes the pipeline on a compilation from which one syntax tree has been removed, and asserts that the published
    /// notification is partial and reports the path of the removed tree.
    /// </summary>
    /// <remarks>
    /// No remaining syntax tree depends on the removed one, so the partial compilation that the pipeline processes has no
    /// syntax tree. The path of the removed tree is what distinguishes this notification from the absence of change.
    /// </remarks>
    [Fact]
    public void RemovedSyntaxTreeIsPublished()
    {
        using var testContext = this.CreateTestContext();

        var compilation = testContext.CreateCSharpCompilation(
            new Dictionary<string, string>
            {
                ["Aspect.cs"] = _aspectCode, ["Target.cs"] = _targetCode, ["Independent.cs"] = "public class Independent { }"
            } );

        using var factory = new TestDesignTimeAspectPipelineFactory( testContext );
        factory.CreatePipeline( compilation );

        Assert.True( factory.TryExecute( testContext.ProjectOptions, compilation, default, out _ ) );
        Assert.True( factory.TryExecute( testContext.ProjectOptions, compilation.Clone(), default, out _ ) );

        var recorder = new NotificationRecorder( factory.EventHub );

        var removedTree = compilation.SyntaxTrees.Single( t => t.FilePath.EndsWith( "Independent.cs", StringComparison.Ordinal ) );
        var reducedCompilation = compilation.RemoveSyntaxTrees( removedTree );

        Assert.True( factory.TryExecute( testContext.ProjectOptions, reducedCompilation, default, out var result ) );

        recorder.WriteTo( this.TestOutput );

        var notification = Assert.Single( recorder.Notifications );
        Assert.True( notification.IsPartialCompilation );
        Assert.Equal( [removedTree.FilePath], notification.SyntaxTreePaths );

        // The results of the removed tree must be discarded from the cache.
        Assert.DoesNotContain( result.Result.SyntaxTreeResults.Keys, k => k.Path == removedTree.FilePath );

        GC.KeepAlive( recorder );
    }

    /// <summary>
    /// Records the <c>CompilationResultChanged</c> notifications published by an <see cref="AnalysisProcessEventHub"/>.
    /// </summary>
    /// <remarks>
    /// The event hub references its handlers through weak references, so the test must keep the recorder alive until
    /// its last assertion.
    /// </remarks>
    private sealed class NotificationRecorder
    {
        private readonly ConcurrentQueue<CompilationResultChangedEventData> _notifications = new();

        /// <summary>
        /// The handler is stored in a field so that it remains reachable while the recorder is reachable.
        /// </summary>
        private readonly Action<CompilationResultChangedEventData> _handler;

        public NotificationRecorder( AnalysisProcessEventHub eventHub )
        {
            this._handler = this._notifications.Enqueue;
            eventHub.CompilationResultChangedEvent.RegisterHandler( this._handler );
        }

        public IReadOnlyList<CompilationResultChangedEventData> Notifications => this._notifications.ToList();

        public void WriteTo( ITestOutputHelper output )
        {
            foreach ( var notification in this._notifications )
            {
                output.WriteLine(
                    $"CompilationResultChanged: IsPartialCompilation={notification.IsPartialCompilation}, SyntaxTreePaths=[{string.Join( ", ", notification.SyntaxTreePaths )}]" );
            }
        }
    }
}
