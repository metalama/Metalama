// Copyright (c) 2020-2025 SharpCrafters s.r.o. and contributors.
// SharpCrafters s.r.o. licenses this file to you under either the MIT license or a proprietary license, depending on the repository from which it was obtained.
// Refer to LICENSE.md in the repository root for complete details.

using System.Collections.Immutable;

namespace Metalama.Introspection.Navigation.Results;

/// <summary>
/// A <see cref="System.FormattableString"/>, such as a diagnostic message, whose object arguments are kept as nodes.
/// </summary>
public sealed class RichTextNode : ResultNode
{
    /// <summary>
    /// Initializes a new instance of the <see cref="RichTextNode"/> class.
    /// </summary>
    /// <param name="text">The formatted text.</param>
    /// <param name="segments">The segments of the text.</param>
    public RichTextNode( string text, ImmutableArray<RichTextSegment> segments )
    {
        this.Text = text;
        this.Segments = segments;
    }

    /// <summary>
    /// Gets the formatted text, which is the concatenation of the text of the segments.
    /// </summary>
    public string Text { get; }

    /// <summary>
    /// Gets the segments of the text, in order. It is empty when the text could not be split.
    /// </summary>
    public ImmutableArray<RichTextSegment> Segments { get; }
}
