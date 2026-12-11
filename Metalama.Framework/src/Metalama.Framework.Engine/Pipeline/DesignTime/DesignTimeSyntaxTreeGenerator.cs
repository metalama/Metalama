// Copyright (c) 2020-2025 SharpCrafters s.r.o. and contributors.
// SharpCrafters s.r.o. licenses this file to you under either the MIT license or a proprietary license, depending on the repository from which it was obtained.
// Refer to LICENSE.md in the repository root for complete details.

using Metalama.Framework.Engine.Utilities;
using Metalama.Framework.Code;
using Metalama.Framework.Code.Comparers;
using Metalama.Framework.Engine.AdviceImpl.Introduction;
using Metalama.Framework.Engine.CodeModel;
using Metalama.Framework.Engine.CodeModel.Abstractions;
using Metalama.Framework.Engine.CodeModel.Helpers;
using Metalama.Framework.Engine.CodeModel.Introductions.BuilderData;
using Metalama.Framework.Engine.CodeModel.Introductions.Introduced;
using Metalama.Framework.Engine.CodeModel.References;
using Metalama.Framework.Engine.Diagnostics;
using Metalama.Framework.Engine.Linking;
using Metalama.Framework.Engine.Services;
using Metalama.Framework.Engine.SyntaxGeneration;
using Metalama.Framework.Engine.Transformations;
using Metalama.Framework.Engine.CodeModel.Comparers;
using Metalama.Framework.Engine.Utilities.Roslyn;
using Metalama.Framework.Engine.Utilities.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using static Microsoft.CodeAnalysis.CSharp.SyntaxFactory;
using RefKind = Metalama.Framework.Code.RefKind;
using TypeKind = Metalama.Framework.Code.TypeKind;
using VarianceKind = Metalama.Framework.Code.VarianceKind;

namespace Metalama.Framework.Engine.Pipeline.DesignTime
{
    internal static class DesignTimeSyntaxTreeGenerator
    {
        /// <summary>
        /// The build-only warnings that the compiler can report on a field declaration of a generated stub.
        /// </summary>
        /// <remarks>
        /// CS0169: the field is never used. CS0414: the field is assigned but its value is never used. CS0649: the field is
        /// never assigned.
        /// </remarks>
        private static readonly SeparatedSyntaxList<ExpressionSyntax> _fieldBuildOnlyWarnings =
            SeparatedList<ExpressionSyntax>( [IdentifierName( "CS0169" ), IdentifierName( "CS0414" ), IdentifierName( "CS0649" )] );

        /// <summary>
        /// The build-only warnings that the compiler can report on a field-like event declaration of a generated stub.
        /// </summary>
        /// <remarks>
        /// CS0067: the event is never used.
        /// </remarks>
        private static readonly SeparatedSyntaxList<ExpressionSyntax> _eventFieldBuildOnlyWarnings =
            SeparatedList<ExpressionSyntax>( [IdentifierName( "CS0067" )] );

