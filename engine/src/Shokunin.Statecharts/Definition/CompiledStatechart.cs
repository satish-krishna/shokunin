using Shokunin.Statecharts.Runtime;

namespace Shokunin.Statecharts.Definition;

/// <summary>
/// One definition version, parsed and compiled once. The resolver and validator are derived from the
/// definition and are meaningless apart from it, so they travel together rather than being resolved
/// separately by every consumer.
/// </summary>
public sealed record CompiledStatechart(
    StatechartDefinition Definition, TransitionResolver Resolver, DataSchemaValidator Validator);
