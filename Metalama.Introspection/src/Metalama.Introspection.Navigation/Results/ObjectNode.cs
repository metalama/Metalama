// Copyright (c) 2020-2025 SharpCrafters s.r.o. and contributors.
// SharpCrafters s.r.o. licenses this file to you under either the MIT license or a proprietary license, depending on the repository from which it was obtained.
// Refer to LICENSE.md in the repository root for complete details.

using System.Collections.Immutable;

namespace Metalama.Introspection.Navigation.Results;

/// <summary>
/// An object, either collapsed to its summary (<see cref="Properties"/> is <c>null</c>) or expanded to its properties.
/// </summary>
public sealed class ObjectNode : ResultNode
{
    /// <summary>
    /// Initializes a new instance of the <see cref="ObjectNode"/> class.
    /// </summary>
    /// <param name="typeName">The name of the type of the object. See <see cref="TypeName"/>.</param>
    /// <param name="display">The summary of the object. See <see cref="Display"/>.</param>
    public ObjectNode( string typeName, string display )
    {
        this.TypeName = typeName;
        this.Display = display;
    }

    /// <summary>
    /// Gets the name of the type of the object, without namespaces. An object of the code model is named by its public interface, such as <c>IMethod</c>, and an anonymous type by its members, such as <c>{ Name, Complexity }</c>.
    /// </summary>
    public string TypeName { get; }

    /// <summary>
    /// Gets the one-line summary of the object, such as the display string of a declaration or the message of a diagnostic.
    /// </summary>
    public string Display { get; }

    /// <summary>
    /// Gets the source location, as <c>path:line</c> relative to the workspace root.
    /// </summary>
    public string? Location { get; init; }

    /// <summary>
    /// Gets the name of the public interface used to type the C# expression that resolves the object, such as <c>IMethod</c>.
    /// </summary>
    public string? InterfaceName { get; init; }

    /// <summary>
    /// Gets a value indicating whether the object is a declaration of the code model.
    /// </summary>
    public bool IsDeclaration { get; init; }

    /// <summary>
    /// Gets a value indicating whether the object comes from the transformed code rather than from the source code.
    /// </summary>
    public bool IsTransformed { get; init; }

    /// <summary>
    /// Gets the displayed properties, in display order, or <see langword="null"/> when the object is collapsed.
    /// </summary>
    public ImmutableArray<PropertyNode>? Properties { get; init; }
}
