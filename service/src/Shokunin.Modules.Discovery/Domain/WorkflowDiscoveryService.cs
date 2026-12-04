using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Shokunin.Modules.Definitions.Contracts;
using Shokunin.SharedKernel;
using Shokunin.Workflows.Binding;
using Shokunin.Workflows.Loading;
using Shokunin.Workflows.Metadata;

namespace Shokunin.Modules.Discovery.Domain;

/// <summary>
/// Headless, in-process discovery port for registered workflows (catalog-persisted workflows plus
/// explicitly host-registered code workflows, excluding internal statechart plumbing workflows).
/// Registered as scoped by <see cref="DiscoveryModule"/> (matching <c>IDefinitionCatalog</c>).
/// </summary>
public interface IWorkflowDiscovery
{
    Task<WorkflowDiscoveryPage> ListWorkflows(WorkflowDiscoveryQuery? query = null, CancellationToken ct = default);

    Task<Result<WorkflowDetailDescriptor>> GetWorkflow(string id, int? version = null, CancellationToken ct = default);
}

/// <summary>
/// Singleton cache of immutable parsed workflow discovery snapshots keyed by
/// <c>(Id, CatalogVersion, ContentHash)</c> (safe under ADR-0031 catalog immutability).
/// </summary>
internal sealed class WorkflowDiscoveryMetadataCache
{
    private readonly ConcurrentDictionary<(string Id, int Version, string ContentHash), ParsedWorkflowSnapshot> _cache = new();

    public ParsedWorkflowSnapshot GetOrParse(string id, int catalogVersion, string contentHash, string text, string defaultLanguage) =>
        _cache.GetOrAdd(
            (id, catalogVersion, contentHash),
            static (_, state) => ParsedWorkflowSnapshot.Parse(state.Id, state.Text, state.DefaultLanguage),
            (Id: id, Text: text, DefaultLanguage: defaultLanguage));
}

