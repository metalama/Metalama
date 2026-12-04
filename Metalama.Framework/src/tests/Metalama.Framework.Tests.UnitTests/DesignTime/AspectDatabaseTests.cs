// Copyright (c) 2020-2025 SharpCrafters s.r.o. and contributors.
// SharpCrafters s.r.o. licenses this file to you under either the MIT license or a proprietary license, depending on the repository from which it was obtained.
// Refer to LICENSE.md in the repository root for complete details.

using Metalama.Compiler;
using Metalama.Framework.Code;
using Metalama.Framework.DesignTime.AspectExplorer;
using Metalama.Framework.DesignTime.Pipeline;
using Metalama.Framework.Engine;
using Metalama.Framework.Engine.CodeModel;
using Metalama.Framework.Engine.Options;
using Metalama.Framework.Engine.Pipeline.DesignTime;
using Metalama.Framework.Engine.Services;
using Metalama.Framework.Tests.UnitTestHelpers.MemoryLeaks;
using Metalama.Framework.Tests.UnitTestHelpers.Mocks;
using Metalama.Framework.Tests.UnitTestHelpers.TestClasses;
using Metalama.Testing.UnitTesting;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

// ReSharper disable AccessToDisposedClosure
// ReSharper disable ParameterOnlyUsedForPreconditionCheck.Local

namespace Metalama.Framework.Tests.UnitTests.DesignTime;

#pragma warning disable VSTHRD200

public sealed class AspectDatabaseTests( ITestOutputHelper testOutputHelper ) : DesignTimeTestBase( testOutputHelper )
{
    protected override void ConfigureServices( IAdditionalServiceCollection services )
    {
        base.ConfigureServices( services );
        services.AddGlobalService( provider => new TestWorkspaceProvider( provider ) );
    }

    private static void AssertAspectClasses( IEnumerable<string> expected, IEnumerable<string> actual ) => Assert.Equal( expected, actual.OrderBy( id => id ) );

    private static void AssertAspectInstances( IEnumerable<string> expected, IEnumerable<AspectDatabaseAspectInstance> actual )
        => Assert.Equal( expected, actual.Select( aspectInstance => aspectInstance.TargetDeclarationId ).OrderBy( s => s ) );

    private static void AssertAspectTransformations( IEnumerable<string> expected, IEnumerable<AspectDatabaseAspectInstance> actual )
        => Assert.Equal(
            expected,
            actual.SelectMany( i => i.Transformations ).Select( aspectTransformation => aspectTransformation.Description ).OrderBy( s => s ) );

    [Fact]
    public async Task BasicTest()
    {
        const string code =
            """
            using Metalama.Framework.Advising;
            using Metalama.Framework.Aspects;
            using Metalama.Framework.Code;
            using Metalama.Framework.Fabrics;
            using System;
            using System.Linq;

            [Inheritable]
            class Aspect : TypeAspect { }

            class ParentAspect : TypeAspect
            {
                public override void BuildAspect(IAspectBuilder<INamedType> builder)
                {
                    builder.AddAspect<Aspect>();
                }
            }

            [Aspect]
            class AttributeTarget;

            [ParentAspect]
            class ParentTarget;

            class DerivedClass : AttributeTarget;
            """;

        using var testContext = this.CreateTestContext();
        using TestDesignTimeAspectPipelineFactory factory = new( testContext );

        var workspaceProvider = factory.ServiceProvider.GetRequiredService<TestWorkspaceProvider>();
        var projectKey = workspaceProvider.AddOrUpdateProject( testContext, "project", new Dictionary<string, string> { ["code.cs"] = code } );

        var aspectDatabase = new AspectDatabase( factory.ServiceProvider );

        Assert.True( await aspectDatabase.HasValidConfigurationAsync( projectKey, testContext.CancellationToken ) );

        var aspectClasses = await aspectDatabase.GetAspectClassesAsync( projectKey, testContext.CancellationToken );

        AssertAspectClasses(
            [
                "Y:global::Aspect",
                "Y:global::ParentAspect"
            ],
            aspectClasses );

        var aspectInstances = await aspectDatabase.GetAspectInstancesAsync(
            projectKey,
            "project",
            new SerializableTypeId( "Y:global::Aspect" ),
            CancellationToken.None );

        AssertAspectInstances(
            [
                "T:AttributeTarget",
                "T:DerivedClass",
                "T:DerivedClass",
                "T:ParentTarget"
            ],
            aspectInstances );
    }

