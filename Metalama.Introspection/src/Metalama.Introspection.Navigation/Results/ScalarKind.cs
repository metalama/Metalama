// Copyright (c) 2020-2025 SharpCrafters s.r.o. and contributors.
// SharpCrafters s.r.o. licenses this file to you under either the MIT license or a proprietary license, depending on the repository from which it was obtained.
// Refer to LICENSE.md in the repository root for complete details.

namespace Metalama.Introspection.Navigation.Results;

/// <summary>
/// The kind of a <see cref="ScalarNode"/>.
/// </summary>
public enum ScalarKind
{
    /// <summary>
    /// The value is <see langword="null"/>.
    /// </summary>
    Null,
    /// <summary>
    /// A string or a character.
    /// </summary>
    String,
    /// <summary>
    /// A number of a primitive type or a <see cref="decimal"/>.
    /// </summary>
    Number,
    /// <summary>
    /// A <see cref="bool"/>.
    /// </summary>
    Boolean,
    /// <summary>
    /// An enum value other than a <see cref="Metalama.Framework.Diagnostics.Severity"/>.
    /// </summary>
    Enum,
    /// <summary>
    /// A <see cref="Metalama.Framework.Diagnostics.Severity"/>.
    /// </summary>
    Severity,
    /// <summary>
    /// Another value shown with its string form, such as a <see cref="System.DateTime"/>, a <see cref="System.Guid"/> or a <see cref="System.Type"/>.
    /// </summary>
    Other
}
