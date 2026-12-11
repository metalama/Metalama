// Copyright (c) 2020-2025 SharpCrafters s.r.o. and contributors.
// SharpCrafters s.r.o. licenses this file to you under either the MIT license or a proprietary license, depending on the repository from which it was obtained.
// Refer to LICENSE.md in the repository root for complete details.

using BuildMetalama;
using Metalama.Framework.GenerateMetaSyntaxRewriter;
using PostSharp.Engineering.BuildTools;
using PostSharp.Engineering.BuildTools.BillOfMaterials;
using PostSharp.Engineering.BuildTools.Build;
using PostSharp.Engineering.BuildTools.Build.Model;
using PostSharp.Engineering.BuildTools.Build.Solutions;
using PostSharp.Engineering.BuildTools.ContinuousIntegration.Model;
using PostSharp.Engineering.BuildTools.Docker;
using PostSharp.Engineering.BuildTools.Utilities;
using System;
using System.IO;
using MetalamaDependencies = PostSharp.Engineering.BuildTools.Dependencies.Definitions.MetalamaDependencies.V2027_0;

// The .NET 11 SDK, which global.json names as the main SDK of the product and which the build container installs.
// No supported Visual Studio installs it, so the desktop MSBuild of the container still builds with the SDK that
// Visual Studio ships, which is the .NET 10 one below.
var dotNet11SdkVersion = MetalamaDependencies.Family.PreferredVersions.DotNetSdk.V_11_0;

// The .NET 10 SDK, which stays installed beside the .NET 11 one. Every project of this repository targets net10.0,
// and the .NET 11 SDK carries no .NET 10 runtime, so the tests and this project would have no runtime to execute
// on. The product family is the source of truth for this version, because it depends on the Visual Studio baseline
// that the family pins, and the family definition records why this one differs from the default.
var dotNet10SdkVersion = MetalamaDependencies.Family.PreferredVersions.DotNetSdk.V_10_0;

