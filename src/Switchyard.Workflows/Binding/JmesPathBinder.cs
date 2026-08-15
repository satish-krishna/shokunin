using DevLab.JmesPath;
using DevLab.JmesPath.Expressions;
using Newtonsoft.Json.Linq;

namespace Switchyard.Workflows.Binding;

/// <summary>
/// Binds input by selecting a token from workflow data using JMESPath expressions
/// (https://jmespath.org), via the JmesPath.Net library (<c>DevLab.JmesPath</c>), which parses and
/// evaluates directly against Newtonsoft <see cref="JToken"/> -- no JSON string round-trip. Unlike
/// JSONPath, JMESPath supports projections (e.g. <c>"items[*].price"</c>) and built-in functions
/// (e.g. <c>"length(items)"</c>).
/// </summary>
/// <remarks>
/// <b>Stateless by design:</b> a fresh <see cref="JmesPath"/> parser is constructed on every
/// <see cref="Select"/> call -- no parser instance is held on this class as a field. This binder is
/// registered as a singleton (via <see cref="IBinderRegistry"/> / DI) and may be called concurrently
/// from many workflow steps executing in parallel.
/// <para>
/// This is not a theoretical caveat: decompiling <c>DevLab.JmesPath.JmesPath.Parse</c> shows every
/// expression parsed from the SAME <see cref="JmesPath"/> instance is wired (via
/// <c>ContextEvaluatorVisitor</c>) to that instance's single internal <c>ScopeParticipant</c>
/// (constructed once, in the constructor). <c>ScopeParticipant</c> holds a plain <c>root_</c> field
/// and a <c>Stack&lt;JToken&gt;</c> of scopes, both mutated on every <c>Transform</c> call (root-
/// reference (<c>$</c>) and scoped-variable expressions read/write it). A reused
/// <see cref="JmesPath"/> instance evaluating expressions concurrently races on that shared,
/// non-thread-safe state -- empirically reproduced (thousands of wrong-root results per 10k
/// concurrent calls of a <c>$</c>-referencing expression) while building this binder, before this
/// stateless fix. See
/// <c>BinderTests.JmesPathBinder_used_concurrently_from_many_tasks_produces_correct_results_with_no_corruption</c>
/// for the test that proves the fix under load.
/// </para>
/// </remarks>
public class JmesPathBinder : IPathBinder
{
    /// <summary>
    /// Evaluates a JMESPath <paramref name="expression"/> against <paramref name="data"/>.
    /// </summary>
    /// <param name="data">The JSON workflow data.</param>
    /// <param name="expression">
    /// A JMESPath expression (e.g. <c>"order.total"</c>, <c>"items[*].price"</c>,
    /// <c>"length(items)"</c>). If null or empty, the whole <paramref name="data"/> object is
    /// returned (contract parity with <see cref="JsonPathBinder"/>'s whole-object bind).
    /// </param>
    /// <returns>
    /// The selected token, the whole <paramref name="data"/> if <paramref name="expression"/> is
    /// null/empty, or null if the expression does not match anything in <paramref name="data"/>.
    /// </returns>
    /// <remarks>
    /// <para>
    /// <b>No-match contract:</b> JMESPath itself has no way to distinguish "this path is absent"
    /// from "this path is present and its JSON value is literally <c>null</c>" -- both evaluate,
    /// per the JMESPath spec, to a JSON <c>null</c> result. This method normalizes that JSON
    /// <c>null</c> result (a non-null <see cref="JToken"/> of <see cref="JTokenType.Null"/>) to a
    /// real C# <see langword="null"/>, so callers get one clean "no value" signal instead of having
    /// to special-case a null-typed token.
    /// </para>
    /// <para>
    /// <b>This differs from <see cref="JsonPathBinder"/>.</b> <see cref="JsonPathBinder"/> uses
    /// Newtonsoft's <c>JToken.SelectToken</c>, which CAN tell the two cases apart: an absent path
    /// returns a real C# <see langword="null"/>, while a present path whose value is JSON
    /// <c>null</c> returns a non-null <see cref="JToken"/> of type <see cref="JTokenType.Null"/>.
    /// <b>JmesPathBinder collapses that distinction</b> -- for JMESPath, "absent" and "present but
    /// null" are indistinguishable and both come back as C# <see langword="null"/> from this
    /// method. Any caller (e.g. the binder registry / schema-driven step wiring) that needs to
    /// tell "field missing" apart from "field explicitly set to null" cannot rely on
    /// <see cref="JmesPathBinder"/> to make that distinction, even though <see cref="JsonPathBinder"/>
    /// can.
    /// </para>
    /// </remarks>
    public JToken? Select(JObject data, string? expression)
    {
        // If no expression or empty expression, return whole object (contract parity with
        // JsonPathBinder's whole-object bind behavior).
        if (string.IsNullOrEmpty(expression))
        {
            return data;
        }

        // Fresh parser per call -- deliberately NOT a reused instance field. A shared JmesPath
        // instance wires every parsed expression's context to the SAME internal ScopeParticipant
        // (root value / scope stack), which is mutated by every Transform call -- confirmed to
        // race under concurrent use (see class-level remarks and the concurrency test below).
        var jmesPath = new JmesPath();
        JmesPathExpression parsed = jmesPath.Parse(expression);
        JmesPathArgument argument = data;
        JmesPathArgument result = parsed.Transform(argument);
        JToken? token = result.AsJToken();

        // JMESPath has no concept of "no match" distinct from JSON null: a missing path evaluates
        // to a JToken of JTokenType.Null rather than a real (C#) null reference. Normalize that to
        // null so callers see a clean no-match signal, mirroring JsonPathBinder's SelectToken
        // (which returns real null on no match). See the no-match-contract remarks above.
        if (token is null || token.Type == JTokenType.Null)
        {
            return null;
        }

        return token;
    }
}