    [Fact]
    public async Task TransformationsTest()
    {
        const string code = """
                            using Metalama.Framework.Advising;
                            using Metalama.Framework.Aspects; 
                            using Metalama.Framework.Code;
                            using Metalama.Framework.Code.DeclarationBuilders;
                            using System;
                            using System.Linq;

                            [assembly: CompilationAttribute]
                            [assembly: AspectOrder( AspectOrderDirection.RunTime, typeof(MethodAspect), typeof(Aspect))]

                            class MethodAspect : OverrideMethodAspect
                            {
                                public override dynamic? OverrideMethod()
                                {
                                    return meta.Proceed();
                                }
                            }

                            class Aspect : TypeAspect
                            {
                                public override void BuildAspect(IAspectBuilder<INamedType> builder)
                                {
                                    base.BuildAspect(builder);

                                    if (builder.Target.Methods.OfName("M").FirstOrDefault() is { } method)
                                    {
                                        //builder.Advice.Override(method, nameof(Template));
                                        builder.With(method).AddAspect<MethodAspect>();
                                    }

                                    if (builder.Target.Constructors.OfExactSignature(Array.Empty<IType>()) is { } constructor)
                                    {
                                        builder.Advice.IntroduceParameter(constructor, "p", typeof(int), TypedConstant.Create(0));
                                    }
                                }

                                [Introduce]
                                int i;

                                [Template]
                                void Template() { }
                            }

                            class CompilationAttribute : CompilationAspect
                            {
                                public override void BuildAspect(IAspectBuilder<ICompilation> builder)
                                {
                                    base.BuildAspect(builder);

                                    builder.IntroduceAttribute( AttributeConstruction.Create(typeof(MyAttribute)));
                                }
                            }

                            class MyAttribute : Attribute { }

                            [Aspect]
                            class Target
                            {
                                void M() { }
                            }
                            """;

        using var testContext = this.CreateTestContext();
        using TestDesignTimeAspectPipelineFactory factory = new( testContext );

        var workspaceProvider = factory.ServiceProvider.GetRequiredService<TestWorkspaceProvider>();
        var projectKey = workspaceProvider.AddOrUpdateProject( testContext, "project", new Dictionary<string, string> { ["code.cs"] = code } );

        var aspectDatabase = new AspectDatabase( factory.ServiceProvider );

        Assert.True( await aspectDatabase.HasValidConfigurationAsync( projectKey, testContext.CancellationToken ) );

        var aspectInstances = await aspectDatabase.GetAspectInstancesAsync(
            projectKey,
            "project",
            new SerializableTypeId( "Y:global::Aspect" ),
            CancellationToken.None );

        AssertAspectTransformations(
            [
                "Add the 'MethodAspect' aspect to 'Target.M()'.",
                "Introduce constructor 'Target()' into type 'Target'.",
                "Introduce field 'i' into type 'Target'.",
                "Introduce parameter 'p' into constructor 'Target.Target()'."
            ],
            aspectInstances );

        var compilationInstances = await aspectDatabase.GetAspectInstancesAsync(
            projectKey,
            "project",
            new SerializableTypeId( "Y:global::CompilationAttribute" ),
            CancellationToken.None );

        AssertAspectTransformations(
            ["Introduce attribute of type 'MyAttribute' into 'project'"],
            compilationInstances );
    }