        /// <summary>
        /// Generates one syntax tree for each type that is the target of a transformation that is observable at design time.
        /// The generated trees declare the introduced members, but their bodies are stubs.
        /// </summary>
        /// <param name="suppressBuildOnlyWarnings">
        /// Whether to surround each generated field and field-like event declaration with <c>#pragma warning</c> directives that
        /// suppress the warnings that the compiler reports only when it compiles the whole compilation.
        /// </param>
        /// <remarks>
        /// <para>
        /// The compiler reports CS0067, CS0169, CS0414 and CS0649 only when it compiles all method bodies of the compilation.
        /// The IDE analyzes one document at a time, so it never reports these warnings on the generated trees. When the
        /// generated trees are added to a compilation that is built, as in the WPF <c>MarkupCompilePass1</c> temporary
        /// assembly, the compiler reports these warnings because the stubs do not use the introduced fields and events.
        /// The final compilation does not contain the stubs, so the suppression does not hide any warning on the code
        /// that is actually executed.
        /// </para>
        /// <para>
        /// See https://github.com/metalama/Metalama/issues/2446.
        /// </para>
        /// </remarks>
        public static async Task<IReadOnlyCollection<IntroducedSyntaxTree>> GenerateDesignTimeSyntaxTreesAsync(
            ProjectServiceProvider serviceProvider,
            PartialCompilation partialCompilation,
            CompilationModel initialCompilationModel,
            CompilationModel finalCompilationModel,
            IEnumerable<ITransformation> transformations,
            UserDiagnosticSink diagnostics,
            TestableCancellationToken cancellationToken,
            bool suppressBuildOnlyWarnings = false )
        {
            var additionalSyntaxTreeDictionary = new ConcurrentDictionary<string, IntroducedSyntaxTree>();

            // Reuse the compilation's parse options so generated trees share LangVersion / preprocessor symbols with the
            // existing sources; otherwise Roslyn rejects them with "Inconsistent language versions".
            var parseOptions = partialCompilation.InitialCompilation.SyntaxTrees.FirstOrDefault()?.Options as CSharpParseOptions
                               ?? CSharpParseOptions.Default;

            var lexicalScopeFactory = new LexicalScopeFactory( finalCompilationModel );

            // Get all transformations that are observable at design time and group them by future target file. A
            // transformation whose declaration the compiler synthesizes is registered in the code model and emits no
            // syntax, so it is skipped here, exactly as LinkerInjectionStep skips it at build time. Section 4.2 of
            // Metalama.Framework/docs/introducing-types.md states the rule.
            var transformationsByBucket =
                transformations
                    .Where(
                        t => t.Observability == TransformationObservability.Always
                             && t is not IIntroduceDeclarationTransformation { IsCompilerSynthesized: true } )
                    .GroupBy(
                        t =>
                            t.TargetDeclaration switch
                            {
                                IFullRef<INamespace> @namespace => @namespace,
                                IFullRef<INamedType> namedType => namedType,
                                IFullRef<IMember> member => member.DeclaringType.AssertNotNull(),
                                _ => throw new AssertionFailedException( $"Unsupported: {t.TargetDeclaration}" )
                            },
                        RefEqualityComparer<INamespaceOrNamedType>.Default )
                    .ToDictionary( g => g.Key!, g => g.AsEnumerable(), RefEqualityComparer<INamespaceOrNamedType>.Default );

            // An introduced type that another transformation targets has a bucket of its own, and that bucket is
            // processed together with the transformation that introduces the type, so that one generated file carries
            // the declaration of the type and the members that were introduced into it. Leaving the two in separate
            // buckets produces two files, one holding the declaration and one holding a partial part that carries the
            // members, which compiles but splits one type over two generated documents.
            //
            // For a type introduced into a namespace the separation is not merely inconvenient. Such a type has no
            // declaration outside the generated file, so a bucket of its own would produce a partial part with no
            // other part to join, and for a kind that carries a parameter list or a case list that part would not
            // even compile.
            var transformationsOnTopLevelIntroducedTypes =
                new Dictionary<IRef<INamespaceOrNamedType>, IEnumerable<ITransformation>>( RefEqualityComparer<INamespaceOrNamedType>.Default );

            // The introduction transformation of a nested introduced type whose bucket carries members. The bucket of
            // the containing type no longer emits the declaration as one of its members, because the bucket of the
            // introduced type emits it with those members inside.
            var nestedIntroducedTypeInjections =
                new Dictionary<IRef<INamespaceOrNamedType>, IInjectMemberTransformation>( RefEqualityComparer<INamespaceOrNamedType>.Default );

            var transformationsMovedOutOfTheirBucket = new HashSet<ITransformation>();

            // The buckets whose every transformation introduced a nested type that now emits a file of its own. They
            // are still processed, because processing them reports a containing type that is not declared partial,
            // but they emit no file. A bucket that is empty for any other reason still emits one: an empty generated
            // part is what IntroduceParameter_Conflicting asserts, where it shows that the conflicting constructor
            // was not generated.
            var bucketsEmptiedByMoveOut = new HashSet<IRef<INamespaceOrNamedType>>( RefEqualityComparer<INamespaceOrNamedType>.Default );

            foreach ( var bucket in transformationsByBucket.ToReadOnlyList() )
            {
                foreach ( var transformation in bucket.Value )
                {
                    if ( transformation is not IIntroduceDeclarationTransformation { DeclarationBuilderData: NamedTypeBuilderData introducedType } )
                    {
                        continue;
                    }

                    var introducedTypeRef = introducedType.ToFullRef().As<INamespaceOrNamedType>();

                    if ( !transformationsByBucket.TryGetValue( introducedTypeRef, out var typeBucket ) )
                    {
                        // Nothing was introduced into the type, so its declaration is emitted where it is now: as a
                        // member of the generated part of the containing type, or from the namespace bucket.
                        continue;
                    }

                    if ( bucket.Key is IFullRef<INamespace> )
                    {
                        // A top-level introduced type is emitted from the namespace bucket, which is the only place
                        // that holds its declaration, so its own bucket is handed to that code and removed here.
                        transformationsOnTopLevelIntroducedTypes[introducedTypeRef] = typeBucket;
                        transformationsByBucket.Remove( introducedTypeRef );
                    }
                    else
                    {
                        // A nested introduced type keeps its bucket, which now emits the declaration as well as the
                        // members. The introduction transformation of a nested type is an IInjectMemberTransformation,
                        // because the declaration is injected into the containing type, and it is removed from the
                        // bucket of that containing type so that the declaration is not emitted twice.
                        nestedIntroducedTypeInjections[introducedTypeRef] = (IInjectMemberTransformation) transformation;
                        transformationsMovedOutOfTheirBucket.Add( transformation );
                    }
                }
            }

            foreach ( var bucket in transformationsByBucket.ToReadOnlyList() )
            {
                var remaining = bucket.Value.Where( t => !transformationsMovedOutOfTheirBucket.Contains( t ) ).ToReadOnlyList();

                if ( remaining.Count == bucket.Value.Count() )
                {
                    continue;
                }

                // A bucket that becomes empty is kept rather than removed, because processing it is what reports
                // that the containing type is not declared partial.
                transformationsByBucket[bucket.Key] = remaining;

                if ( remaining.Count == 0 )
                {
                    bucketsEmptiedByMoveOut.Add( bucket.Key );
                }
            }

            var taskScheduler = serviceProvider.GetRequiredService<IConcurrentTaskRunner>();

            await taskScheduler.RunConcurrentlyAsync( transformationsByBucket, ProcessTransformationsOnTypeOrNamespace, cancellationToken );

            void ProcessTransformationsOnTypeOrNamespace( KeyValuePair<IRef<INamespaceOrNamedType>, IEnumerable<ITransformation>> transformationGroup )
            {
                try
                {
                    ProcessTransformationsOnTypeOrNamespaceCore( transformationGroup );
                }
                catch ( Exception e ) when ( e is not OperationCanceledException )
                {
                    // Each group is a future generated file (for a namespace group, the files of the introduced types
                    // that have no group of their own), so an unexpected failure here must be contained to that group:
                    // letting it escape aborts the whole design-time pipeline execution and the user sees the generated
                    // source of the entire project disappear instead of losing a single type. See #1767.
                    // Containing the failure must not make it invisible to us, so it is reported through
                    // ICompileTimeExceptionHandler: that service writes the local crash report, reports the exception
                    // to backstage telemetry through the per-project context, and reports the diagnostic that tells the
                    // user which file was lost and why. When the service is not registered, the failure is contained
                    // but not reported.
                    // canIgnoreException: the failure is contained, so it is reported as a warning (LAMA0049) rather
                    // than as an error that would fail the build.
                    serviceProvider.GetService<ICompileTimeExceptionHandler>()
                        ?.ReportException( e, d => diagnostics.Report( d ), canIgnoreException: true, out _ );
                }
            }

            void ProcessTransformationsOnTypeOrNamespaceCore(
                KeyValuePair<IRef<INamespaceOrNamedType>, IEnumerable<ITransformation>> transformationGroup )
            {
                var target = transformationGroup.Key.GetTarget( finalCompilationModel );

                switch ( target.DeclarationKind )
                {
                    case DeclarationKind.NamedType or DeclarationKind.ExtensionBlock when target is INamedType namedType:
                        ProcessTransformationsOnType(
                            namedType,
                            transformationGroup.Value,
                            nestedIntroducedTypeInjections.GetValueOrDefault( transformationGroup.Key ),
                            bucketsEmptiedByMoveOut.Contains( transformationGroup.Key ) );

                        break;

                    case DeclarationKind.Namespace:
                        ProcessTransformationsOnNamespace( transformationGroup.Value );

                        break;

                    default:
                        throw new AssertionFailedException( $"Unsupported: {transformationGroup.Key}" );
                }
            }

            void ProcessTransformationsOnNamespace( IEnumerable<ITransformation> namespaceTransformations )
            {
                cancellationToken.ThrowIfCancellationRequested();

                var orderedTransformations = namespaceTransformations.OrderBy( x => x, TransformationLinkerOrderComparer.Instance );

                foreach ( var transformation in orderedTransformations )
                {
                    if ( transformation is IIntroduceDeclarationTransformation
                         {
                             DeclarationBuilderData: NamedTypeBuilderData namedTypeBuilder
                         } introduceDeclarationTransformation )
                    {
                        // The declaration of the type comes from its introduction transformation, and its members come
                        // from the bucket of the type itself, which is empty when no other transformation targets it.
                        var introducedTypeRef = namedTypeBuilder.ToFullRef().As<INamespaceOrNamedType>();

                        ProcessTransformationsOnType(
                            namedTypeBuilder.ToRef().GetTarget( finalCompilationModel ),
                            transformationsOnTopLevelIntroducedTypes.TryGetValue( introducedTypeRef, out var typeTransformations )
                                ? typeTransformations
                                : Array.Empty<ITransformation>(),
                            introduceDeclarationTransformation as IInjectMemberTransformation );
                    }
                }
            }

            void ProcessTransformationsOnType(
                INamedType declaringTypeOrExtensionBlock,
                IEnumerable<ITransformation> typeTransformations,
                IInjectMemberTransformation? typeInjection = null,
                bool emptiedByMoveOut = false )
            {
                cancellationToken.ThrowIfCancellationRequested();

                var extensionBlock = declaringTypeOrExtensionBlock as IExtensionBlock;
                var declaringType = extensionBlock?.DeclaringType ?? declaringTypeOrExtensionBlock;

                if ( declaringType is { IsPartial: false, Origin.Kind: not DeclarationOriginKind.Aspect } )
                {
                    // If the type is not marked as partial, we can emit a diagnostic and a code fix, but not a partial class itself.
                    diagnostics.Report(
                        GeneralDiagnosticDescriptors.TypeNotPartial.CreateRoslynDiagnostic( declaringType.GetDiagnosticLocation(), declaringType ) );

                    return;
                }

                if ( IsInNonPartialSourceType( declaringType ) )
                {
                    // If the declaring type is not located in a partial source type, we need to skip it. The warning is needed because it was done for the parent type.
                    return;
                }

                var orderedTransformations = typeTransformations.OrderBy( x => x, TransformationLinkerOrderComparer.Instance );

                // Process members.
                BaseListSyntax? baseList = null;

                var members = List<MemberDeclarationSyntax>();
                var syntaxGenerationContext = finalCompilationModel.CompilationContext.GetSyntaxGenerationContext( SyntaxGenerationOptions.Formatted, true );

                // This pipeline runs no linker, so it passes no injection name provider and no aspect reference syntax
                // provider. These providers produce names and references that only the linker resolves.
                var introductionContext = new MemberInjectionContext(
                    serviceProvider,
                    diagnostics,
                    null,
                    lexicalScopeFactory,
                    null,
                    syntaxGenerationContext,
                    finalCompilationModel );

                foreach ( var transformation in orderedTransformations )
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    switch ( transformation )
                    {
                        case IInjectMemberTransformation injectMemberTransformation:
                            var injectedMembers = injectMemberTransformation.GetInjectedMembers( introductionContext )
                                .Select( m => m.Syntax );

                            if ( injectMemberTransformation is IIntroduceDeclarationTransformation { DeclarationBuilderData: NamedTypeBuilderData } )
                            {
                                // The introduced type reaches this point only when nothing was introduced into it,
                                // because the pass that reads the buckets hands the transformation of a type that has
                                // a bucket of its own to that bucket. The declaration is emitted here as a member of
                                // the containing type, and it is declared partial so that another generated file can
                                // carry a part of it.
                                injectedMembers = AddPartialModifierToTypes( injectedMembers );
                            }

                            members = members.AddRange( injectedMembers );

                            break;

                        case IInjectInterfaceTransformation injectInterfaceTransformation:
                            baseList ??= BaseList();
                            baseList = baseList.AddTypes( injectInterfaceTransformation.GetSyntax( syntaxGenerationContext ) );

                            break;

                        case IntroduceParameterTransformation:
                            // Parameter introductions are processed by CreateInjectedConstructors but they still need to be observable.
                            break;

                        default:
                            throw new AssertionFailedException( $"Don't know how to process {transformation.GetType().Name} at design time." );
                    }
                }

                members = members.AddRange(
                    CreateInjectedConstructors( initialCompilationModel, finalCompilationModel, syntaxGenerationContext, declaringType ) );

                if ( emptiedByMoveOut && members.Count == 0 && baseList == null )
                {
                    // Every transformation of the bucket introduced a nested type that emits a file of its own, so a
                    // partial part emitted here would carry nothing. The checks above still ran, so a containing type
                    // that is not declared partial was reported.
                    return;
                }

                // Compute the indent level of the innermost type's members, so injected members can be
                // indented and brace placement can match the surrounding nesting depth without a
                // NormalizeWhitespace pass.
                var typeDepth = 0;

                for ( var t = declaringType.DeclaringType; t != null; t = t.DeclaringType )
                {
                    typeDepth++;
                }

                if ( !declaringType.ContainingNamespace.IsGlobalNamespace )
                {
                    typeDepth++;
                }

                var hasExtensionBlock = extensionBlock != null;

                // When an extension block wraps the members, they are children of the extension block,
                // which is itself a member of declaringType. Members therefore need an extra indent level.
                var memberIndentLevel = typeDepth + ( hasExtensionBlock ? 2 : 1 );

                // Each member's leading trivia receives a newline + indent so the member sits on its own
                // line at the right column. For methods/constructors/etc. that also have a body, the
                // body braces are aligned to the same column. Both operations happen in a single pass
                // here because the indent depth (computed from the type's nesting) is only known at
                // this scope - the IInjectMemberTransformation implementations have no way to emit
                // indent-aware trivia themselves.
                var indentedMembers = new MemberDeclarationSyntax[members.Count];

                for ( var i = 0; i < members.Count; i++ )
                {
                    indentedMembers[i] = IndentMember( members[i], syntaxGenerationContext, memberIndentLevel );

                    if ( suppressBuildOnlyWarnings )
                    {
                        indentedMembers[i] = SuppressBuildOnlyWarnings( indentedMembers[i], syntaxGenerationContext );
                    }
                }

                members = List( indentedMembers );

                // Create the extension block. The block's own indent level matches the depth at which
                // it appears (i.e., as a member of declaringType): typeDepth + 1.
                if ( extensionBlock != null )
                {
                    var extensionBlockDepth = typeDepth + 1;

                    var extensionBlockSyntax = CreateExtensionBlock( extensionBlock, members, syntaxGenerationContext, extensionBlockDepth );

                    // Indent the extension block declaration so it lines up with declaringType's body.
                    extensionBlockSyntax = (ExtensionBlockDeclarationSyntax) AddLeadingNewLineAndIndent(
                        extensionBlockSyntax,
                        syntaxGenerationContext,
                        extensionBlockDepth );

                    members = List<MemberDeclarationSyntax>( [extensionBlockSyntax] );
                }

                // Create a type. The wrapper tokens (keywords, braces) are constructed with explicit elastic
                // trivia so the resulting tree's ToFullString is parseable C# without a per-type
                // NormalizeWhitespace pass.
                //
                // A type whose declaration this file carries is emitted from its own introduction transformation
                // rather than re-created here, because the transformation is the only place that knows the modifiers,
                // the base list, the positional parameter list of a record, the case list of a union and the members
                // of an enum. Every other type already has a declaration, in source or in another generated file, so
                // this file carries a partial part of it instead.
                var topDeclaration =
                    typeInjection != null
                        ? CreateIntroducedTypeDeclaration(
                            declaringType,
                            typeInjection,
                            introductionContext,
                            baseList,
                            members,
                            syntaxGenerationContext,
                            typeDepth )
                        : CanBeDeclaredPartial( declaringType )
                            ? CreatePartialType( declaringType, baseList, members, syntaxGenerationContext, typeDepth )
                            : throw new AssertionFailedException(
                                $"The type '{declaringType}' is of a kind that cannot be partial, so its declaration must come from its introduction transformation, and none was given." );

                // Add the type to its nesting type.
                var currentDepth = typeDepth;

                for ( var containingType = declaringType.DeclaringType; containingType != null; containingType = containingType.DeclaringType )
                {
                    // The current top declaration becomes a member of containingType, so it sits at
                    // the indent level matching the containing type's body.
                    topDeclaration = AddLeadingNewLineAndIndent( topDeclaration, syntaxGenerationContext, currentDepth );
                    currentDepth--;

                    topDeclaration = CreatePartialType(
                        containingType,
                        null,
                        SingletonList( topDeclaration ),
                        syntaxGenerationContext,
                        currentDepth );
                }

                // Add the class to a namespace.
                if ( !declaringType.ContainingNamespace.IsGlobalNamespace )
                {
                    // Indent the type as a member of the namespace (depth 1 below the namespace keyword).
                    topDeclaration = AddLeadingNewLineAndIndent( topDeclaration, syntaxGenerationContext, 1 );

                    topDeclaration = NamespaceDeclaration(
                        SyntaxFactoryEx.TokenWithTrailingSpace( SyntaxKind.NamespaceKeyword ),
                        ParseName( declaringType.ContainingNamespace.FullName ),
                        Token( syntaxGenerationContext.OptionalElasticEndOfLineTriviaList, SyntaxKind.OpenBraceToken, default ),
                        externs: default,
                        usings: default,
                        SingletonList( topDeclaration ),
                        Token( syntaxGenerationContext.OptionalElasticEndOfLineTriviaList, SyntaxKind.CloseBraceToken, syntaxGenerationContext.OptionalElasticEndOfLineTriviaList ),
                        semicolonToken: default );
                }

                // Choose the best syntax tree
                var originalSyntaxTree = ((IDeclarationImpl) declaringType).DeclaringSyntaxReferences.Select( r => r.SyntaxTree )
                    .OrderBy( s => s.FilePath.Length )
                    .FirstOrDefault();

                var compilationUnit = CompilationUnit()
                    .WithMembers( SingletonList( AddHeader( topDeclaration, partialCompilation.InitialCompilation.Options.NullableContextOptions ) ) );

                // Find a unique syntax tree name.
                var safeTypeName = GetUniqueFilenameForType( declaringTypeOrExtensionBlock );
                var syntaxTreeName = safeTypeName + ".cs";

                // No NormalizeWhitespace pass: the wrappers above and the IInjectMemberTransformation outputs
                // already carry the elastic trivia they need to render as parseable C#. Avoiding the per-type
                // pass is the whole point of this generator's perf improvement (issue #1601).
                var generatedSyntaxTree = CSharpSyntaxTree.Create(
                    compilationUnit,
                    parseOptions,
                    syntaxTreeName,
                    Encoding.UTF8 );

                if ( !additionalSyntaxTreeDictionary.TryAdd(
                        syntaxTreeName,
                        new IntroducedSyntaxTree( syntaxTreeName, originalSyntaxTree, generatedSyntaxTree ) ) )
                {
                    // It is essential that GetUniqueFilenameForType deterministically generates unique file names because
                    // we cannot add de-duplicating suffixes here because concurrency creates non-determinism.
                    throw new AssertionFailedException( $"The generated file name '{syntaxTreeName}' is not unique." );
                }
            }

