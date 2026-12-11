// Copyright (c) 2020-2025 SharpCrafters s.r.o. and contributors.
// SharpCrafters s.r.o. licenses this file to you under either the MIT license or a proprietary license, depending on the repository from which it was obtained.
// Refer to LICENSE.md in the repository root for complete details.

using Metalama.Framework.DesignTime.Contracts.Classification;
using Metalama.Framework.Engine.Diagnostics;
using Metalama.Framework.Engine.Formatting;
using Metalama.Framework.Engine.Options;
using Metalama.Framework.Engine.Pipeline;
using Metalama.Framework.Engine.Services;
using Metalama.Framework.Engine.Utilities.Caching;
using Metalama.Framework.Engine.Utilities.Diagnostics;
using Metalama.Framework.Project;
using Metalama.Framework.Services;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Metalama.Framework.DesignTime.VisualStudio.Classification;

internal sealed class DesignTimeClassificationService : IClassificationService, IDisposable
{
    private readonly ServiceProvider<IGlobalService> _serviceProvider;
    private readonly IMetalamaProjectClassifier _projectClassifier;
    private readonly WeakCache<IProjectOptions, ClassificationService> _projectClassificationServices = new();

    private readonly MSBuildProjectOptionsFactory _msBuildProjectOptionsFactory;

    public DesignTimeClassificationService( ServiceProvider<IGlobalService> serviceProvider )
    {
        this._serviceProvider = serviceProvider;
        this._projectClassifier = serviceProvider.GetRequiredService<IMetalamaProjectClassifier>();
        this._msBuildProjectOptionsFactory = new MSBuildProjectOptionsFactory( [MSBuildPropertyNames.MetalamaCompileTimePackages] );
    }

    public bool ContainsCompileTimeCode( SyntaxNode syntaxRoot ) => ClassificationService.ContainsCompileTimeCode( syntaxRoot );

    public IDesignTimeClassifiedTextCollection GetClassifiedTextSpans(
        SemanticModel semanticModel,
        AnalyzerConfigOptionsProvider analyzerConfigOptionsProvider,
        CancellationToken cancellationToken )
    {
        if ( semanticModel.Compilation.ExternalReferences.IsDefaultOrEmpty
             || !this._projectClassifier.TryGetMetalamaVersion( semanticModel.Compilation, out _ ) )
        {
            // Do not return anything if the compilation is not initialized or is not a Metalama project.
            return EmptyDesignTimeClassifiedTextCollection.Instance;
        }

        var projectOptions = this._msBuildProjectOptionsFactory.GetProjectOptions( analyzerConfigOptionsProvider );

        var classificationService = this._projectClassificationServices.GetOrAdd( projectOptions, this.CreateClassificationService );

        try
        {
            return new DesignTimeClassifiedTextSpansCollection( classificationService.GetClassifiedTextSpans( semanticModel, cancellationToken ) );
        }
        catch ( Exception e ) when ( DiagnosticException.TryFind( e ) is { } diagnosticException )
        {
            // The Visual Studio extension calls this method directly, so DesignTimeExceptionHandler does not see the exception.
            // A DiagnosticException is attributable to the user or to the build environment, for instance a .NET SDK that does
            // not support the compile-time target frameworks. It must not reach the exception handler of the extension, which
            // reports it as a crash. See #2450.
            Logger.DesignTime.Warning?.Log(
                $"Cannot classify the compile-time code of '{projectOptions.ProjectPath}': {diagnosticException.GetSingleLineMessage()}" );

            return EmptyDesignTimeClassifiedTextCollection.Instance;
        }
    }

    private ClassificationService CreateClassificationService( IProjectOptions options )
    {
        return new ClassificationService( this._serviceProvider.WithProjectScopedServices( options, Array.Empty<PortableExecutableReference>() ) );
    }

    public void Dispose() => this._projectClassificationServices.Dispose();
}