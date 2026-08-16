using System.Runtime.CompilerServices;

// Lets Switchyard.Workflows.Tests exercise internal loader types directly (e.g.
// Switchyard.Workflows.Loading.PredicateCondition, Switchyard.Workflows.Loading.ContainerBodyRouting)
// without widening their public surface. No other assembly is granted this access.
[assembly: InternalsVisibleTo("Switchyard.Workflows.Tests")]
