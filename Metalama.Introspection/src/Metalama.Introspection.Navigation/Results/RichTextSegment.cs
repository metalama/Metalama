// Copyright (c) 2020-2025 SharpCrafters s.r.o. and contributors.
// SharpCrafters s.r.o. licenses this file to you under either the MIT license or a proprietary license, depending on the repository from which it was obtained.
// Refer to LICENSE.md in the repository root for complete details.

namespace Metalama.Introspection.Navigation.Results;

/// <summary>
/// A segment of a <see cref="RichTextNode"/>: either literal text or an argument.
/// </summary>
/// <param name="Text">The text of the segment. For an argument, the argument formatted as in the text.</param>
/// <param name="Argument">The argument, collapsed, or <see langword="null"/> when the segment is literal text.</param>
public sealed record RichTextSegment( string? Text, ResultNode? Argument );