    [Fact]
    public async Task EventsTest()
    {
        const string aspect =
            """
            using Metalama.Framework.Advising;
            using Metalama.Framework.Aspects; 
            using Metalama.Framework.Code;
            using Metalama.Framework.Fabrics;
            using System;
            using System.Linq;

            class Aspect : TypeAspect { }

            [Aspect]
            class Target;
            """;

        const string anotherAspect =
            """
            using Metalama.Framework.Advising;
            using Metalama.Framework.Aspects; 

            class AnotherAspect : TypeAspect { }
            """;

        const string newTarget =
            """
            [Aspect]
            class NewTarget;
            """;

        using var testContext = this.CreateTestContext();
        using TestDesignTimeAspectPipelineFactory factory = new( testContext );

        var workspaceProvider = factory.ServiceProvider.GetRequiredService<TestWorkspaceProvider>();

        Dictionary<string, string> code = new() { ["aspect.cs"] = aspect };

        var projectKey = workspaceProvider.AddOrUpdateProject( testContext, "project", code );

        var aspectDatabase = new AspectDatabase( factory.ServiceProvider );

        var aspectClasses = await aspectDatabase.GetAspectClassesAsync( projectKey, CancellationToken.None );

        AssertAspectClasses( ["Y:global::Aspect"], aspectClasses );

        var aspectClassesChanges = 0;
        aspectDatabase.AspectClassesChanged += _ => aspectClassesChanges++;

        code.Add( "another.cs", anotherAspect );

        workspaceProvider.AddOrUpdateProject( testContext, "project", code );

        Assert.True( factory.ServiceProvider.GetRequiredService<DesignTimeAspectPipelineFactory>().TryGetPipeline( projectKey, out var pipeline ) );

        // Have to recompute configuration to get the event raised.
        await pipeline.GetConfigurationAsync(
            PartialCompilation.CreateComplete( await workspaceProvider.GetCompilationAsync( projectKey, testContext.CancellationToken ).AssertNotNullAsync() ).AssertNotNull(),
            ignoreStatus: true,
            AsyncExecutionContext.Get(),
            default );

        Assert.Equal( 1, aspectClassesChanges );

        aspectClasses = await aspectDatabase.GetAspectClassesAsync( projectKey, CancellationToken.None );

        AssertAspectClasses(
            [
                "Y:global::AnotherAspect",
                "Y:global::Aspect"
            ],
            aspectClasses );

        var aspectClass = new SerializableTypeId( "Y:global::Aspect" );

        var aspectInstances = await aspectDatabase.GetAspectInstancesAsync( projectKey, "project", aspectClass, CancellationToken.None );

        AssertAspectInstances( ["T:Target"], aspectInstances );

        var aspectInstancesChanges = 0;
        aspectDatabase.AspectInstancesChanged += _ => aspectInstancesChanges++;

        code.Add( "new.cs", newTarget );

        workspaceProvider.AddOrUpdateProject( testContext, "project", code );

        // Have to re-execute to get the event raised.
        await pipeline.ExecuteAsync( await workspaceProvider.GetCompilationAsync( projectKey, testContext.CancellationToken ).AssertNotNullAsync(), AsyncExecutionContext.Get() );

        Assert.Equal( 1, aspectClassesChanges );
        Assert.Equal( 1, aspectInstancesChanges );

        aspectInstances = await aspectDatabase.GetAspectInstancesAsync( projectKey, "project", aspectClass, CancellationToken.None );

        AssertAspectInstances( ["T:NewTarget", "T:Target"], aspectInstances );
    }

    [Fact]
    public async Task MultipleAspectsSameNameTest()
    {
        static string GetCode( int i )
            => $$"""
                 using Metalama.Framework.Advising;
                 using Metalama.Framework.Aspects; 
                 using Metalama.Framework.Code;

                 class Aspect : OverrideMethodAspect
                 {
                     public override dynamic? OverrideMethod()
                     {
                         return meta.Proceed();
                     }
                 }

                 class Target{{i}}
                 {
                     [Aspect]
                     void M() { }
                 }
                 """;

        using var testContext = this.CreateTestContext();
        using TestDesignTimeAspectPipelineFactory factory = new( testContext );

        var workspaceProvider = factory.ServiceProvider.GetRequiredService<TestWorkspaceProvider>();

        var projectKey1 = workspaceProvider.AddOrUpdateProject( testContext, "project1", new Dictionary<string, string> { ["code1.cs"] = GetCode( 1 ) } );
        var projectKey2 = workspaceProvider.AddOrUpdateProject( testContext, "project2", new Dictionary<string, string> { ["code2.cs"] = GetCode( 2 ) } );

        var aspectDatabase = new AspectDatabase( factory.ServiceProvider );

        var aspectClasses1 = await aspectDatabase.GetAspectClassesAsync( projectKey1, CancellationToken.None );
        AssertAspectClasses( ["Y:global::Aspect"], aspectClasses1 );

        var aspectClasses2 = await aspectDatabase.GetAspectClassesAsync( projectKey2, CancellationToken.None );
        AssertAspectClasses( ["Y:global::Aspect"], aspectClasses2 );

        var aspectInstances1 = await aspectDatabase.GetAspectInstancesAsync(
            projectKey1,
            "project1",
            new SerializableTypeId( "Y:global::Aspect" ),
            CancellationToken.None );

        AssertAspectInstances( ["M:Target1.M"], aspectInstances1 );

        var aspectInstances2 = await aspectDatabase.GetAspectInstancesAsync(
            projectKey2,
            "project2",
            new SerializableTypeId( "Y:global::Aspect" ),
            CancellationToken.None );

        AssertAspectInstances( ["M:Target2.M"], aspectInstances2 );
    }