var product = new Product( MetalamaDependencies.Metalama )
{
    BuildTimeout = TimeSpan.FromMinutes( 60 ),
    OverriddenBuildAgentRequirements = new ContainerRequirements( ContainerHostKind.Windows )
    {
        Components =
        [
            // Must match global.json. This is the SDK that compiles the product, and the one whose version the
            // compile-time compilation reads to cap the C# language version.
            new DotNetComponent( dotNet11SdkVersion, DotNetComponentKind.Sdk ),

            // Required to execute the net10.0 assemblies of the tests and of this project, and installed anyway by
            // the Microsoft.NetCore.Component.SDK component below. Two SDKs under one installation is the
            // configuration that made a restore fail with MSB4062 through a stale MSBuildExtensionsPath. The
            // mitigation is in PostSharp.Engineering 2023.2.421 and later, which Directory.Packages.props pins.
            new DotNetComponent( dotNet10SdkVersion, DotNetComponentKind.Sdk ),

            // Required by some tests.
            new VisualStudioBuildToolsComponent(
                VisualStudioBuildToolsComponentVersion.v18_11,
                [
                    // Required to test MSBuild. Microsoft.NetCore.Component.SDK cannot be omitted: without it
                    // the MSBuild.exe of the Build Tools has no C:\BuildTools\MSBuild\Sdks directory and fails
                    // to resolve Microsoft.NET.Sdk with MSB4276. It installs the .NET SDK that the product family
                    // names, which is why the family names the version that Visual Studio ships.
                    "Microsoft.Component.MSBuild",
                    "Microsoft.NetCore.Component.SDK"

                    // The .NET Framework targeting packs and developer packs are deliberately absent, which keeps
                    // their payload out of the Visual Studio layer, the base of the image chain. The .NET SDK obtains
                    // the reference assemblies of a .NET Framework target framework from the
                    // Microsoft.NETFramework.ReferenceAssemblies packages, which is why net462 and net481 build
                    // although no component installs their packs. No project and no build script uses a tool of the
                    // developer packs, such as sn.exe or al.exe. The desktop MSBuild builds do not necessarily follow
                    // the .NET SDK: a project that is not an SDK-style project, such as the .NET Framework projects of
                    // the Issue31024 and Issue32772 standalone tests, must reference the
                    // Microsoft.NETFramework.ReferenceAssemblies package itself, or the desktop MSBuild reports MSB3644.
                ] ),

            // Required to download test license keys.
            new AzureCliComponent()
        ]
    },
    DotNetSdkVersion = new DotNetSdkVersion( dotNet11SdkVersion ),
    GenerateNuGetConfig = true,
    MSBuildVersion = new Version( 18, 11 ),
    Solutions =
    [
        new DotNetSolution( "Metalama.Framework/Metalama.Framework.sln" )
        {
            SolutionFilterPathForInspectCode = "Metalama.Framework/Metalama.Framework.LatestRoslyn.slnf",
            SupportsTestCoverage = true,
            CanFormatCode = true,

            // The tests of the whole solution are run, so that the test projects built against the older supported
            // Roslyn versions are tested as well. See issue #1811.
            TestMethod = BuildMethod.Test,
            FormatExclusions =
            [
                // Test payloads should not be formatted because it would break the test output comparison.
                // In some cases, formatting or redundant keywords may be intentional.
                "src\\tests\\Metalama.Framework.Tests.AspectTests\\Tests\\**\\*",
                "src\\tests\\Metalama.Framework.Tests.LinkerTests\\Tests\\**\\*",
                "src\\tests\\Metalama.Framework.Tests.TemplateTests\\Tests\\**\\*",
                "src\\tests\\Metalama.Extensions.*.AspectTests\\**\\*",
                "**\\*.g.cs",

                // XML formatting seems to be conflicting.
                "**\\*.props", "**\\*.targets", "**\\*.csproj", "**\\*.md", "**\\*.xml", "**\\*.config"
            ]
        },
        // The platform tests are Microsoft.Testing.Platform applications, which the VSTest mode of 'dotnet test' refuses. The
        // build packs them into test archives: 'Build.ps1 test' runs those of Windows on the build host with eng/RunTests.ps1,
        // and the TestAgents run those of Linux and macOS.
        new DotNetSolution( "Metalama.Framework/Metalama.Framework.PlatformTests.sln" )
        {
            BuildMethod = BuildMethod.Build, TestRunner = TestRunner.MicrosoftTestingPlatform, ContainsTestApplications = true
        },
        new DotNetSolution( "Metalama.Framework/src/tests/Metalama.Framework.TestApp\\Metalama.Framework.TestApp.sln" )
        {
            IsTestOnly = true, TestMethod = BuildMethod.Build
        },

        // Do at least one test with MSBuild because there can be different errors.
        new MsbuildSolution( "Metalama.Framework/src/tests/Metalama.Framework.TestApp\\Metalama.Framework.TestApp.sln" )
        {
            IsTestOnly = true, TestMethod = BuildMethod.Build
        },
        new ManyDotNetSolutions( "Metalama.Framework/src/Tests/Standalone" ) { IsTestOnly = true },

        // Scenarios that only fail at design time. They are exercised by Metalama.DesignTime.HostSimulator, which
        // hosts Metalama the way an IDE does, instead of by 'dotnet build'.
        new ManyDesignTimeSolutions( "Metalama.Framework/src/Tests/DesignTimeStandalone" ) { IsTestOnly = true },
        new DotNetSolution( "Metalama.Extensions/Metalama.Extensions.sln" ) { CanFormatCode = true, FormatExclusions = ["src\\tests\\*AspectTests\\**\\*"] },
        new DotNetSolution( "Metalama.Patterns/Metalama.Patterns.sln" ) { CanFormatCode = true, FormatExclusions = ["src\\tests\\*AspectTests\\**\\*"] },

        // Scenarios that reference the Metalama.Patterns packages, so they run after Metalama.Patterns.sln has produced them.
        new ManyDotNetSolutions( "Metalama.Patterns/src/tests/Standalone" ) { IsTestOnly = true },
        new DotNetSolution( "Metalama.Migration/Metalama.Migration.sln" ) { CanFormatCode = true },
        new DotNetSolution( "Metalama.Introspection/Metalama.Introspection.sln" ) { CanFormatCode = true },

        // Scenarios built with the desktop MSBuild.exe rather than with 'dotnet', because only the desktop MSBuild loads
        // the .NET Framework compilers of Metalama.Compiler (tasks\net472 and tasks\net472-arm64). Last in the list so
        // that the numbers of the other solutions do not change. They also run on Windows ARM64 in the TestWinArm64
        // configuration below. See Metalama.Framework/src/tests/MSBuildStandalone/README.md.
        new ManyMSBuildSolutions( "Metalama.Framework/src/tests/MSBuildStandalone" ) { IsTestOnly = true }
    ],
    PublicArtifacts = Pattern.Create(
        "Metalama.Framework.$(PackageVersion).nupkg",
        "Metalama.Testing.UnitTesting.$(PackageVersion).nupkg",
        "Metalama.Testing.AspectTesting.$(PackageVersion).nupkg",
        "Metalama.Framework.Redist.$(PackageVersion).nupkg",
        "Metalama.Framework.Sdk.$(PackageVersion).nupkg",
        "Metalama.Framework.Implementation.*.$(PackageVersion).nupkg",
        "Metalama.Framework.Introspection.$(PackageVersion).nupkg",
        "Metalama.Framework.Workspaces.$(PackageVersion).nupkg",
        "Metalama.Tool.$(PackageVersion).nupkg",
        "Metalama.Extensions.DependencyInjection.$(PackageVersion).nupkg",
        "Metalama.Extensions.DependencyInjection.ServiceLocator.$(PackageVersion).nupkg",
        "Metalama.Extensions.Multicast.$(PackageVersion).nupkg",
        "Metalama.Extensions.Metrics.$(PackageVersion).nupkg",
        "Metalama.Extensions.HtmlWriter.$(PackageVersion).nupkg",
        "Metalama.Extensions.DiffEngine.$(PackageVersion).nupkg",
        "Metalama.Migration.$(PackageVersion).nupkg",
        "Metalama.LinqPad.$(PackageVersion).nupkg",
        "Metalama.Introspection.Navigation.$(PackageVersion).nupkg",
        "Metalama.Patterns.Caching.$(PackageVersion).nupkg",
        "Metalama.Patterns.Caching.Aspects.$(PackageVersion).nupkg",
        "Metalama.Patterns.Caching.Backend.$(PackageVersion).nupkg",
        "Metalama.Patterns.Caching.TestHelpers.$(PackageVersion).nupkg",
        "Metalama.Patterns.Contracts.$(PackageVersion).nupkg",
        "Metalama.Patterns.Memoization.$(PackageVersion).nupkg",
        "Metalama.Patterns.Immutability.$(PackageVersion).nupkg",
        "Metalama.Patterns.Observability.$(PackageVersion).nupkg",
        "Metalama.Patterns.TestHelpers.$(PackageVersion).nupkg",
        "Metalama.Patterns.Wpf.$(PackageVersion).nupkg",
        "Flashtrace.$(PackageVersion).nupkg",
        "Flashtrace.Formatters.$(PackageVersion).nupkg" ),
    PrivateArtifacts = Pattern.Create(
        // The Roslyn 5.0.0 variants of the testing packages are private, because they exist to test the
        // lower variant of Metalama.Premium and no public consumer references them.
        "Metalama.Testing.UnitTesting.5.0.0.$(PackageVersion).nupkg",
        "Metalama.Testing.AspectTesting.5.0.0.$(PackageVersion).nupkg",
        "Metalama.Framework.Tests.UnitTestHelpers.5.0.0.$(PackageVersion).nupkg",
        "Metalama.Framework.Tests.UnitTestHelpers.$(PackageVersion).nupkg",
        "Metalama.Framework.DesignTime.Contracts.$(PackageVersion).nupkg",
        "Metalama.Framework.DesignTime.Rpc.$(PackageVersion).nupkg" ),
    ExportedProperties =
    {
        { "Directory.Packages.props", ["RoslynApiMaxVersion", "RoslynMaxVersion"] }, { "Metalama.Framework\\Directory.Build.props", ["LangMaxVersion"] }
    },
    Configurations = Product.DefaultConfigurations
        .WithValue(
            BuildConfiguration.Debug,
            c => c with
            {
                // The Debug build writes the test archives that the TestAgents run.
                RunsTestArchives = true,
                AdditionalArtifactRules =
                [
                    @"+:%system.teamcity.build.tempDir%/Metalama/ExtractExceptions/**/*=>logs",
                    @"+:%system.teamcity.build.tempDir%/Metalama/Extract/**/.completed=>logs",
                    @"+:%system.teamcity.build.tempDir%/Metalama/CrashReports/**/*=>logs",

                    // Do not upload uncompressed crash reports because they are too big.
                    @"-:%system.teamcity.build.tempDir%/Metalama/CrashReports/**/*.dmp=>logs"
                ]
            } ),
    SupportedProperties = { { "PrepareStubs", "The prepare command generates stub files, instead of actual implementations." } },

    // Bill of Materials
    ProjectUsages =
    [
        new ProjectUsageInfo(
            @"Metalama\.Framework\.(Engine|DesignTime|CompilerExtensions|EditorExtensions|Implementation).*",
            DependentPackageUsageKind.Development,
            ["Metalama.Framework"] ),
        new ProjectUsageInfo(
            @"Metalama\.Framework\.(Workspaces|Introspection|Sdk)",
            DependentPackageUsageKind.Development ),
        new ProjectUsageInfo(
            @"Metalama\.Framework\.Package",
            DependentPackageUsageKind.Development,
            ["Metalama.Framework"] ),
        new ProjectUsageInfo( @"Metalama\.Testing\..*", DependentPackageUsageKind.Development ),
        new ProjectUsageInfo( @"Metalama\.LinqPad", DependentPackageUsageKind.Development ),
        new ProjectUsageInfo(
            @"Metalama\.(SourceTransformer|Framework\.CompileTimeContracts|SystemTypes)",
            DependentPackageUsageKind.Private ),

        // This is the Metalama CLI tool.
        new ProjectUsageInfo( @"^metalama$", DependentPackageUsageKind.Development, ["Metalama CLI"] ),

        // We consider test helpers as private dependencies for Metalama.Premium because using them in other scenarios is not officially supported.
        new ProjectUsageInfo( @".*TestHelpers.*", DependentPackageUsageKind.Private )
    ],
    ConsumableDepsFiles = Pattern.Empty.Remove( "**/Microsoft.CodeAnalysis.Workspaces.MSBuild.BuildHost.deps.json" ),
    DependentPackageExclusions =
    [
        new DependentPackageExclusion( "Metalama.Framework", "Current repository." ),
        new DependentPackageExclusion( "Metalama.Extensions", "Current repository." ),
        new DependentPackageExclusion( "SharpCrafters.Backstage", "See notices in <https://github.com/postsharp-ops/SharpCrafters.Backstage>." ),
        new DependentPackageExclusion( "Metalama.Backstage", "See notices in <https://github.com/postsharp-ops/SharpCrafters.Backstage>." ),
        new DependentPackageExclusion( "SharpCrafters.Common", "See notices in <https://github.com/postsharp-ops/SharpCrafters.Backstage>." ),
        new DependentPackageExclusion( "Metalama.Compiler", "See notices in <https://github.com/metalama/Metalama.Compiler>." ),

        new DependentPackageExclusion( "Flashtrace", "Current repository." )
    ],
    AddWslSupport = true,

    // The Linux image of the platform tests. The product builds on Windows only, so this image runs the test archives and
    // builds nothing: it needs PowerShell, which RunTests.ps1 requires, and the runtime of the tests, which the .NET 10 SDK
    // includes.
    AdditionalDockerfiles =
    [
        new AdditionalDockerfile( "linux-x64", [] )
        {
            Requirements = new ContainerRequirements( ContainerHostKind.Linux )
            {
                OperatingSystem = ContainerOperatingSystem.Linux,
                Components =
                [
                    new PowershellComponent( ContainerArchitecture.X64 ),
                    new DotNetComponent( dotNet10SdkVersion, DotNetComponentKind.Sdk )
                ]
            }
        }
    ],

    // The agents that run the test archives of the platform tests (Metalama.Framework.PlatformTests). Linux runs them in a
    // container, and macOS on the agent, because no container engine provides a macOS container.
    TestAgents =
    [
        new TestAgent( "linux-x64", "PlatformTestLinuxX64", "Platform Tests Linux x64", CreateLinuxContainerHostRequirements() )
        {
            Dockerfile = "eng/docker/linux-x64-build.Dockerfile", ProjectFolder = "Platform Tests"
        },
        new TestAgent(
            "osx-arm64",
            "PlatformTestMacOsArm64",
            "Platform Tests macOS ARM64",
            new BuildAgentRequirements(
                new BuildAgentRequirement( "teamcity.agent.jvm.os.name", "Mac OS X" ),
                new BuildAgentRequirement( "teamcity.agent.jvm.os.arch", "aarch64" ) ) ) { ProjectFolder = "Platform Tests" }
    ],
    AdditionalCiBuildConfigurations =
    [
        .. DockerTestsAdditionalCiBuildConfiguration.WithCompositeConfiguration(
            CreateDockerTestConfiguration( DockerTestPlatform.WindowsX64, "Windows x64" ),
            CreateDockerTestConfiguration( DockerTestPlatform.LinuxX64, "Linux x64" ) ),
        CreateWindowsArm64TestConfiguration()
    ]
};

