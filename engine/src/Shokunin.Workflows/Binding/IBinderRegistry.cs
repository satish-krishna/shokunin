using System.Collections.Generic;

namespace Shokunin.Workflows.Binding;

/// <summary>
/// App-level registry (strategy pattern) mapping a workflow-declared binding-language name to the
/// <see cref="IPathBinder"/> that implements it. The app REGISTERS which languages are available
/// (typically as a singleton in DI -- see <see cref="BinderRegistry"/>); individual workflow
/// definitions DECLARE which one they want. Binder selection is intentionally per-workflow, not a
/// single hardcoded default, because JSONPath and JMESPath are not interchangeable -- they support
/// different expression syntaxes and a workflow authored against one would silently misbehave (or
/// throw) if resolved against the other.
/// </summary>
public interface IBinderRegistry
{
    /// <summary>The language name used when a workflow omits <c>inputLanguage</c>.</summary>
    string DefaultLanguage { get; }

    /// <summary>
    /// Resolves a binding-language name to its registered <see cref="IPathBinder"/>.
    /// Case-insensitive. <paramref name="languageName"/> null or empty resolves to the registry's
    /// default language (JSONPath). An unrecognized, non-empty name throws immediately (fail-fast),
    /// naming the unknown language in the exception message, rather than silently falling back to
    /// a default binder that would misinterpret the workflow's expressions.
    /// </summary>
    /// <param name="languageName">
    /// The binding language declared by the workflow (e.g. "jsonpath", "jmespath"), or null/empty
    /// to request the default.
    /// </param>
    /// <returns>The <see cref="IPathBinder"/> registered for that language.</returns>
    IPathBinder Resolve(string? languageName);

    /// <summary>Returns all registered binding language names in deterministic order.</summary>
    IReadOnlyCollection<string> GetRegisteredLanguages();
}
