using System;
using System.Collections.Generic;
using System.Linq;
using Shokunin.SharedKernel;
using Shokunin.Workflows.Loading;
using Shokunin.Workflows.Metadata;
using Shokunin.Workflows.Schemas;

namespace Shokunin.Modules.Discovery.Domain;

/// <summary>
/// Headless, in-process discovery port for the unified workflow step palette (all host-registered
/// steps plus all 9 built-in workflow shapes). Registered as a singleton by <see cref="DiscoveryModule"/>.
/// </summary>
public interface IStepDiscovery
{
    IReadOnlyList<StepDescriptor> ListSteps(StepDiscoveryQuery? query = null);

    Result<StepDescriptor> GetStep(string logicalName);
}

public sealed class StepDiscoveryService : IStepDiscovery
{
    private readonly Lazy<(IReadOnlyList<StepDescriptor> All, Dictionary<string, StepDescriptor> ByName)> _cache;

    public StepDiscoveryService(
        IStepTypeRegistry stepTypeRegistry,
        IStepSchemaProvider schemaProvider,
        IBuiltInStepShapeCatalog builtInShapes)
    {
        ArgumentNullException.ThrowIfNull(stepTypeRegistry);
        ArgumentNullException.ThrowIfNull(schemaProvider);
        ArgumentNullException.ThrowIfNull(builtInShapes);

        _cache = new Lazy<(IReadOnlyList<StepDescriptor>, Dictionary<string, StepDescriptor>)>(
            () => BuildCache(stepTypeRegistry, schemaProvider, builtInShapes));
    }

    public IReadOnlyList<StepDescriptor> ListSteps(StepDiscoveryQuery? query = null)
    {
        var effective = query ?? new StepDiscoveryQuery();
        IEnumerable<StepDescriptor> items = _cache.Value.All;

        if (!effective.IncludeDeprecated)
        {
            items = items.Where(s => !s.Deprecated);
        }

        if (effective.Kind is not null)
        {
            items = items.Where(s => s.Kind == effective.Kind.Value);
        }

        if (!string.IsNullOrWhiteSpace(effective.Category))
        {
            items = items.Where(s => string.Equals(s.Category, effective.Category, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(effective.Tag))
        {
            items = items.Where(s => s.Tags.Any(t => string.Equals(t, effective.Tag, StringComparison.OrdinalIgnoreCase)));
        }

        if (!string.IsNullOrWhiteSpace(effective.Search))
        {
            var term = effective.Search.Trim();
            items = items.Where(s =>
                s.LogicalName.Contains(term, StringComparison.OrdinalIgnoreCase)
                || s.DisplayName.Contains(term, StringComparison.OrdinalIgnoreCase)
                || s.Description.Contains(term, StringComparison.OrdinalIgnoreCase));
        }

        if (!effective.IncludeSchemas)
        {
            return items.Select(StripSchemas).ToArray();
        }

        return items.ToArray();
    }

    public Result<StepDescriptor> GetStep(string logicalName)
    {
        if (string.IsNullOrWhiteSpace(logicalName))
        {
            return Error.Validation("step logicalName is required.");
        }

        if (_cache.Value.ByName.TryGetValue(logicalName, out var descriptor))
        {
            return descriptor;
        }

        return Error.NotFound($"workflow step '{logicalName}' not found.");
    }

    private static (IReadOnlyList<StepDescriptor>, Dictionary<string, StepDescriptor>) BuildCache(
        IStepTypeRegistry stepTypeRegistry,
        IStepSchemaProvider schemaProvider,
        IBuiltInStepShapeCatalog builtInShapes)
    {
        var descriptors = new List<StepDescriptor>();
        var byName = new Dictionary<string, StepDescriptor>(StringComparer.OrdinalIgnoreCase);

        foreach (var reg in stepTypeRegistry.GetAll())
        {
            var schema = reg.IsSchemaStep ? schemaProvider.GetSchema(reg.StepType) : null;
            var meta = reg.Metadata;

            var descriptor = new StepDescriptor(
                LogicalName: reg.LogicalName,
                Kind: reg.IsSchemaStep ? StepKind.SchemaStep : StepKind.CustomStep,
                DisplayName: meta.DisplayName,
                Description: meta.Description,
                Category: meta.Category,
                Tags: meta.Tags?.ToArray() ?? [],
                Version: meta.Version,
                Icon: meta.Icon,
                DocumentationUrl: meta.DocumentationUrl,
                Deprecated: meta.Deprecated,
                DeprecationReason: meta.DeprecationReason,
                Capabilities: new StepCapabilities(
                    IsContainer: false,
                    AllowsBodyWriteBack: false,
                    SupportsInputPath: reg.IsSchemaStep,
                    SupportsOutputPath: reg.IsSchemaStep,
                    SupportsNext: true,
                    SupportsOutcomes: reg.IsSchemaStep,
                    SupportsOnError: true),
                InputSchema: schema?.Input,
                OutputSchema: schema?.Output,
                ConfigSchema: null,
                OutputEnumFields: schema?.ExtractOutputEnumFields() ?? [],
                DefaultOutcomePath: meta.DefaultOutcomePath,
                Extensions: meta.Extensions is null
                    ? new Dictionary<string, string>()
                    : new Dictionary<string, string>(meta.Extensions));

            descriptors.Add(descriptor);
            byName[descriptor.LogicalName] = descriptor;
        }

        foreach (var shape in builtInShapes.GetAll())
        {
            var descriptor = new StepDescriptor(
                LogicalName: shape.ShapeKey,
                Kind: StepKind.BuiltIn,
                DisplayName: shape.DisplayName,
                Description: shape.Description,
                Category: shape.Category,
                Tags: shape.Tags,
                Version: shape.Version,
                Icon: shape.Icon,
                DocumentationUrl: null,
                Deprecated: false,
                DeprecationReason: null,
                Capabilities: new StepCapabilities(
                    IsContainer: shape.IsContainer,
                    AllowsBodyWriteBack: shape.AllowsBodyWriteBack,
                    SupportsInputPath: false,
                    SupportsOutputPath: shape.SupportsOutputPath,
                    SupportsNext: shape.SupportsNext,
                    SupportsOutcomes: shape.SupportsOutcomes,
                    SupportsOnError: shape.SupportsOnError),
                InputSchema: null,
                OutputSchema: null,
                ConfigSchema: shape.ConfigSchema,
                OutputEnumFields: [],
                DefaultOutcomePath: null,
                Extensions: new Dictionary<string, string>());

            descriptors.Add(descriptor);
            byName[descriptor.LogicalName] = descriptor;
        }

        var ordered = descriptors
            .OrderBy(d => d.LogicalName, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return (ordered, byName);
    }

    private static StepDescriptor StripSchemas(StepDescriptor descriptor) =>
        descriptor with
        {
            InputSchema = null,
            OutputSchema = null,
            ConfigSchema = null,
        };
}