            return additionalSyntaxTreeDictionary.Values.AsReadOnly();
        }

        private static string GetUniqueFilenameForType( INamedType type )
        {
            var sb = new StringBuilder();

            RenderName( sb, type );

            return sb.ToString();

            static void RenderName( StringBuilder sb, INamedType current )
            {
                if ( current.DeclaringType != null )
                {
                    RenderName( sb, current.DeclaringType );
                    sb.Append( "-" );
                }
                else if ( current.ContainingNamespace.FullName != "" )
                {
                    sb.Append( current.ContainingNamespace.FullName );
                    sb.Append( "." );
                }

                if ( current.TypeKind == TypeKind.Extension )
                {
                    var primarySyntax = current.GetPrimaryDeclarationSyntax();

                    if ( primarySyntax != null )
                    {
                        // Source-defined extension block: use location-based hash
                        var location = primarySyntax.GetLocation();
                        using var hashHandle = HashUtilities.AllocateHasher();
                        var hash = hashHandle.Value;
                        hash.Append( location.SourceTree.AssertNotNull().FilePath );
                        hash.Append( location.SourceSpan.Start );
                        sb.AppendFormat( CultureInfo.InvariantCulture, "{0:x}", (int) hash.GetCurrentHashAsUInt64() );
                    }
                    else
                    {
                        // Introduced extension block: use the Name for deterministic naming.
                        sb.Append( current.Name );
                    }
                }
                else
                {
                    sb.Append( current.Name );

                    if ( current.IsGeneric )
                    {
                        sb.Append( "{" );
                        sb.Append( current.TypeParameters.Count );
                        sb.Append( "}" );
                    }
                }
            }
        }

