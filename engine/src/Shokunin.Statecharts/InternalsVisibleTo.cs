using System.Runtime.CompilerServices;

// Lets Shokunin.Statecharts.Tests exercise internal types directly
// without widening their public surface. No other assembly is granted this access.
[assembly: InternalsVisibleTo("Shokunin.Statecharts.Tests")]