internal sealed record ParsedWorkflowSnapshot(
    int DefinitionVersion,
    string DisplayName,
    string Description,
    string Category,
    IReadOnlyList<string> Tags,
    string InputLanguage,
    IReadOnlyList<WorkflowEmittedEventDescriptor> EmittedEvents,
    JsonObject? InputSchema,
    JsonObject? OutputSchema,
    IReadOnlyList<string> ReferencedStepTypes,
    int StepCount)
{
    private static readonly string[] BuiltInStepPropertyMarkers =
    [
        "foreach", "if", "while", "branches", "delay", "recur", "schedule", "waitFor", "publishEvent",
    ];

    public static ParsedWorkflowSnapshot Parse(string id, string text, string defaultLanguage)
    {
        try
        {
            if (JsonNode.Parse(text) is not JsonObject root)
            {
                return Fallback(id, defaultLanguage);
            }

            var definitionVersion = root["version"]?.GetValue<int?>() ?? 1;
            var inputLanguage = root["inputLanguage"]?.GetValue<string?>();
            if (string.IsNullOrWhiteSpace(inputLanguage))
            {
                inputLanguage = defaultLanguage;
            }

            var metaObj = root["metadata"] as JsonObject;
            var displayName = metaObj?["displayName"]?.GetValue<string?>();
            var description = metaObj?["description"]?.GetValue<string?>();
            var category = metaObj?["category"]?.GetValue<string?>();

            var tags = new List<string>();
            if (metaObj?["tags"] is JsonArray tagArray)
            {
                foreach (var node in tagArray)
                {
                    if (node is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s))
                    {
                        tags.Add(s);
                    }
                }
            }

            var emittedEvents = new List<WorkflowEmittedEventDescriptor>();
            if (metaObj?["emittedEvents"] is JsonArray eventsArray)
            {
                foreach (var node in eventsArray)
                {
                    if (node is not JsonObject evtObj)
                    {
                        continue;
                    }

                    var eventName = evtObj["event"]?.GetValue<string?>();
                    if (string.IsNullOrWhiteSpace(eventName))
                    {
                        continue;
                    }

                    emittedEvents.Add(new WorkflowEmittedEventDescriptor(
                        Event: eventName,
                        Description: evtObj["description"]?.GetValue<string?>(),
                        PayloadSchema: evtObj["payloadSchema"] is JsonObject ps ? (JsonObject)ps.DeepClone() : null));
                }
            }

            var inputSchema = metaObj?["inputSchema"] is JsonObject inSchema ? (JsonObject)inSchema.DeepClone() : null;
            var outputSchema = metaObj?["outputSchema"] is JsonObject outSchema ? (JsonObject)outSchema.DeepClone() : null;

            var referencedSteps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var stepCount = 0;
            if (root["steps"] is JsonArray stepsArray)
            {
                CollectSteps(stepsArray, referencedSteps, ref stepCount);
            }

            return new ParsedWorkflowSnapshot(
                DefinitionVersion: definitionVersion,
                DisplayName: string.IsNullOrWhiteSpace(displayName) ? id : displayName,
                Description: description ?? string.Empty,
                Category: string.IsNullOrWhiteSpace(category) ? "Uncategorized" : category,
                Tags: tags.ToArray(),
                InputLanguage: inputLanguage,
                EmittedEvents: emittedEvents.ToArray(),
                InputSchema: inputSchema,
                OutputSchema: outputSchema,
                ReferencedStepTypes: referencedSteps.OrderBy(s => s, StringComparer.OrdinalIgnoreCase).ToArray(),
                StepCount: stepCount);
        }
        catch (JsonException)
        {
            return Fallback(id, defaultLanguage);
        }
        catch (InvalidOperationException)
        {
            return Fallback(id, defaultLanguage);
        }
    }

    private static void CollectSteps(JsonArray steps, HashSet<string> referencedSteps, ref int stepCount)
    {
        foreach (var node in steps)
        {
            if (node is not JsonObject stepObj)
            {
                continue;
            }

            stepCount++;

            var isBuiltIn = false;
            foreach (var marker in BuiltInStepPropertyMarkers)
            {
                if (stepObj[marker] is not null)
                {
                    isBuiltIn = true;
                    break;
                }
            }

            if (!isBuiltIn)
            {
                var stepType = stepObj["stepType"]?.GetValue<string?>();
                if (!string.IsNullOrWhiteSpace(stepType))
                {
                    referencedSteps.Add(stepType);
                }
            }

            if (stepObj["do"] is JsonArray doSteps)
            {
                CollectSteps(doSteps, referencedSteps, ref stepCount);
            }

            if (stepObj["branches"] is JsonArray branches)
            {
                foreach (var branchNode in branches)
                {
                    if (branchNode is JsonArray branchSteps)
                    {
                        CollectSteps(branchSteps, referencedSteps, ref stepCount);
                    }
                }
            }
        }
    }

    private static ParsedWorkflowSnapshot Fallback(string id, string defaultLanguage) =>
        new(
            DefinitionVersion: 1,
            DisplayName: id,
            Description: string.Empty,
            Category: "Uncategorized",
            Tags: [],
            InputLanguage: defaultLanguage,
            EmittedEvents: [],
            InputSchema: null,
            OutputSchema: null,
            ReferencedStepTypes: [],
            StepCount: 0);
}