        // Returns "<newline><indent>" trivia for the requested indent level, using elastic newline so the
        // tree remains compatible with later formatting if it ever runs again, and explicit whitespace for
        // the indentation columns. When the syntax-generation context will not textualize the tree,
        // returns an empty trivia list (matching OptionalElasticEndOfLineTriviaList semantics).
        private static SyntaxTriviaList GetNewLineAndIndentTriviaList( SyntaxGenerationContext context, int level )
        {
            if ( context.OptionalElasticEndOfLineTriviaList.Count == 0 )
            {
                return default;
            }

            if ( level <= 0 )
            {
                return context.OptionalElasticEndOfLineTriviaList;
            }

            return TriviaList( ElasticEndOfLine( context.EndOfLine ), Whitespace( new string( ' ', level * 4 ) ) );
        }

        // Adds "<newline><indent>" before the existing leading trivia of the member, so the member sits on
        // its own line at the requested indent column.
        private static MemberDeclarationSyntax AddLeadingNewLineAndIndent(
            MemberDeclarationSyntax member,
            SyntaxGenerationContext context,
            int level )
        {
            var newLeading = GetNewLineAndIndentTriviaList( context, level );

            if ( newLeading.Count == 0 )
            {
                return member;
            }

            return member.WithLeadingTrivia( newLeading.AddRange( member.GetLeadingTrivia() ) );
        }

