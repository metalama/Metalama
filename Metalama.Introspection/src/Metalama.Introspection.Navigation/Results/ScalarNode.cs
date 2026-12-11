// Copyright (c) 2020-2025 SharpCrafters s.r.o. and contributors.
// SharpCrafters s.r.o. licenses this file to you under either the MIT license or a proprietary license, depending on the repository from which it was obtained.
// Refer to LICENSE.md in the repository root for complete details.

namespace Metalama.Introspection.Navigation.Results;

/// <summary>
/// A value shown inline: null, a string, a number, a Boolean, an enum value, or another value shown with its string form.
/// </summary>
public sealed class ScalarNode : ResultNode
{
    /// <summary>
    /// Initializes a new instance of the <see cref="ScalarNode"/> class.
    /// </summary>
    /// <param name="kind">The kind of the value.</param>
    /// <param name="text">The text of the value, or <see langword="null"/> for <see cref="ScalarKind.Null"/>.</param>
    public ScalarNode( ScalarKind kind, string? text )
    {
        this.Kind = kind;
        this.Text = text;
    }

    /// <summary>
    /// Gets the kind of the value.
    /// </summary>
    public ScalarKind Kind { get; }

    /// <summary>
    /// Gets the text of the value, formatted with the invariant culture, or <see langword="null"/> for <see cref="ScalarKind.Null"/>.
    /// </summary>
    public string? Text { get; }
}
