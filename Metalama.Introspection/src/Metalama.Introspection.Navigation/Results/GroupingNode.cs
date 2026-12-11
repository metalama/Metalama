// Copyright (c) 2020-2025 SharpCrafters s.r.o. and contributors.
// SharpCrafters s.r.o. licenses this file to you under either the MIT license or a proprietary license, depending on the repository from which it was obtained.
// Refer to LICENSE.md in the repository root for complete details.

namespace Metalama.Introspection.Navigation.Results;

/// <summary>
/// A group of a <c>GroupBy</c>.
/// </summary>
public sealed class GroupingNode : ResultNode
{
    /// <summary>
    /// Initializes a new instance of the <see cref="GroupingNode"/> class.
    /// </summary>
    /// <param name="key">The key of the group.</param>
    /// <param name="items">The items of the group.</param>
    public GroupingNode( ResultNode key, CollectionNode items )
    {
        this.Key = key;
        this.Items = items;
    }

    /// <summary>
    /// Gets the key of the group, collapsed.
    /// </summary>
    public ResultNode Key { get; }

    /// <summary>
    /// Gets the items of the group.
    /// </summary>
    public CollectionNode Items { get; }
}