        // Indents an injected member at memberIndentLevel: prepends the leading trivia, and (for members
        // with a Block body) sets the body braces' leading trivia to the same indent so the member reads
        // Allman-style at the right column. This runs in a single per-member O(1) pass because the
        // indent depth is computed from the type's nesting at the design-time generator level and cannot
        // be known by the IInjectMemberTransformation implementations that produce these members.
        private static MemberDeclarationSyntax IndentMember(
            MemberDeclarationSyntax member,
            SyntaxGenerationContext context,
            int memberIndentLevel )
        {
            var newLeading = GetNewLineAndIndentTriviaList( context, memberIndentLevel );

            if ( newLeading.Count == 0 )
            {
                return member;
            }

            // Kind checks are pre-pended to pattern matches per LAMA0860 (avoids the runtime cost of
            // type-test casts when the kind is the cheap discriminator).
            switch ( member.Kind() )
            {
                case SyntaxKind.MethodDeclaration when member is MethodDeclarationSyntax method && method.Body is { } methodBody:
                    member = method.WithBody( WithBraceIndent( methodBody, newLeading ) );

                    break;

                case SyntaxKind.ConstructorDeclaration when member is ConstructorDeclarationSyntax ctor && ctor.Body is { } ctorBody:
                    member = ctor.WithBody( WithBraceIndent( ctorBody, newLeading ) );

                    break;

                case SyntaxKind.DestructorDeclaration when member is DestructorDeclarationSyntax dtor && dtor.Body is { } dtorBody:
                    member = dtor.WithBody( WithBraceIndent( dtorBody, newLeading ) );

                    break;

                case SyntaxKind.OperatorDeclaration when member is OperatorDeclarationSyntax op && op.Body is { } opBody:
                    member = op.WithBody( WithBraceIndent( opBody, newLeading ) );

                    break;

                case SyntaxKind.ConversionOperatorDeclaration when member is ConversionOperatorDeclarationSyntax convOp && convOp.Body is { } convOpBody:
                    member = convOp.WithBody( WithBraceIndent( convOpBody, newLeading ) );

                    break;
            }

            return member.WithLeadingTrivia( newLeading.AddRange( member.GetLeadingTrivia() ) );

            static BlockSyntax WithBraceIndent( BlockSyntax body, SyntaxTriviaList lineLeading )
                => body
                    .WithOpenBraceToken( body.OpenBraceToken.WithLeadingTrivia( lineLeading ) )
                    .WithCloseBraceToken( body.CloseBraceToken.WithLeadingTrivia( lineLeading ) );
        }

        /// <summary>
        /// Surrounds a field or field-like event declaration with <c>#pragma warning disable</c> and <c>#pragma warning restore</c>
        /// directives for the build-only warnings that the compiler can report on this kind of declaration. Other members are
        /// returned unchanged.
        /// </summary>
        private static MemberDeclarationSyntax SuppressBuildOnlyWarnings( MemberDeclarationSyntax member, SyntaxGenerationContext context )
        {
            var warnings = member.Kind() switch
            {
                SyntaxKind.FieldDeclaration => _fieldBuildOnlyWarnings,
                SyntaxKind.EventFieldDeclaration => _eventFieldBuildOnlyWarnings,
                _ => default
            };

            if ( warnings.Count == 0 )
            {
                return member;
            }

            return member
                .WithLeadingTrivia( member.GetLeadingTrivia().Insert( 0, CreatePragmaWarningTrivia( SyntaxKind.DisableKeyword, warnings, context ) ) )
                .WithTrailingTrivia( member.GetTrailingTrivia().Add( CreatePragmaWarningTrivia( SyntaxKind.RestoreKeyword, warnings, context ) ) );
        }

        /// <summary>
        /// Creates a <c>#pragma warning</c> directive on its own line.
        /// </summary>
        private static SyntaxTrivia CreatePragmaWarningTrivia(
            SyntaxKind disableOrRestoreKeyword,
            SeparatedSyntaxList<ExpressionSyntax> warnings,
            SyntaxGenerationContext context )
            => Trivia(
                PragmaWarningDirectiveTrivia( Token( disableOrRestoreKeyword ), true )
                    .WithErrorCodes( warnings )
                    .NormalizeWhitespace( eol: context.EndOfLine )
                    .StructuredTriviaWithRequiredLeadingLineFeed( context )
                    .StructuredTriviaWithRequiredTrailingLineFeed( context ) );

        private static IEnumerable<MemberDeclarationSyntax> AddPartialModifierToTypes( IEnumerable<MemberDeclarationSyntax> injectedMembers )
        {
            foreach ( var member in injectedMembers )
            {
                // The union kind is named under its own condition, in the manner of
                // SyntaxKindExtensions.IsTypeDeclaration, because the lower Roslyn variant does not declare it.
                if ( member.Kind() is SyntaxKind.ClassDeclaration or SyntaxKind.StructDeclaration or SyntaxKind.InterfaceDeclaration
                         or SyntaxKind.RecordDeclaration or SyntaxKind.RecordStructDeclaration
#if ROSLYN_5_12_0_OR_GREATER
                         or SyntaxKind.UnionDeclaration
#endif
                     && member is TypeDeclarationSyntax typeDeclaration
                     && !typeDeclaration.Modifiers.Any( SyntaxKind.PartialKeyword ) )
                {
                    yield return
                        member.WithModifiers( member.Modifiers.Add( Token( TriviaList( ElasticSpace ), SyntaxKind.PartialKeyword, TriviaList( ElasticSpace ) ) ) );
                }
                else
                {
                    yield return member;
                }
            }
        }

