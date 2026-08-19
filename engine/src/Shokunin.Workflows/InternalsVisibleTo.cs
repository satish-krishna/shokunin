using System.Runtime.CompilerServices;

// Lets Shokunin.Workflows.Tests exercise internal loader types directly (e.g.
// Shokunin.Workflows.Loading.PredicateCondition, Shokunin.Workflows.Loading.ContainerBodyRouting)
// without widening their public surface. No other assembly is granted this access.
[assembly: InternalsVisibleTo("Shokunin.Workflows.Tests")]
