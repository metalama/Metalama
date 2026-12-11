// Copyright (c) 2020-2025 SharpCrafters s.r.o. and contributors.
// SharpCrafters s.r.o. licenses this file to you under either the MIT license or a proprietary license, depending on the repository from which it was obtained.
// Refer to LICENSE.md in the repository root for complete details.

namespace Metalama.Introspection.Navigation.Results;

/// <summary>
/// An exception thrown while getting a value. Rendering continues around it.
/// </summary>
public sealed class ErrorNode : ResultNode
{
    /// <summary>
    /// Initializes a new instance of the <see cref="ErrorNode"/> class.
    /// </summary>
    /// <param name="exceptionType">The name of the type of the exception.</param>
    /// <param name="message">The message of the exception.</param>
    public ErrorNode( string exceptionType, string message )
    {
        this.ExceptionType = exceptionType;
        this.Message = message;
    }

    /// <summary>
    /// Gets the name of the type of the exception, without namespace.
    /// </summary>
    public string ExceptionType { get; }

    /// <summary>
    /// Gets the message of the exception.
    /// </summary>
    public string Message { get; }
}
