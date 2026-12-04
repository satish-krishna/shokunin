using System;
using System.Collections.Generic;
using System.Linq;

namespace Shokunin.Workflows.Binding;

/// <summary>
/// Default <see cref="IBinderRegistry"/> implementation: a name-keyed strategy table of
/// <see cref="IPathBinder"/>s, constructed with its map up front so it can be registered as a
/// singleton in DI (e.g. <c>services.AddSingleton&lt;IBinderRegistry&gt;(new BinderRegistry(...))</c>)
/// rather than resolved lazily from a static default. Seeded, at minimum, with <c>"jsonpath"</c>
/// (the default) and <c>"jmespath"</c>; extensible via <see cref="Register"/> or the constructor's
/// <paramref name="additionalBinders"/>-equivalent parameter, WITHOUT modifying this class.
/// Deliberately has NO <c>"linq"</c> entry.
/// </summary>
public class BinderRegistry : IBinderRegistry
{
    /// <summary>The language name resolved when a workflow declares no binding language at all.</summary>
    public const string DefaultLanguage = "jsonpath";

    private readonly Dictionary<string, IPathBinder> _binders =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Constructs a registry seeded with the built-in binders (JSONPath, JMESPath), optionally
    /// merging in additional name-&gt;binder registrations supplied by the caller (app-level
    /// composition root). This is how a real engine extends the registry with a third binder
    /// without touching this class's source, and how a DI composition root builds the singleton
    /// instance to register.
    /// </summary>
    public BinderRegistry(IEnumerable<KeyValuePair<string, IPathBinder>>? additionalBinders = null)
    {
        _binders[DefaultLanguage] = new JsonPathBinder();
        _binders["jmespath"] = new JmesPathBinder();

        if (additionalBinders is not null)
        {
            foreach (var (name, binder) in additionalBinders)
            {
                Register(name, binder);
            }
        }
    }

    /// <summary>
    /// Registers (or replaces) the binder for <paramref name="languageName"/>. Case-insensitive.
    /// Lets callers extend the registry after construction, e.g. to register a new binding
    /// language without modifying this class.
    /// </summary>
    public void Register(string languageName, IPathBinder binder)
    {
        if (string.IsNullOrWhiteSpace(languageName))
        {
            throw new ArgumentException("Binding language name must not be null or empty.", nameof(languageName));
        }

        ArgumentNullException.ThrowIfNull(binder);

        _binders[languageName] = binder;
    }

    /// <inheritdoc />
    string IBinderRegistry.DefaultLanguage => DefaultLanguage;

    /// <inheritdoc />
    public IReadOnlyCollection<string> GetRegisteredLanguages() =>
        _binders.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToArray();

    /// <inheritdoc />
    public IPathBinder Resolve(string? languageName)
    {
        var effectiveName = string.IsNullOrEmpty(languageName) ? DefaultLanguage : languageName;

        if (_binders.TryGetValue(effectiveName, out var binder))
        {
            return binder;
        }

        var known = string.Join(", ", _binders.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase));
        throw new InvalidOperationException(
            $"Unknown binding language '{languageName}'. No IPathBinder is registered for it. " +
            $"Registered languages: {known}.");
    }
}
