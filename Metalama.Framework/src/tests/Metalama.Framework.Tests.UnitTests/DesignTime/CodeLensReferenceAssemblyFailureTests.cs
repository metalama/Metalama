// Copyright (c) 2020-2025 SharpCrafters s.r.o. and contributors.
// SharpCrafters s.r.o. licenses this file to you under either the MIT license or a proprietary license, depending on the repository from which it was obtained.
// Refer to LICENSE.md in the repository root for complete details.

using Metalama.Framework.DesignTime.CodeLens;
using Metalama.Framework.DesignTime.Rpc.Notifications;
using Metalama.Framework.Engine.CompileTime;
using Metalama.Framework.Engine.Diagnostics;
using Metalama.Framework.Engine.SerializableIds;
using Metalama.Framework.Engine.Pipeline.DesignTime;
using Metalama.Framework.Engine.Services;
using Metalama.Framework.Project;
using Metalama.Framework.Tests.UnitTestHelpers.Mocks;
using Metalama.Framework.Tests.UnitTestHelpers.TestClasses;
using Metalama.Testing.UnitTesting;
using Microsoft.CodeAnalysis;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading.Tasks;
using Xunit;

namespace Metalama.Framework.Tests.UnitTests.DesignTime;

#pragma warning disable VSTHRD200

/// <summary>
/// Tests the CodeLens summary of a project whose compile-time reference assemblies cannot be resolved, which Metalama reports
/// as <c>LAMA0082</c>. The failure happens before the pipeline is configured, so the pipeline records it in its state. See #2453.
/// </summary>
public sealed class CodeLensReferenceAssemblyFailureTests : DesignTimeTestBase
{
    private static Diagnostic CreateReferenceAssemblyBuildFailure()
        => GeneralDiagnosticDescriptors.ReferenceAssemblyBuildFailed.CreateRoslynDiagnostic(
            null,
            ("TempProject.csproj", 1, "It reported the following errors: error NETSDK1045.", "Probable cause.", "msbuild.binlog") );

    private readonly SwitchableCompileTimeAssemblyLocatorProvider _locatorProvider = new();

    public CodeLensReferenceAssemblyFailureTests( ITestOutputHelper? testOutputHelper ) : base( testOutputHelper ) { }

    protected override void ConfigureServices( IAdditionalServiceCollection services )
    {
        base.ConfigureServices( services );
        services.AddGlobalService( provider => new TestWorkspaceProvider( provider ) );
        services.AddGlobalService<ICompileTimeAssemblyLocatorProvider>( _ => this._locatorProvider, allowOverride: true );
    }

    [Fact]
    public async Task SummaryIsUnavailableUntilTheReferenceAssembliesAreResolved()
    {
        using var testContext = this.CreateTestContext();
        using TestDesignTimeAspectPipelineFactory factory = new( testContext );

        const string code = """
                            using Metalama.Framework.Aspects;

                            public class MyAspect : TypeAspect { }

                            [MyAspect]
                            public class C { }
                            """;

        var workspaceProvider = factory.ServiceProvider.GetRequiredService<TestWorkspaceProvider>();
        var projectKey = workspaceProvider.AddOrUpdateProject( testContext, "project", new Dictionary<string, string> { ["code.cs"] = code } );
        var compilation = (await workspaceProvider.GetCompilationAsync( projectKey, testContext.CancellationToken ))!;
        var symbolId = compilation.GetTypeByMetadataName( "C" )!.GetSerializableId();

        var pipeline = factory.CreatePipeline( compilation );
        var codeLensService = new CodeLensServiceImpl( factory.ServiceProvider );

        // CodeLens refreshes its indicators when it receives a notification. The handler is held in a local variable, because the
        // event hub references its handlers weakly.
        var notifications = new ConcurrentQueue<CompilationResultChangedEventData>();
        Action<CompilationResultChangedEventData> handler = notifications.Enqueue;
        factory.EventHub.CompilationResultChangedEvent.RegisterHandler( handler );

        // The reference assemblies cannot be resolved.
        this._locatorProvider.MustFail = true;

        Assert.False( (await pipeline.ExecuteAsync( compilation, AsyncExecutionContext.Get() )).IsSuccessful );
        Assert.Same( CodeLensSummary.PipelineFailed, await codeLensService.GetCodeLensSummaryAsync( projectKey, symbolId, default ) );

        // The failure concerns every document, so the notification covers the whole project.
        Assert.Contains( notifications, n => n.ProjectKey == projectKey && !n.IsPartialCompilation );
        var notificationCountAfterFailure = notifications.Count;

        // The environment is repaired.
        this._locatorProvider.MustFail = false;

        Assert.True( (await pipeline.ExecuteAsync( compilation, AsyncExecutionContext.Get() )).IsSuccessful );
        Assert.Equal( "1 aspect", (await codeLensService.GetCodeLensSummaryAsync( projectKey, symbolId, default )).Description );
        Assert.Contains( notifications.Skip( notificationCountAfterFailure ), n => n.ProjectKey == projectKey && !n.IsPartialCompilation );

        GC.KeepAlive( handler );
    }

    private sealed class SwitchableCompileTimeAssemblyLocatorProvider : ICompileTimeAssemblyLocatorProvider
    {
        public bool MustFail { get; set; }

        public bool TryGetInstance(
            in ProjectServiceProvider serviceProvider,
            IDiagnosticAdder diagnostics,
            [NotNullWhen( true )] out CompileTimeAssemblyLocator? locator )
        {
            if ( this.MustFail )
            {
                diagnostics.Report( CreateReferenceAssemblyBuildFailure() );
                locator = null;

                return false;
            }

            return ((ICompileTimeAssemblyLocatorProvider) TestingServices.CompileTimeAssemblyLocatorProvider).TryGetInstance( serviceProvider, diagnostics, out locator );
        }

        public CompileTimeAssemblyLocator GetInstance( in ProjectServiceProvider serviceProvider )
            => this.MustFail
                ? throw new DiagnosticException( CreateReferenceAssemblyBuildFailure() )
                : ((ICompileTimeAssemblyLocatorProvider) TestingServices.CompileTimeAssemblyLocatorProvider).GetInstance( serviceProvider );
    }
}
