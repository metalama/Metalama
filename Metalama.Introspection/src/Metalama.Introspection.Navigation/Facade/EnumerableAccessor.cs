// Copyright (c) 2020-2025 SharpCrafters s.r.o. and contributors.
// SharpCrafters s.r.o. licenses this file to you under either the MIT license or a proprietary license, depending on the repository from which it was obtained.
// Refer to LICENSE.md in the repository root for complete details.

using Metalama.Framework.Engine;
using System;
using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace Metalama.Introspection.Navigation.Facade
{
    /// <summary>
    /// Exposes the number of items in a collection.
    /// </summary>
    public sealed class EnumerableAccessor
    {
        private readonly MethodInfo? _getter;
        private static readonly ConcurrentDictionary<Type, EnumerableAccessor> _instances = new();

        // Does not keep collectible types alive. See FacadeTypeFactory.
        private static readonly ConditionalWeakTable<Type, EnumerableAccessor> _collectibleInstances = new();

        /// <summary>
        /// Gets the accessor of a collection type.
        /// </summary>
        /// <param name="type">The type of the collection.</param>
        /// <returns>The accessor, cached by type.</returns>
        public static EnumerableAccessor Get( Type type )
            => FacadeTypeFactory.IsCollectible( type )
                ? _collectibleInstances.GetValue( type, t => new EnumerableAccessor( t ) )
                : _instances.GetOrAdd( type, t => new EnumerableAccessor( t ) );

        private EnumerableAccessor( Type type )
        {
            this._getter = type.GetProperty( "Count", BindingFlags.Instance | BindingFlags.Public )?.GetMethod
                           ?? type.GetProperty( "Length", BindingFlags.Instance | BindingFlags.Public )?.GetMethod;

            // TODO: use a compiled Lambda expression.

            if ( this._getter != null && this._getter.ReturnType != typeof(int) )
            {
                this._getter = null;
            }
        }

        /// <summary>
        /// Gets a value indicating whether the type has a public <c>Count</c> or <c>Length</c> property of type <see cref="int"/>.
        /// </summary>
        public bool HasCount => this._getter != null;

        /// <summary>
        /// Gets the number of items of a collection. Call it only when <see cref="HasCount"/> is <see langword="true"/>.
        /// </summary>
        /// <param name="obj">The collection, of the type that the accessor was obtained for.</param>
        /// <returns>The value of its <c>Count</c> or <c>Length</c> property.</returns>
        public int GetCount( object obj ) => (int) this._getter.AssertNotNull().Invoke( obj, null )!;
    }
}