internal sealed class WorkflowDiscoveryService(
    IDefinitionCatalog catalog,
    ICodeWorkflowRegistry codeWorkflows,
    IStepTypeRegistry stepTypes,
    IBinderRegistry binderRegistry,
    WorkflowDiscoveryMetadataCache metadataCache) : IWorkflowDiscovery
{
    public const int DefaultLimit = 50;
    public const int MaxLimit = 200;
    private const int CatalogPageSize = 200;

    public async Task<WorkflowDiscoveryPage> ListWorkflows(
        WorkflowDiscoveryQuery? query = null,
        CancellationToken ct = default)
    {
        var effective = query ?? new WorkflowDiscoveryQuery();
        var limit = Math.Clamp(effective.Limit, 1, MaxLimit);

        var items = new List<WorkflowSummaryDescriptor>();

        if (effective.Source is null or WorkflowSource.Catalog)
        {
            await CollectCatalogWorkflowsAsync(effective.IncludeDeprecated, items, ct);
        }

        if (effective.Source is null or WorkflowSource.Code)
        {
            var existingIds = items.Select(w => w.Id).ToHashSet(StringComparer.Ordinal);
            CollectCodeWorkflows(items, existingIds);
        }

        IEnumerable<WorkflowSummaryDescriptor> filtered = items
            .Where(w => !CodeWorkflowRegistry.InternalWorkflowIds.Contains(w.Id));

        if (!string.IsNullOrWhiteSpace(effective.Category))
        {
            filtered = filtered.Where(w =>
                string.Equals(w.Category, effective.Category, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(effective.Tag))
        {
            filtered = filtered.Where(w =>
                w.Tags.Any(t => string.Equals(t, effective.Tag, StringComparison.OrdinalIgnoreCase)));
        }

        if (!string.IsNullOrWhiteSpace(effective.Search))
        {
            var term = effective.Search.Trim();
            filtered = filtered.Where(w =>
                w.Id.Contains(term, StringComparison.OrdinalIgnoreCase)
                || w.DisplayName.Contains(term, StringComparison.OrdinalIgnoreCase)
                || w.Description.Contains(term, StringComparison.OrdinalIgnoreCase));
        }

        var ordered = filtered
            .OrderBy(w => w.Id, StringComparer.Ordinal)
            .ThenBy(w => w.Source);

        IEnumerable<WorkflowSummaryDescriptor> paged = ordered;
        if (!string.IsNullOrWhiteSpace(effective.AfterId))
        {
            paged = paged.Where(w => string.CompareOrdinal(w.Id, effective.AfterId) > 0);
        }

        var taken = paged.Take(limit + 1).ToList();
        string? nextId = null;
        if (taken.Count > limit)
        {
            taken.RemoveAt(limit);
            nextId = taken[^1].Id;
        }

        return new WorkflowDiscoveryPage(taken, nextId);
    }

    public async Task<Result<WorkflowDetailDescriptor>> GetWorkflow(
        string id,
        int? version = null,
        CancellationToken ct = default)
    {
        var validatedId = ResourceId.Validate(id, "workflow id");
        if (!validatedId.IsSuccess)
        {
            return validatedId.Error!;
        }

        if (CodeWorkflowRegistry.InternalWorkflowIds.Contains(id))
        {
            return Error.NotFound($"workflow '{id}' not found.");
        }

        var detail = await catalog.ReadDetail(id, version, ct);
        if (detail is not null && string.Equals(detail.Kind, "Workflow", StringComparison.OrdinalIgnoreCase))
        {
            var snapshot = metadataCache.GetOrParse(
                detail.Id,
                detail.Version,
                detail.ContentHash,
                detail.Text,
                binderRegistry.DefaultLanguage);

            var missing = ComputeMissingSteps(snapshot.ReferencedStepTypes);

            return new WorkflowDetailDescriptor(
                Id: detail.Id,
                CatalogVersion: detail.Version,
                DefinitionVersion: snapshot.DefinitionVersion,
                Source: WorkflowSource.Catalog,
                Status: detail.Status,
                DisplayName: snapshot.DisplayName,
                Description: snapshot.Description,
                Category: snapshot.Category,
                Tags: snapshot.Tags,
                InputLanguage: snapshot.InputLanguage,
                EmittedEvents: snapshot.EmittedEvents,
                InputSchema: snapshot.InputSchema,
                OutputSchema: snapshot.OutputSchema,
                ReferencedStepTypes: snapshot.ReferencedStepTypes,
                MissingStepTypes: missing,
                StepCount: snapshot.StepCount,
                CreatedUtc: detail.CreatedUtc);
        }

        if (codeWorkflows.TryGet(id, version, out var codeReg) && codeReg is not null)
        {
            var referenced = codeReg.ReferencedStepTypes?.ToArray() ?? [];
            var missing = ComputeMissingSteps(referenced);

            return new WorkflowDetailDescriptor(
                Id: codeReg.Definition.Id,
                CatalogVersion: null,
                DefinitionVersion: codeReg.Definition.Version,
                Source: WorkflowSource.Code,
                Status: "Active",
                DisplayName: codeReg.Metadata.DisplayName,
                Description: codeReg.Metadata.Description,
                Category: codeReg.Metadata.Category,
                Tags: codeReg.Metadata.Tags?.ToArray() ?? [],
                InputLanguage: string.IsNullOrWhiteSpace(codeReg.InputLanguage)
                    ? binderRegistry.DefaultLanguage
                    : codeReg.InputLanguage,
                EmittedEvents: MapEmittedEvents(codeReg.Metadata.EmittedEvents),
                InputSchema: codeReg.Metadata.InputSchema,
                OutputSchema: codeReg.Metadata.OutputSchema,
                ReferencedStepTypes: referenced,
                MissingStepTypes: missing,
                StepCount: codeReg.Definition.Steps.Count,
                CreatedUtc: null);
        }

        return Error.NotFound(version is null
            ? $"workflow '{id}' not found."
            : $"workflow '{id}' version {version.Value} not found.");
    }

    private async Task CollectCatalogWorkflowsAsync(
        bool includeDeprecated,
        List<WorkflowSummaryDescriptor> target,
        CancellationToken ct)
    {
        CatalogKey? after = null;
        while (true)
        {
            var page = await catalog.List(
                new CatalogListQuery(
                    Kind: "Workflow",
                    IncludeDeprecated: includeDeprecated,
                    Name: null,
                    After: after,
                    Limit: CatalogPageSize),
                ct);

            foreach (var summary in page.Items)
            {
                if (CodeWorkflowRegistry.InternalWorkflowIds.Contains(summary.Id))
                {
                    continue;
                }

                var detail = await catalog.ReadDetail(summary.Id, summary.Version, ct);
                if (detail is null)
                {
                    continue;
                }

                var snapshot = metadataCache.GetOrParse(
                    detail.Id,
                    detail.Version,
                    detail.ContentHash,
                    detail.Text,
                    binderRegistry.DefaultLanguage);

                target.Add(new WorkflowSummaryDescriptor(
                    Id: detail.Id,
                    CatalogVersion: detail.Version,
                    DefinitionVersion: snapshot.DefinitionVersion,
                    Source: WorkflowSource.Catalog,
                    Status: detail.Status,
                    DisplayName: snapshot.DisplayName,
                    Description: snapshot.Description,
                    Category: snapshot.Category,
                    Tags: snapshot.Tags,
                    InputLanguage: snapshot.InputLanguage,
                    EmittedEvents: snapshot.EmittedEvents,
                    ReferencedStepTypes: snapshot.ReferencedStepTypes,
                    MissingStepTypes: ComputeMissingSteps(snapshot.ReferencedStepTypes),
                    StepCount: snapshot.StepCount,
                    CreatedUtc: detail.CreatedUtc));
            }

            if (page.Next is null || page.Items.Count == 0)
            {
                break;
            }

            after = page.Next;
        }
    }

    private void CollectCodeWorkflows(List<WorkflowSummaryDescriptor> target, HashSet<string> existingIds)
    {
        // Latest version per code-registered workflow id, matching catalog listing semantics.
        var latestPerId = codeWorkflows.GetAll()
            .GroupBy(r => r.Definition.Id, StringComparer.Ordinal)
            .Select(g => g.OrderByDescending(r => r.Definition.Version).First());

        foreach (var reg in latestPerId)
        {
            if (existingIds.Contains(reg.Definition.Id))
            {
                continue;
            }

            var referenced = reg.ReferencedStepTypes?.ToArray() ?? [];
            target.Add(new WorkflowSummaryDescriptor(
                Id: reg.Definition.Id,
                CatalogVersion: null,
                DefinitionVersion: reg.Definition.Version,
                Source: WorkflowSource.Code,
                Status: "Active",
                DisplayName: reg.Metadata.DisplayName,
                Description: reg.Metadata.Description,
                Category: reg.Metadata.Category,
                Tags: reg.Metadata.Tags?.ToArray() ?? [],
                InputLanguage: string.IsNullOrWhiteSpace(reg.InputLanguage)
                    ? binderRegistry.DefaultLanguage
                    : reg.InputLanguage,
                EmittedEvents: MapEmittedEvents(reg.Metadata.EmittedEvents),
                ReferencedStepTypes: referenced,
                MissingStepTypes: ComputeMissingSteps(referenced),
                StepCount: reg.Definition.Steps.Count,
                CreatedUtc: null));
        }
    }

    private IReadOnlyList<string> ComputeMissingSteps(IReadOnlyList<string> referencedStepTypes) =>
        referencedStepTypes
            .Where(name => !stepTypes.TryGetRegistration(name, out _))
            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
            .ToArray();

    private static IReadOnlyList<WorkflowEmittedEventDescriptor> MapEmittedEvents(
        List<WorkflowEmittedEventMetadata>? events)
    {
        if (events is null || events.Count == 0)
        {
            return [];
        }

        return events
            .Select(e => new WorkflowEmittedEventDescriptor(e.Event, e.Description, e.PayloadSchema))
            .ToArray();
    }
}
