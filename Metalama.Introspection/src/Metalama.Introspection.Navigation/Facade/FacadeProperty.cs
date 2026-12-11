// Copyright (c) 2020-2025 SharpCrafters s.r.o. and contributors.
// SharpCrafters s.r.o. licenses this file to you under either the MIT license or a proprietary license, depending on the repository from which it was obtained.
// Refer to LICENSE.md in the repository root for complete details.

using System;

namespace Metalama.Introspection.Navigation.Facade;

/// <summary>
/// Represents a property of a <see cref="FacadeType"/>.
/// </summary>
/// <param name="Name">The name of the property or field.</param>
/// <param name="Type">The declared type of the property or field.</param>
/// <param name="GetFunc">A compiled delegate that gets the value of the property or field of an object.</param>
public sealed record FacadeProperty( string Name, Type Type, Func<object, object?> GetFunc );
