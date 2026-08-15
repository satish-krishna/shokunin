using System;

namespace Switchyard.Workflows.Schemas;

/// <summary>
/// Reflects a concrete <c>Switchyard.Workflows.Steps.SchemaStep&lt;TInput, TOutput&gt;</c> subtype's
/// runtime <see cref="Type"/> to derive its input/output JSON schemas from those DTOs (spec §4.3:
/// "Each registered SchemaStep subclass declares its own input/output schema, tied to its DTOs"). This
/// is the schema-GENERATION half of the (user-expanded) Task 9; Task 9b builds the
/// <c>inputPath</c>/<c>outputPath</c> and branch-exhaustiveness VALIDATIONS that consume the
/// <see cref="StepSchema"/>s this interface produces.
/// </summary>
/// <remarks>
/// DI-injectable singleton -- same shape as <c>Switchyard.Workflows.Loading.IStepTypeRegistry</c>,
/// <c>Switchyard.Workflows.Binding.IBinderRegistry</c>, and
/// <c>Switchyard.Workflows.ErrorHandling.IStepErrorPolicyStore</c>
/// (<c>services.AddSingleton&lt;IStepSchemaProvider, StepSchemaProvider&gt;()</c>). Schema generation via
/// reflection is not free; the concrete implementation caches by <see cref="Type"/> so it only runs once
/// per concrete step type for the process's lifetime.
/// </remarks>
public interface IStepSchemaProvider
{
    /// <summary>
    /// Returns the <see cref="StepSchema"/> (input + output JSON schemas) for <paramref name="stepType"/>,
    /// generating and caching it on first request.
    /// </summary>
    /// <param name="stepType">
    /// A concrete step <see cref="Type"/> whose base chain includes the open generic
    /// <c>Switchyard.Workflows.Steps.SchemaStep&lt;,&gt;</c> -- the same kind of <see cref="Type"/> the
    /// loader resolves via <c>Switchyard.Workflows.Loading.IStepTypeRegistry.Resolve</c>. Anything else
    /// (a <see cref="Type"/> that is not a <c>SchemaStep&lt;,&gt;</c> subtype) throws immediately,
    /// naming the offending type -- a fail-fast diagnostic rather than a silent null/empty schema.
    /// </param>
    StepSchema GetSchema(Type stepType);
}
