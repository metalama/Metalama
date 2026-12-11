![Metalama by PostSharp](https://raw.githubusercontent.com/metalama/.github/HEAD/images/metalama.svg)

The `Metalama.Introspection.Navigation` package contains the infrastructure shared by `Metalama.LinqPad` and
`Metalama.Mcp` to display objects of the Metalama code model and introspection API:

* the facade walker, which decides which members of an object are shown and in which order;
* the result tree, which summarizes a value with depth and item limits;
* the links, which name an object by a stable anchor and a path of steps, and resolve it again.

Its public API is supported, and it can be used by other tools that display or navigate these objects.
