// Copyright (c) 2020-2025 SharpCrafters s.r.o. and contributors.
// SharpCrafters s.r.o. licenses this file to you under either the MIT license or a proprietary license, depending on the repository from which it was obtained.
// Refer to LICENSE.md in the repository root for complete details.

namespace Metalama.Introspection.Navigation.Results;

/// <summary>
/// A property of an expanded <see cref="ObjectNode"/>.
/// </summary>
/// <param name="Name">The name of the property.</param>
/// <param name="Value">The value of the property, or an <see cref="ErrorNode"/> when getting it threw an exception.</param>
public sealed record PropertyNode( string Name, ResultNode Value );