product.PrepareCompleted += OnPrepareCompleted;

return new EngineeringApp( product ).Run( args );

static void OnPrepareCompleted( PrepareCompletedEventArgs args )
{
    if ( !TestLicenseKeyDownloader.Download( args.Context, args.Settings ) )
    {
        if ( args.Context.IsContinuousIntegrationBuild )
        {
            args.IsFailed = true;

            return;
        }
        else
        {
            args.Context.Console.WriteWarning( "Ignoring errors while downloading test license keys." );
        }
    }

    args.Context.Console.WriteHeading( "Generating code" );

    args.Context.Console.WriteHeading( "Generating code" );

    var srcDirectory = Path.Combine( args.Context.RepoDirectory, "Metalama.Framework" );

    GenerateMetaSyntaxRewriter.Generate( srcDirectory );
}

// Creates the requirements of the Linux agents that run the test archives in a container.
//
// The requirements that PostSharp.Engineering derives for a Linux container host ask for an env.BuildAgentType that
// the Linux agents do not publish, so no agent would be compatible. The operating system and the architecture are what the
// agents publish.
static ContainerHostRequirements CreateLinuxContainerHostRequirements()
    => new ContainerHostRequirements( ContainerHostKind.Linux ) with
    {
        Items =
        [
            new BuildAgentRequirement( "teamcity.agent.jvm.os.name", "Linux" ),
            new BuildAgentRequirement( "teamcity.agent.jvm.os.arch", "amd64" )
        ]
    };