    [Fact]
    public async Task IntroduceParameterTransformation()
    {
        const string code =
            """
            using Metalama.Framework.Advising;
            using Metalama.Framework.Aspects; 
            using Metalama.Framework.Code;
            using System.Linq;

            class MyAspect : TypeAspect
            {
                public override void BuildAspect(IAspectBuilder<INamedType> builder)
                {
                    base.BuildAspect(builder);

                    builder.Advice.IntroduceParameter(builder.Target.Constructors.Single(), "p", typeof(int), TypedConstant.Create(0));
                }
            }

            [MyAspect]
            class WithoutCtor
            {
            }

            [MyAspect]
            class WithCtor
            {
                public WithCtor()
                {
                }
            }
            """;

        using var testContext = this.CreateTestContext();
        using TestDesignTimeAspectPipelineFactory factory = new( testContext );

        var workspaceProvider = factory.ServiceProvider.GetRequiredService<TestWorkspaceProvider>();
        var projectKey = workspaceProvider.AddOrUpdateProject( testContext, "project", new Dictionary<string, string> { ["code.cs"] = code } );

        var aspectDatabase = new AspectDatabase( factory.ServiceProvider );

        var aspectInstances = await aspectDatabase.GetAspectInstancesAsync(
            projectKey,
            "project",
            new SerializableTypeId( "Y:global::MyAspect" ),
            CancellationToken.None );

#pragma warning disable IDE0053 // Use expression body for lambda expression
        Assert.Collection(
            aspectInstances.OrderBy( i => i.TargetDeclarationId ),
            aspectInstance =>
            {
                Assert.Equal( "T:WithCtor", aspectInstance.TargetDeclarationId );

                Assert.Collection(
                    aspectInstance.Transformations,
                    transformation =>
                    {
                        Assert.Equal( "Introduce parameter 'p' into constructor 'WithCtor.WithCtor()'.", transformation.Description );
                        Assert.Equal( "M:WithCtor.#ctor", transformation.TargetDeclarationId );
                    } );
            },
            aspectInstance =>
            {
                Assert.Equal( "T:WithoutCtor", aspectInstance.TargetDeclarationId );

                Assert.Collection(
                    aspectInstance.Transformations.OrderBy( i => i.TargetDeclarationId ),
                    transformation =>
                    {
                        Assert.Equal( "Introduce parameter 'p' into constructor 'WithoutCtor.WithoutCtor()'.", transformation.Description );
                        Assert.Equal( "M:WithoutCtor.#ctor", transformation.TargetDeclarationId );
                    },
                    transformation =>
                    {
                        Assert.Equal( "Introduce constructor 'WithoutCtor()' into type 'WithoutCtor'.", transformation.Description );
                    } );
            } );
#pragma warning restore IDE0053
    }

    [Fact]
    public async Task ContractTest()
    {
        const string code =
            """
            using Metalama.Framework.Aspects;
            using Metalama.Framework.Code;
            using System;

            internal class NotNullAttribute : ContractAspect
            {
                public override void Validate( dynamic? value )
                {
                    if (value is null)
                    {
                        throw new ArgumentNullException();
                    }
                }
            }

            class Target
            {
                public Target([NotNull] string s) { }

                [NotNull]
                public string this[[NotNull] string s] => s;

                [NotNull]
                public string Name { get; set; }

                [return: NotNull]
                string M([NotNull] string s) => s;
            }
            """;

        using var testContext = this.CreateTestContext();
        using TestDesignTimeAspectPipelineFactory factory = new( testContext );

        var workspaceProvider = factory.ServiceProvider.GetRequiredService<TestWorkspaceProvider>();
        var projectKey = workspaceProvider.AddOrUpdateProject( testContext, "project", new Dictionary<string, string> { ["code.cs"] = code } );

        var aspectDatabase = new AspectDatabase( factory.ServiceProvider );

        var aspectInstances = await aspectDatabase.GetAspectInstancesAsync(
            projectKey,
            "project",
            new SerializableTypeId( "Y:global::NotNullAttribute" ),
            CancellationToken.None );

        Assert.NotNull( aspectInstances );

        AssertAspectInstances(
            [
                "M:Target.#ctor(System.String);Parameter=0",
                "M:Target.M(System.String)~System.String",
                "M:Target.M(System.String)~System.String;Parameter=0",
                "P:Target.Item(System.String)",
                "P:Target.Item(System.String);Parameter=0",
                "P:Target.Name"
            ],
            aspectInstances );

        AssertAspectTransformations(
            [
                "Add contract to indexer 'Target.this[string]'",
                "Add contract to parameter 's' of constructor 'Target.Target(string)'",
                "Add contract to parameter 's' of indexer 'Target.this[string]'",
                "Add contract to parameter 's' of method 'Target.M(string)'",
                "Add contract to property 'Name'",
                "Add contract to return value of method 'Target.M(string)'"
            ],
            aspectInstances );
    }