        private static IEnumerable<ConstructorDeclarationSyntax> CreateInjectedConstructors(
            CompilationModel initialCompilationModel,
            CompilationModel finalCompilationModel,
            SyntaxGenerationContext syntaxGenerationContext,
            INamedType type )
        {
            // TODO: This will not work properly with universal constructor builders.
            var initialType = type.Translate( initialCompilationModel );
            var finalType = type.Translate( finalCompilationModel );

            var constructors = new List<ConstructorDeclarationSyntax>();
            var existingSignatures = new HashSet<(IType Type, RefKind RefKind)[]>( ConstructorSignatureEqualityComparer.Instance );

            // Go through all types that will get generated constructors and index existing constructors.
            foreach ( var constructor in initialType.Constructors )
            {
                existingSignatures.Add( constructor.Parameters.SelectAsArray( p => (p.Type, p.RefKind) ) );
            }

            // Additionally, add all introduced constructors to the list.
            foreach ( var introducedConstructor in finalType.Constructors.Where( c => c.Origin is { Kind: DeclarationOriginKind.Aspect } ) )
            {
                if ( (introducedConstructor.ToRef() as IIntroducedRef)?.BuilderData is not ConstructorBuilderData { ReplacedImplicitConstructor: null } )
                {
                    // Skip introduced constructors that are replacements.
                    continue;
                }

                existingSignatures.Add(
                    introducedConstructor.Parameters
                        .SelectAsArray( p => (p.Type, p.RefKind) ) );
            }

            // Empty body with proper trivia so the constructor renders on its own line: FormattedBlock
            // emits an open brace with elastic newlines on both sides and a close brace with a leading
            // elastic newline, which is enough to render Allman-style "()\n{\n\n}" without any
            // NormalizeWhitespace pass downstream.
            var emptyBody = syntaxGenerationContext.SyntaxGenerator.FormattedBlock();

            foreach ( var constructor in type.Constructors )
            {
                if ( !constructor.TryForCompilation( initialCompilationModel, out var initialConstructor ) )
                {
                    continue;
                }

                if ( initialConstructor is IntroducedDeclaration )
                {
                    continue;
                }

                var finalConstructor = constructor.Translate( finalCompilationModel );

                // Note that ParameterBuilder.Parameter does not include parameters added by advice, so we
                // must see the final parameters in the final compilation.
                var finalParameters = finalConstructor.Parameters.ToImmutableArray();
                var initialParameters = initialConstructor.Parameters.ToImmutableArray();

                var finalSignature = finalParameters.SelectAsArray( p => (p.Type, p.RefKind) );

                if ( !existingSignatures.Add( finalSignature ) )
                {
                    continue;
                }

                // For generated constructors, exclude the Partial modifier. C# 14 partial constructors require matching
                // definition and implementation parts, but design-time generated constructors are standalone.
                constructors.Add(
                    ConstructorDeclaration(
                        List<AttributeListSyntax>(),
                        finalConstructor.GetSyntaxModifierList( ModifierCategories.All & ~ModifierCategories.Partial ),
                        SyntaxFactoryEx.SafeIdentifier( finalConstructor.DeclaringType.Name ),
                        syntaxGenerationContext.SyntaxGenerator.ParameterList( finalParameters, initialCompilationModel ),
                        initialConstructor.IsImplicitlyDeclared
                            ? null
                            : ConstructorInitializer(
                                SyntaxKind.ThisConstructorInitializer,
                                ArgumentList(
                                    SeparatedList(
                                        initialParameters.SelectAsArray(
                                            p =>
                                                Argument(
                                                    p.DefaultValue != null
                                                        ? NameColon( p.Name )
                                                        : null,
                                                    GetArgumentRefToken( p ),
                                                    SyntaxFactoryEx.SafeIdentifierName( p.Name ) ) ) ) ) ),
                        emptyBody ) );

                if ( initialConstructor.Parameters.Any( p => p.DefaultValue != null ) )
                {
                    // Target constructor has optional parameters.
                    // If there is no constructor without optional parameters, we need to generate it to avoid ambiguous match.

                    var nonOptionalParameters = initialParameters.Where( p => p.DefaultValue == null ).ToArray();
                    var optionalParameters = initialParameters.Where( p => p.DefaultValue != null ).ToArray();

                    if ( existingSignatures.Add( nonOptionalParameters.SelectAsArray( p => (p.Type, p.RefKind) ) ) )
                    {
                        constructors.Add(
                            ConstructorDeclaration(
                                List<AttributeListSyntax>(),
                                initialConstructor.GetSyntaxModifierList( ModifierCategories.All & ~ModifierCategories.Partial ),
                                SyntaxFactoryEx.SafeIdentifier( initialConstructor.DeclaringType.Name ),
                                syntaxGenerationContext.SyntaxGenerator.ParameterList( nonOptionalParameters, initialCompilationModel ),
                                ConstructorInitializer(
                                    SyntaxKind.ThisConstructorInitializer,
                                    ArgumentList(
                                        SeparatedList(
                                                nonOptionalParameters.SelectAsArray(
                                                    p => Argument( null, GetArgumentRefToken( p ), SyntaxFactoryEx.SafeIdentifierName( p.Name ) ) ) )
                                            .AddRange(
                                                optionalParameters.SelectAsArray(
                                                    p =>
                                                        Argument(
                                                            NameColon( p.Name ),
                                                            GetArgumentRefToken( p ),
                                                            DefaultExpression( syntaxGenerationContext.SyntaxGenerator.TypeSyntax( p.Type ) ) ) ) ) ) ),
                                emptyBody ) );
                    }
                }
            }

            return constructors;

            static SyntaxToken GetArgumentRefToken( IParameter p )
            {
                return p.RefKind switch
                {
                    RefKind.None or RefKind.In => default,
                    RefKind.Ref or RefKind.RefReadOnly => SyntaxFactoryEx.TokenWithTrailingSpace( SyntaxKind.RefKeyword ),
                    RefKind.Out => SyntaxFactoryEx.TokenWithTrailingSpace( SyntaxKind.OutKeyword ),
                    _ => throw new AssertionFailedException( $"Unsupported: {p.RefKind}" )
                };
            }
        }

        private static ExtensionBlockDeclarationSyntax CreateExtensionBlock(
            IExtensionBlock extensionBlock,
            SyntaxList<MemberDeclarationSyntax> members,
            SyntaxGenerationContext syntaxGenerationContext,
            int blockDepth )
        {
            // Both braces use the same "newline + blockDepth*4 spaces" leading trivia so they line up
            // with the extension keyword's column once that line has its own leading indent applied.
            var blockLineLeading = GetNewLineAndIndentTriviaList( syntaxGenerationContext, blockDepth );

            return ExtensionBlockDeclaration(
                attributeLists: default,
                modifiers: default,
                SyntaxFactoryEx.TokenWithTrailingSpace( SyntaxKind.ExtensionKeyword ),
                CreateTypeParameters( extensionBlock ),
                CreateExtensionBlockParameterList( extensionBlock, syntaxGenerationContext ),
                CreateConstraintList( extensionBlock, syntaxGenerationContext ),
                Token( blockLineLeading, SyntaxKind.OpenBraceToken, default ),
                members,
                Token( blockLineLeading, SyntaxKind.CloseBraceToken, syntaxGenerationContext.OptionalElasticEndOfLineTriviaList ),
                default );
        }

        private static SyntaxList<TypeParameterConstraintClauseSyntax> CreateConstraintList(
            IExtensionBlock extensionBlock,
            SyntaxGenerationContext syntaxGenerationContext )
        {
            return syntaxGenerationContext.SyntaxGenerator.ConstraintClauses( extensionBlock );
        }

        private static ParameterListSyntax CreateExtensionBlockParameterList( IExtensionBlock extensionBlock, SyntaxGenerationContext syntaxGenerationContext )
        {
            return syntaxGenerationContext.SyntaxGenerator.ParameterList( [extensionBlock.ReceiverParameter], (CompilationModel) extensionBlock.Compilation );
        }

        /// <summary>
        /// Determines whether the language lets the type be declared as partial, which decides whether the generated
        /// source can carry a partial part of it.
        /// </summary>
        /// <remarks>
        /// <para>
        /// An enum and a delegate are the two kinds that the language cannot declare as partial. A union can be
        /// declared as partial, so a union takes the same route as a class. Roslyn reports a union as a struct, so
        /// the type kind alone does not tell a union apart, which is why a union is never re-created here: its
        /// declaration comes from the transformation that introduces it, and a partial struct emitted against a union
        /// declaration is CS0261.
        /// </para>
        /// </remarks>
        private static bool CanBeDeclaredPartial( INamedType type ) => type.TypeKind is not (TypeKind.Enum or TypeKind.Delegate);

