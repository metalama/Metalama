// Copyright (c) 2020-2025 SharpCrafters s.r.o. and contributors.
// SharpCrafters s.r.o. licenses this file to you under either the MIT license or a proprietary license, depending on the repository from which it was obtained.
// Refer to LICENSE.md in the repository root for complete details.

using Metalama.Framework.Code;
using System.Diagnostics.CodeAnalysis;

namespace Metalama.Introspection.Navigation.Links;

/// <summary>
/// Connects links to the loaded workspaces: it maps a compilation to the scope of a link, and a scope back to a compilation.
/// </summary>
public interface ILinkContext
{
    /// <summary>
    /// Gets the workspace, scope and code version of a compilation of the code model.
    /// </summary>
    /// <param name="compilation">The compilation.</param>
    /// <param name="workspace">The key of the workspace.</param>
    /// <param name="scope">The scope, <c>Project@tfm</c> or <c>Project</c>, when the method returns <see langword="true"/>.</param>
    /// <param name="isTransformed">Whether the compilation is the transformed code rather than the source code.</param>
    /// <returns><see langword="true"/> when the compilation belongs to a loaded workspace.</returns>
    bool TryGetScope( ICompilation compilation, out string? workspace, [NotNullWhen( true )] out string? scope, out bool isTransformed );

    /// <summary>
    /// Gets the link of an object that is neither a declaration nor a type but has a stable anchor of its own,
    /// such as a project or a workspace.
    /// </summary>
    /// <param name="value">The object.</param>
    /// <returns>The link of the object, or <see langword="null"/> when it has no anchor of its own.</returns>
    Link? GetObjectAnchor( object value );

    /// <summary>
    /// Gets the current fingerprint of a workspace.
    /// </summary>
    /// <param name="workspace">The key of the workspace, or <see langword="null"/> for the default workspace.</param>
    /// <returns>The fingerprint, or <see langword="null"/> when it is unknown. See <see cref="WorkspaceFingerprint"/>.</returns>
    string? GetFingerprint( string? workspace );

    /// <summary>
    /// Gets the compilation of a scope.
    /// </summary>
    /// <param name="workspace">The key of the workspace, or <see langword="null"/> for the default workspace.</param>
    /// <param name="scope">The scope, <c>Project@tfm</c> or <c>Project</c>.</param>
    /// <param name="isTransformed">Whether to get the transformed code instead of the source code.</param>
    /// <param name="compilation">The compilation, when the method returns <see langword="true"/>.</param>
    /// <param name="error">A message that explains why the scope cannot be resolved, when the method returns <see langword="false"/>.</param>
    /// <returns><see langword="true"/> when the compilation was found.</returns>
    bool TryGetCompilation( string? workspace, string scope, bool isTransformed, [NotNullWhen( true )] out ICompilation? compilation, [NotNullWhen( false )] out string? error );

    /// <summary>
    /// Resolves an anchor that is a collection name, such as <c>projects</c> or <c>diagnostics</c>.
    /// </summary>
    /// <param name="workspace">The key of the workspace, or <see langword="null"/> for the default workspace.</param>
    /// <param name="scope">The scope, <c>Project@tfm</c>, <c>Project</c>, or <see cref="Link.WholeWorkspaceScope"/>.</param>
    /// <param name="name">The name of the anchor.</param>
    /// <param name="value">The object, when the method returns <see langword="true"/>.</param>
    /// <param name="error">A message that explains why the anchor cannot be resolved, when the method returns <see langword="false"/>.</param>
    /// <returns><see langword="true"/> when the anchor was resolved.</returns>
    bool TryGetCollectionAnchor( string? workspace, string scope, string name, out object? value, [NotNullWhen( false )] out string? error );
}