    [Fact]
    public async Task ContractReturnParameterAndKeywordParamNameTest()
    {
        const string code =
            """
            using Metalama.Framework.Aspects;
            using Metalama.Framework.Code;
            using System;

            internal class NotNullAttribute : ContractAspect
            {
                public override void Validate( dynamic? value )
                {
                    if (value is null)
                    {
                        throw new ArgumentNullException();
                    }
                }
            }

            class Target
            {
                [return: NotNull]
                string M([NotNull] string @return) => @return;
            }
            """;

        using var testContext = this.CreateTestContext();
        using TestDesignTimeAspectPipelineFactory factory = new( testContext );

        var workspaceProvider = factory.ServiceProvider.GetRequiredService<TestWorkspaceProvider>();
        var projectKey = workspaceProvider.AddOrUpdateProject( testContext, "project", new Dictionary<string, string> { ["code.cs"] = code } );

        var aspectDatabase = new AspectDatabase( factory.ServiceProvider );

        var aspectInstances = await aspectDatabase.GetAspectInstancesAsync(
            projectKey,
            "project",
            new SerializableTypeId( "Y:global::NotNullAttribute" ),
            CancellationToken.None );

        Assert.NotNull( aspectInstances );

        // Both the return parameter contract and the @return parameter contract should be present
        // with distinct target declaration IDs.
        AssertAspectInstances(
            [
                "M:Target.M(System.String)~System.String",
                "M:Target.M(System.String)~System.String;Parameter=0"
            ],
            aspectInstances );

        // The display strings should differentiate between the return value and the @return parameter.
        // The parameter named @return should display with the @ prefix to distinguish it from the return value.
        AssertAspectTransformations(
            [
                "Add contract to parameter '@return' of method 'Target.M(string)'",
                "Add contract to return value of method 'Target.M(string)'"
            ],
            aspectInstances );
    }

    [Fact]
    public async Task AddThroughFabricTest()
    {
        const string code =
            """
            using Metalama.Framework.Advising;
            using Metalama.Framework.Aspects;
            using Metalama.Framework.Code;
            using Metalama.Framework.Fabrics;
            using System;
            using System.Linq;

            [Inheritable]
            class Aspect : TypeAspect { }

            class ParentAspect : TypeAspect
            {
                public override void BuildAspect(IAspectBuilder<INamedType> builder)
                {
                    builder.Outbound.AddAspect<Aspect>();
                }
            }

            class Fabric : ProjectFabric
            {
                public override void AmendProject(IProjectAmender amender)
                {
                    amender
                        .Select(compilation => compilation.Types.OfName(nameof(FabricTarget)).Single())
                        .AddAspect<Aspect>();
                }
            }

            [Aspect]
            class AttributeTarget;

            [ParentAspect]
            class ParentTarget;

            class FabricTarget;

            class DerivedClass : AttributeTarget;
            """;

        using var testContext = this.CreateTestContext();
        using TestDesignTimeAspectPipelineFactory factory = new( testContext );

        var workspaceProvider = factory.ServiceProvider.GetRequiredService<TestWorkspaceProvider>();
        var projectKey = workspaceProvider.AddOrUpdateProject( testContext, "project", new Dictionary<string, string> { ["code.cs"] = code } );

        var compilation = (await workspaceProvider.GetCompilationAsync( projectKey, testContext.CancellationToken )).AssertNotNull();
        Assert.Empty( compilation.GetDiagnostics( testContext.CancellationToken ).Where( d => d.Severity == DiagnosticSeverity.Error ) );

        var aspectDatabase = new AspectDatabase( factory.ServiceProvider );

        var aspectClasses = await aspectDatabase.GetAspectClassesAsync( projectKey, testContext.CancellationToken );

        AssertAspectClasses(
            [
                "Y:global::Aspect",
                "Y:global::Fabric",
                "Y:global::ParentAspect"
            ],
            aspectClasses );

        var aspectInstances = await aspectDatabase.GetAspectInstancesAsync(
            projectKey,
            "project",
            new SerializableTypeId( "Y:global::Aspect" ),
            testContext.CancellationToken );

        AssertAspectInstances(
            [
                "T:AttributeTarget",
                "T:DerivedClass",
                "T:DerivedClass",
                "T:FabricTarget",
                "T:ParentTarget"
            ],
            aspectInstances );
    }