        /// <summary>
        /// Emits the declaration of an introduced type by asking the transformation that introduces it for its
        /// syntax, and adds to it the interfaces and the members that other transformations contribute.
        /// </summary>
        private static MemberDeclarationSyntax CreateIntroducedTypeDeclaration(
            INamedType type,
            IInjectMemberTransformation typeInjection,
            MemberInjectionContext context,
            BaseListSyntax? baseList,
            SyntaxList<MemberDeclarationSyntax> members,
            SyntaxGenerationContext syntaxGenerationContext,
            int typeDepth )
        {
            var injectedMembers = typeInjection.GetInjectedMembers( context ).ToReadOnlyList();

            if ( injectedMembers.Count != 1 )
            {
                throw new AssertionFailedException(
                    $"The introduction of the type '{type}' produced {injectedMembers.Count} declarations, and exactly one was expected." );
            }

            // The transformation wraps a top-level type in its namespace, because at build time it is injected into a
            // compilation unit. The caller adds the namespace itself, so the wrapper is removed here rather than
            // emitted twice.
            var syntax = injectedMembers[0].Syntax;

            if ( syntax.Kind() == SyntaxKind.NamespaceDeclaration && syntax is NamespaceDeclarationSyntax { Members: [var singleMember] } )
            {
                syntax = singleMember;
            }

            // A second generated file carries a partial part of the type whenever another aspect layer targets it, so
            // the declaration is declared partial for every kind that the language lets be partial. An enum and a
            // delegate fall through unchanged, because neither can be partial and neither can receive a second part.
            syntax = AddPartialModifierToTypes( [syntax] ).Single();

            if ( syntax is not TypeDeclarationSyntax typeDeclaration )
            {
                // An enum and a delegate are the two kinds whose declaration is not a TypeDeclarationSyntax, and
                // neither accepts an introduced member or an introduced interface.
                Invariant.Assert(
                    members.Count == 0 && baseList == null,
                    $"The type '{type}' is of a kind that accepts neither a member nor an interface." );

                return syntax;
            }

            if ( baseList is { Types.Count: > 0 } )
            {
                typeDeclaration = (TypeDeclarationSyntax) typeDeclaration.AddBaseListTypes( baseList.Types.ToArray() );
            }

            if ( members.Count > 0 )
            {
                typeDeclaration = typeDeclaration.WithMembers( typeDeclaration.Members.AddRange( members ) );

                // A declaration that has no member list is written with a semicolon, which is the form an introduced
                // record and an introduced union take, so the braces replace it once a member is added.
                if ( typeDeclaration.OpenBraceToken.IsKind( SyntaxKind.None ) )
                {
                    var typeLineLeading = GetNewLineAndIndentTriviaList( syntaxGenerationContext, typeDepth );

                    typeDeclaration = typeDeclaration
                        .WithOpenBraceToken( Token( typeLineLeading, SyntaxKind.OpenBraceToken, default ) )
                        .WithCloseBraceToken(
                            Token( typeLineLeading, SyntaxKind.CloseBraceToken, syntaxGenerationContext.OptionalElasticEndOfLineTriviaList ) )
                        .WithSemicolonToken( default );
                }
            }

            return typeDeclaration;
        }

        private static TypeDeclarationSyntax CreatePartialType(
            INamedType type,
            BaseListSyntax? baseList,
            SyntaxList<MemberDeclarationSyntax> members,
            SyntaxGenerationContext syntaxGenerationContext,
            int typeDepth )
        {
            // The wrapping tokens (modifiers, type keyword, braces) are constructed with explicit trivia so
            // ToFullString produces parseable C# without a NormalizeWhitespace pass. Modifiers carry trailing
            // elastic spaces; the open brace carries a trailing newline; the close brace's leading trivia is
            // a newline followed by the indentation that matches typeDepth so the brace lines up with the
            // type's own indentation column. Members are expected to provide their own leading newline and
            // indentation (see FormatInjectedMember), so the open brace does not need to spray newlines.
            var modifiers = type.IsStatic
                ? TokenList(
                    SyntaxFactoryEx.TokenWithTrailingSpace( SyntaxKind.StaticKeyword ),
                    SyntaxFactoryEx.TokenWithTrailingSpace( SyntaxKind.PartialKeyword ) )
                : SyntaxTokenList.Create( SyntaxFactoryEx.TokenWithTrailingSpace( SyntaxKind.PartialKeyword ) );

            var typeLineLeading = GetNewLineAndIndentTriviaList( syntaxGenerationContext, typeDepth );
            var openBrace = Token( typeLineLeading, SyntaxKind.OpenBraceToken, default );
            var closeBrace = Token( typeLineLeading, SyntaxKind.CloseBraceToken, syntaxGenerationContext.OptionalElasticEndOfLineTriviaList );

            return type.TypeKind switch
            {
                TypeKind.Class when !type.IsRecord => ClassDeclaration(
                    attributeLists: default,
                    modifiers,
                    keyword: SyntaxFactoryEx.TokenWithTrailingSpace( SyntaxKind.ClassKeyword ),
                    SyntaxFactoryEx.SafeIdentifier( type.Name ),
                    CreateTypeParameters( type ),
                    baseList,
                    constraintClauses: default,
                    openBraceToken: openBrace,
                    members,
                    closeBraceToken: closeBrace,
                    semicolonToken: default ),
                TypeKind.Class when type.IsRecord => RecordDeclaration(
                    SyntaxKind.RecordDeclaration,
                    attributeLists: default,
                    modifiers,
                    keyword: SyntaxFactoryEx.TokenWithTrailingSpace( SyntaxKind.RecordKeyword ),
                    classOrStructKeyword: SyntaxFactoryEx.TokenWithTrailingSpace( SyntaxKind.ClassKeyword ),
                    SyntaxFactoryEx.SafeIdentifier( type.Name ),
                    CreateTypeParameters( type ),
                    parameterList: null,
                    baseList,
                    constraintClauses: default,
                    openBraceToken: openBrace,
                    members,
                    closeBraceToken: closeBrace,
                    semicolonToken: default ),
#if ROSLYN_5_12_0_OR_GREATER
                // A union declaration is reported as a struct, so it is named before the struct arm, which would
                // otherwise emit a partial struct against a partial union and make the compiler report CS0261. The
                // partial part carries no case list, because the part that the introduction transformation emits
                // carries it.
                //
                // The attribute form is excluded, because it is an ordinary class or struct in the source and a
                // partial part written with the union keyword would be the CS0261 that this arm exists to avoid.
                TypeKind.Struct when type.Facets.Union?.UnionKind == Code.Types.UnionKind.Declaration => UnionDeclaration(
                    attributeLists: default,
                    modifiers,
                    keyword: SyntaxFactoryEx.TokenWithTrailingSpace( SyntaxKind.UnionKeyword ),
                    SyntaxFactoryEx.SafeIdentifier( type.Name ),
                    CreateTypeParameters( type ),
                    parameterList: null,
                    baseList,
                    constraintClauses: default,
                    openBraceToken: openBrace,
                    members,
                    closeBraceToken: closeBrace,
                    semicolonToken: default ),
#endif
                TypeKind.Struct when !type.IsRecord => StructDeclaration(
                    attributeLists: default,
                    modifiers,
                    keyword: SyntaxFactoryEx.TokenWithTrailingSpace( SyntaxKind.StructKeyword ),
                    SyntaxFactoryEx.SafeIdentifier( type.Name ),
                    CreateTypeParameters( type ),
                    baseList,
                    constraintClauses: default,
                    openBraceToken: openBrace,
                    members,
                    closeBraceToken: closeBrace,
                    semicolonToken: default ),
                TypeKind.Struct when type.IsRecord => RecordDeclaration(
                    SyntaxKind.RecordStructDeclaration,
                    attributeLists: default,
                    modifiers,
                    keyword: SyntaxFactoryEx.TokenWithTrailingSpace( SyntaxKind.RecordKeyword ),
                    classOrStructKeyword: SyntaxFactoryEx.TokenWithTrailingSpace( SyntaxKind.StructKeyword ),
                    SyntaxFactoryEx.SafeIdentifier( type.Name ),
                    CreateTypeParameters( type ),
                    parameterList: null,
                    baseList,
                    constraintClauses: default,
                    openBraceToken: openBrace,
                    members,
                    closeBraceToken: closeBrace,
                    semicolonToken: default ),
                TypeKind.Interface => InterfaceDeclaration(
                    attributeLists: default,
                    modifiers,
                    keyword: SyntaxFactoryEx.TokenWithTrailingSpace( SyntaxKind.InterfaceKeyword ),
                    SyntaxFactoryEx.SafeIdentifier( type.Name ),
                    CreateTypeParameters( type ),
                    baseList,
                    constraintClauses: default,
                    openBraceToken: openBrace,
                    members,
                    closeBraceToken: closeBrace,
                    semicolonToken: default ),
                _ => throw new AssertionFailedException( $"Unknown type kind: {type.TypeKind}." )
            };
        }