/// <summary>
/// Creates the configuration that runs the MSBuild standalone scenarios on Windows ARM64, against the packages of the
/// Debug build. Only there does the desktop MSBuild load tasks\net472-arm64 of Metalama.Compiler
/// (metalama/Metalama.Compiler#196). The script, not the engineering tool, chooses the MSBuild: see eng/TestWinArm64.ps1.
/// </summary>
/// <remarks>
/// <para>
/// Plain <see cref="BuildAgentRequirements"/> rather than <see cref="ContainerHostRequirements"/>, which is what makes the
/// step run on the host: no container engine runs a native ARM64 Windows container, so the agent has none. The
/// requirements are those of the Windows ARM64 configurations of PostSharp and Metalama.Compiler, which run on the same
/// agent, bldwin11arm64-g1-01. It reports <c>container.engine.osType=windows</c> although it has no engine, and the
/// full description of its processor in <c>env.PROCESSOR_IDENTIFIER</c>, hence the <c>.*</c> around <c>ARMv8</c>.
/// The agent belongs to the 'Azure' pool, so the TeamCity project must be assigned to that pool.
/// </para>
/// <para>
/// Started by hand rather than by a trigger, as the other configurations of the Platform Tests sub-project: the agent
/// is a cloud VM that TeamCity starts on demand, and it is the only one of its kind.
/// </para>
/// </remarks>
static PowershellAdditionalCiBuildConfiguration CreateWindowsArm64TestConfiguration()
    => new( "TestWinArm64", "MSBuild Standalone Tests Windows ARM64", "eng\\TestWinArm64.ps1", "-Configuration Debug" )
    {
        BuildSnapshotDependency = BuildConfiguration.Debug,
        BuildAgentRequirements = new BuildAgentRequirements(
            new BuildAgentRequirement( "container.engine.osType", "windows" ),
            new BuildAgentRequirement( "env.PROCESSOR_IDENTIFIER", ".*ARMv8.*", RequirementComparisonType.Matches ),
            new BuildAgentRequirement( "teamcity.agent.hardware.memorySizeMb", "8192", RequirementComparisonType.MoreThan ) ),
        TimeoutInMinutes = 60,
        ProjectFolder = "Platform Tests",
        ArtifactRules = ["+:artifacts/logs/**/*=>logs", "+:artifacts/testResults/**/*=>artifacts/testResults"]
    };

/// <summary>
/// Creates the configuration that runs the Docker-based tests of one platform.
/// </summary>
/// <remarks>
/// The agent requirements are derived from the platform rather than stated here, and are deliberately not a
/// <see cref="ContainerHostRequirements"/>. That is what the previous configurations used, and it makes the
/// generator wrap the step in a container of the product image, so a test needing a container of its own would
/// have to nest one engine inside another. The launcher runs on the agent instead.
/// </remarks>
static DockerTestsAdditionalCiBuildConfiguration CreateDockerTestConfiguration( DockerTestPlatform platform, string title )
    => new(
        $"DockerTests{platform}",
        $"Docker Tests ({title})",
        platform,
        "Metalama.Framework/src/tests/docker" )
    {
        BuildSnapshotDependency = BuildConfiguration.Debug
    };