    [Fact]
    public async Task NoLeakTest()
    {
        const string code =
            """
            using Metalama.Framework.Aspects;

            class Aspect : TypeAspect { }

            [Aspect]
            class AttributeTarget;
            """;

        using var testContext = this.CreateTestContext();
        using TestDesignTimeAspectPipelineFactory factory = new( testContext );

        var workspaceProvider = factory.ServiceProvider.GetRequiredService<TestWorkspaceProvider>();
        var projectKey = workspaceProvider.AddOrUpdateProject( testContext, "project", new Dictionary<string, string> { ["code.cs"] = code } );

        var aspectDatabase = new AspectDatabase( factory.ServiceProvider );

        async Task<WeakReference> GetCompilationAsync() => new( await workspaceProvider.GetCompilationAsync( projectKey, testContext.CancellationToken ) );

        var compilationReference = await GetCompilationAsync();

        async Task UseDatabaseAsync( bool hasInstances )
        {
            Assert.True( await aspectDatabase.HasValidConfigurationAsync( projectKey, testContext.CancellationToken ) );

            var aspectClasses = await aspectDatabase.GetAspectClassesAsync( projectKey, testContext.CancellationToken );

            AssertAspectClasses( ["Y:global::Aspect"], aspectClasses );

            var aspectInstances = await aspectDatabase.GetAspectInstancesAsync(
                projectKey,
                "project",
                new SerializableTypeId( "Y:global::Aspect" ),
                CancellationToken.None );

            AssertAspectInstances( hasInstances ? ["T:AttributeTarget"] : [], aspectInstances );
        }

        await UseDatabaseAsync( true );

        GC.Collect();

        // Compilation should still be referenced at this point.
        Assert.True( compilationReference.IsAlive );

        workspaceProvider.AddOrUpdateProject( testContext, "project", new Dictionary<string, string> { ["code.cs"] = string.Empty } );

        await UseDatabaseAsync( false );

        // The original compilation should no longer be referenced anywhere.
        await MemoryLeakAssert.CollectedAsync(
            compilationReference,
            "The original compilation",
            ("factory", factory),
            ("aspectDatabase", aspectDatabase),
            ("workspaceProvider", workspaceProvider) );
    }

    [Fact]
    public async Task ValidationOnlyFabricNotShownAsUnusedAspectTest()
    {
        const string code =
            """
            using Metalama.Framework.Code;
            using Metalama.Framework.Diagnostics;
            using Metalama.Framework.Fabrics;
            using System.Linq;

            class ValidatingFabric : ProjectFabric
            {
                private static readonly DiagnosticDefinition<IDeclaration> _warning =
                    new( "MY001", Severity.Warning, "Warning on {0}." );

                public override void AmendProject(IProjectAmender amender)
                {
                    amender.SelectMany( x => x.Types.SelectMany( t => t.Methods ) ).ReportDiagnostic( t => _warning.WithArguments( t ) );
                }
            }

            class Target
            {
                void M() { }
            }
            """;

        using var testContext = this.CreateTestContext();
        using TestDesignTimeAspectPipelineFactory factory = new( testContext );

        var workspaceProvider = factory.ServiceProvider.GetRequiredService<TestWorkspaceProvider>();
        var projectKey = workspaceProvider.AddOrUpdateProject( testContext, "project", new Dictionary<string, string> { ["code.cs"] = code } );

        var aspectDatabase = new AspectDatabase( factory.ServiceProvider );

        Assert.True( await aspectDatabase.HasValidConfigurationAsync( projectKey, testContext.CancellationToken ) );

        var aspectClasses = await aspectDatabase.GetAspectClassesAsync( projectKey, testContext.CancellationToken );

        // A fabric that only validates (reports diagnostics) should not appear as an "aspect class"
        // in the Aspect Explorer. It should not be listed among aspect classes.
        // Previously it was listed as an aspect class with no instances, making it falsely appear "unused".
        AssertAspectClasses( [], aspectClasses );
    }