        private static TypeParameterListSyntax? CreateTypeParameters( INamedType type )
        {
            if ( !type.IsGeneric )
            {
                return null;
            }

            static SyntaxToken GetVarianceToken( VarianceKind variance )
            {
                // Variance keywords need a trailing space, otherwise `in`/`out` joins with the following
                // type-parameter identifier (e.g. `IRepository<inT>`) and produces invalid C#.
                return variance switch
                {
                    VarianceKind.None => default,
                    VarianceKind.In => SyntaxFactoryEx.TokenWithTrailingSpace( SyntaxKind.InKeyword ),
                    VarianceKind.Out => SyntaxFactoryEx.TokenWithTrailingSpace( SyntaxKind.OutKeyword ),
                    _ => throw new AssertionFailedException( $"Unknown variance: {variance}." )
                };
            }

            return TypeParameterList(
                SeparatedList(
                    type.TypeParameters.SelectAsReadOnlyList( tp => TypeParameter( tp.Name ).WithVarianceKeyword( GetVarianceToken( tp.Variance ) ) ) ) );
        }

        private static MemberDeclarationSyntax AddHeader( MemberDeclarationSyntax node, NullableContextOptions nullableContextOptions )
            => node switch
            {
                NamespaceDeclarationSyntax or ClassDeclarationSyntax or StructDeclarationSyntax or RecordDeclarationSyntax or InterfaceDeclarationSyntax =>
                    node.WithLeadingTrivia( GetHeader( nullableContextOptions ) ),
                _ => node
            };

        /// <summary>
        /// Gets the header that marks a generated file as generated code.
        /// </summary>
        /// <param name="nullableContextOptions">The nullable context options of the project.</param>
        /// <remarks>
        /// <para>
        /// The header is made of regular single-line comments. A documentation comment (<c>///</c>) is not valid before a
        /// <c>namespace</c> declaration, so the compiler reports CS1587 when it checks documentation comments. Before a type
        /// declaration, a documentation comment would become the documentation of the type. See
        /// https://github.com/metalama/Metalama/issues/2448.
        /// </para>
        /// <para>
        /// The compiler recognizes the <c>&lt;auto-generated&gt;</c> comment and disables both the nullable annotation context
        /// and the nullable warning context of the file. When the project enables the nullable annotation context, the header
        /// therefore ends with a <c>#nullable enable annotations</c> directive. The signatures of the generated members then have
        /// the same nullability as in the final code, and their nullable annotations do not cause CS8669.
        /// </para>
        /// <para>
        /// The nullable warning context of the file stays disabled. The bodies of the generated members are placeholders that are
        /// never executed, such as <c>return default(T);</c>, so nullable warnings on them would be meaningless. The warnings on
        /// the code that uses the generated members depend on the nullable context of that code, not on the context of this file.
        /// </para>
        /// </remarks>
        private static SyntaxTriviaList GetHeader( NullableContextOptions nullableContextOptions )
        {
            var header = TriviaList(
                Comment( "// <auto-generated>" ),
                LineFeed,
                Comment( "// Generated by Metalama to support the code editing experience. This is NOT the code that gets executed." ),
                LineFeed,
                Comment( "// </auto-generated>" ),
                LineFeed );

            if ( nullableContextOptions is NullableContextOptions.Enable or NullableContextOptions.Annotations )
            {
                header = header.Add(
                    Trivia(
                        NullableDirectiveTrivia(
                                Token( TriviaList( Space ), SyntaxKind.EnableKeyword, TriviaList() ),
                                Token( TriviaList( Space ), SyntaxKind.AnnotationsKeyword, TriviaList() ),
                                true )
                            .WithEndOfDirectiveToken( Token( TriviaList(), SyntaxKind.EndOfDirectiveToken, TriviaList( LineFeed ) ) ) ) );
            }

            return header.AddRange( [LineFeed, LineFeed] );
        }

        private sealed class ConstructorSignatureEqualityComparer : IEqualityComparer<(IType Type, RefKind RefKind)[]>
        {
            public static ConstructorSignatureEqualityComparer Instance { get; } = new();

            private readonly SignatureTypeComparer _typeComparer = SignatureTypeComparer.Instance;

            private ConstructorSignatureEqualityComparer() { }

            public bool Equals( (IType Type, RefKind RefKind)[]? x, (IType Type, RefKind RefKind)[]? y )
            {
                if ( x == null || y == null )
                {
                    return x == null && y == null;
                }

                if ( x.Length != y.Length )
                {
                    return false;
                }

                return this.Equals( x, y, x.Length );
            }

            private bool Equals( (IType Type, RefKind RefKind)[] x, (IType Type, RefKind RefKind)[] y, int count )
            {
                for ( var i = 0; i < count; i++ )
                {
                    if ( x[i].RefKind != y[i].RefKind )
                    {
                        return false;
                    }

                    if ( !this._typeComparer.Equals( x[i].Type, y[i].Type ) )
                    {
                        return false;
                    }
                }

                return true;
            }

            public int GetHashCode( (IType Type, RefKind RefKind)[] obj )
            {
                var hashCode = obj.Length;

                for ( var i = 0; i < obj.Length; i++ )
                {
                    hashCode = HashCode.Combine( hashCode, this._typeComparer.GetHashCode( obj[i].Type ), (int) obj[i].RefKind );
                }

                return hashCode;
            }
        }

        private static bool IsInNonPartialSourceType( INamedType declaringType )
        {
            var currentType = declaringType;

            // Go to the closest type that does not originate in an aspect.
            while ( currentType.Origin.Kind is DeclarationOriginKind.Aspect && currentType.DeclaringType != null )
            {
                currentType = currentType.DeclaringType;
            }

            return currentType.Origin.Kind is not DeclarationOriginKind.Aspect && !currentType.IsPartial;
        }
    }
}