    [Fact]
    public async Task HideFromAspectExplorerTest()
    {
        const string code =
            """
            using Metalama.Framework.Aspects;

            class VisibleAspect : TypeAspect { }

            [EditorExperience( HideFromAspectExplorer = true )]
            class HiddenAspect : TypeAspect { }

            [VisibleAspect]
            class Target1;

            [HiddenAspect]
            class Target2;
            """;

        using var testContext = this.CreateTestContext();
        using TestDesignTimeAspectPipelineFactory factory = new( testContext );

        var workspaceProvider = factory.ServiceProvider.GetRequiredService<TestWorkspaceProvider>();
        var projectKey = workspaceProvider.AddOrUpdateProject( testContext, "project", new Dictionary<string, string> { ["code.cs"] = code } );

        var aspectDatabase = new AspectDatabase( factory.ServiceProvider );

        var aspectClasses = await aspectDatabase.GetAspectClassesAsync( projectKey, testContext.CancellationToken );

        // HiddenAspect should NOT appear in the aspect classes list.
        AssertAspectClasses( ["Y:global::VisibleAspect"], aspectClasses );
    }

    [Fact]
    public async Task HideFromAspectExplorerIsInheritedTest()
    {
        const string code =
            """
            using Metalama.Framework.Aspects;

            [EditorExperience( HideFromAspectExplorer = true )]
            class HiddenBaseAspect : TypeAspect { }

            class DerivedAspect : HiddenBaseAspect { }

            class VisibleAspect : TypeAspect { }

            [DerivedAspect]
            class Target1;

            [VisibleAspect]
            class Target2;
            """;

        using var testContext = this.CreateTestContext();
        using TestDesignTimeAspectPipelineFactory factory = new( testContext );

        var workspaceProvider = factory.ServiceProvider.GetRequiredService<TestWorkspaceProvider>();
        var projectKey = workspaceProvider.AddOrUpdateProject( testContext, "project", new Dictionary<string, string> { ["code.cs"] = code } );

        var aspectDatabase = new AspectDatabase( factory.ServiceProvider );

        var aspectClasses = await aspectDatabase.GetAspectClassesAsync( projectKey, testContext.CancellationToken );

        // DerivedAspect should inherit HideFromAspectExplorer from HiddenBaseAspect and NOT appear.
        AssertAspectClasses( ["Y:global::VisibleAspect"], aspectClasses );
    }

    /// <summary>
    /// Creates a pipeline factory whose project options factory returns <paramref name="projectOptions"/> for every project.
    /// </summary>
    private static TestDesignTimeAspectPipelineFactory CreateFactory( MetalamaTestContext testContext, IProjectOptions projectOptions )
    {
        var serviceProvider = (GlobalServiceProvider) testContext.ServiceProvider.Global.Underlying
            .WithService( new FixedProjectOptionsFactory( projectOptions ), allowOverride: true );

        return new TestDesignTimeAspectPipelineFactory( testContext, serviceProvider );
    }

    /// <summary>
    /// Verifies that no pipeline is created, and that no exception is thrown, for a project whose MSBuild properties did not reach the
    /// compiler. See issue #2444.
    /// </summary>
    [Fact]
    public async Task MissingBuildProperties_ReturnsEmptyResult()
    {
        const string code = "class Aspect : Metalama.Framework.Aspects.TypeAspect { }";

        using var testContext = this.CreateTestContext();
        using var factory = CreateFactory( testContext, new MissingBuildPropertiesProjectOptions( testContext.ProjectOptions ) );

        var workspaceProvider = factory.ServiceProvider.GetRequiredService<TestWorkspaceProvider>();
        var projectKey = workspaceProvider.AddOrUpdateProject( testContext, "project", new Dictionary<string, string> { ["code.cs"] = code } );

        var aspectDatabase = new AspectDatabase( factory.ServiceProvider );

        Assert.False( await aspectDatabase.HasValidConfigurationAsync( projectKey, testContext.CancellationToken ) );
        Assert.Empty( await aspectDatabase.GetAspectClassesAsync( projectKey, testContext.CancellationToken ) );
        Assert.Null( factory.GetOrCreatePipeline( workspaceProvider.GetProject( "project" ), testContext.CancellationToken ) );
    }

    /// <summary>
    /// Verifies that an exception thrown while the pipeline is configured is reported and not passed to the caller, because the caller
    /// is the remote procedure call endpoint used by Aspect Explorer. See issue #2444.
    /// </summary>
    [Fact]
    public async Task ExceptionDuringConfiguration_ReturnsEmptyResult()
    {
        const string code = "class Aspect : Metalama.Framework.Aspects.TypeAspect { }";

        using var testContext = this.CreateTestContext();
        testContext.ExpectsReportedExceptions = true;
        using var factory = CreateFactory( testContext, new ThrowingProjectOptions( testContext.ProjectOptions ) );

        var workspaceProvider = factory.ServiceProvider.GetRequiredService<TestWorkspaceProvider>();
        var projectKey = workspaceProvider.AddOrUpdateProject( testContext, "project", new Dictionary<string, string> { ["code.cs"] = code } );

        var aspectDatabase = new AspectDatabase( factory.ServiceProvider );

        Assert.False( await aspectDatabase.HasValidConfigurationAsync( projectKey, testContext.CancellationToken ) );
        Assert.Empty( await aspectDatabase.GetAspectClassesAsync( projectKey, testContext.CancellationToken ) );

        // Each of the two calls reports the exception once.
        Assert.Equal( 2, testContext.ReportedTelemetryExceptions.Count( e => e.Exception.Message == "Simulated configuration failure." ) );
    }

    /// <summary>
    /// Verifies that an exception thrown while the pipeline is created is reported and not passed to the caller, because the caller
    /// is the remote procedure call endpoint used by Aspect Explorer. See issue #2444.
    /// </summary>
    [Fact]
    public async Task ExceptionDuringPipelineCreation_ReturnsEmptyResult()
    {
        const string code = "class Aspect : Metalama.Framework.Aspects.TypeAspect { }";

        using var testContext = this.CreateTestContext();
        testContext.ExpectsReportedExceptions = true;
        using var factory = CreateFactory( testContext, new ThrowingOnPipelineCreationProjectOptions( testContext.ProjectOptions ) );

        var workspaceProvider = factory.ServiceProvider.GetRequiredService<TestWorkspaceProvider>();
        var projectKey = workspaceProvider.AddOrUpdateProject( testContext, "project", new Dictionary<string, string> { ["code.cs"] = code } );

        var aspectDatabase = new AspectDatabase( factory.ServiceProvider );

        Assert.False( await aspectDatabase.HasValidConfigurationAsync( projectKey, testContext.CancellationToken ) );
        Assert.Empty( await aspectDatabase.GetAspectClassesAsync( projectKey, testContext.CancellationToken ) );

        Assert.Empty(
            await aspectDatabase.GetAspectInstancesAsync( projectKey, "project", new SerializableTypeId( "Y:global::Aspect" ), testContext.CancellationToken ) );

        // Each of the three calls reports the exception once.
        Assert.Equal( 3, testContext.ReportedTelemetryExceptions.Count( e => e.Exception.Message == "Simulated pipeline creation failure." ) );
    }

    /// <summary>
    /// Project options that throw when the pipeline factory reads them to create a pipeline.
    /// </summary>
    private sealed class ThrowingOnPipelineCreationProjectOptions( IProjectOptions wrapped ) : ProjectOptionsWrapper( wrapped )
    {
        public override bool IsFrameworkEnabled => throw new InvalidOperationException( "Simulated pipeline creation failure." );
    }

    /// <summary>
    /// Project options that report that the MSBuild properties of the project are not available.
    /// </summary>
    private sealed class MissingBuildPropertiesProjectOptions( IProjectOptions wrapped ) : ProjectOptionsWrapper( wrapped )
    {
        public override bool AreBuildPropertiesAvailable => false;
    }

    /// <summary>
    /// Project options that throw when the compile-time project is built, in the way <see cref="Metalama.Framework.Engine.Utilities.LanguageVersionProvider"/> throws when
    /// the MSBuild properties are missing.
    /// </summary>
    private sealed class ThrowingProjectOptions( IProjectOptions wrapped ) : ProjectOptionsWrapper( wrapped )
    {
        public override string? TemplateLanguageVersion => throw new InvalidOperationException( "Simulated configuration failure." );
    }

    /// <summary>
    /// A project options factory that returns the same options for every project.
    /// </summary>
    private sealed class FixedProjectOptionsFactory( IProjectOptions projectOptions ) : IProjectOptionsFactory
    {
        public IProjectOptions GetProjectOptions( AnalyzerConfigOptions options, TransformerOptions? transformerOptions = null ) => projectOptions;
    }
}