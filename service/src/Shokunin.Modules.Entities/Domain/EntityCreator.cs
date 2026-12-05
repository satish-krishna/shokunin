using System;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Shokunin.Modules.Definitions.Contracts;
using Shokunin.SharedKernel;
using Shokunin.Statecharts.Definition;
using Shokunin.Statecharts.Durable;
using Shokunin.Statecharts.Runtime;

namespace Shokunin.Modules.Entities.Domain;

public sealed record CreateEntityCommand(
    string? Id,
    string DefinitionId,
    int? Version,
    JsonObject Data,
    string? ParentId = null);

/// <summary>Resolves the pinned definition, guards the id, and creates the entity through the durable
/// dispatcher. Every expected failure is a modeled Error, never an exception reaching transport.</summary>
public sealed class EntityCreator(
    IDefinitionCatalog catalog,
    StatechartCatalog statecharts,
    IStatechartDispatcher dispatcher,
    IEntityStore entities)
{
    public async Task<Result<EntityInstance>> Create(CreateEntityCommand command, CancellationToken ct)
    {
        var id = EntityId.Validate(command.Id);
        if (!id.IsSuccess) return id.Error!;

        string? validatedParentId = null;
        if (command.ParentId is not null)
        {
            var parentId = EntityId.Validate(command.ParentId);
            if (!parentId.IsSuccess) return parentId.Error!;

            if (string.Equals(parentId.Value, id.Value, StringComparison.Ordinal))
            {
                return Error.Validation($"Entity '{id.Value}' cannot be its own parent.");
            }

            if (entities.Load(parentId.Value!) is null)
            {
                return Error.NotFound($"Parent entity '{parentId.Value}' was not found.");
            }

            validatedParentId = parentId.Value;
        }

        var entry = await catalog.Read(command.DefinitionId, command.Version, ct);
        if (entry is null)
        {
            return Error.NotFound(command.Version is { } v
                ? $"Definition '{command.DefinitionId}' version {v} was not found."
                : $"Definition '{command.DefinitionId}' was not found, or every version of it is deprecated.");
        }

        if (!string.Equals(entry.Kind, "Statechart", StringComparison.OrdinalIgnoreCase))
        {
            return Error.Validation(
                $"Definition '{entry.Id}' is a {entry.Kind}, and only a Statechart can back an entity.");
        }

        try
        {
            // Resolve BEFORE creating, so an uncompilable definition is a 400 rather than a created
            // entity that can never transition. The catalog caches, so the dispatcher's own resolve
            // below costs nothing.
            await statecharts.Get(entry.Id, entry.Version, ct);
            await dispatcher.Create(id.Value!, entry.Id, entry.Version, command.Data, validatedParentId);
        }
        catch (StatechartLoadException ex)
        {
            return Error.Validation(ex.Message);
        }
        catch (DataValidationException ex)
        {
            return Error.Validation(ex.Message);
        }
        catch (ConcurrencyException)
        {
            return Error.Conflict($"Entity '{id.Value}' already exists.");
        }

        // Modeled, not asserted away. The create above succeeded, so a null here means the entity was
        // written and then could not be read back -- unreachable through any path this class knows of,
        // but a bare null-forgiving operator would convert it into a Success carrying null and then
        // into a NullReferenceException inside EntityResponse.From, at transport, as a 500 with nothing
        // in it. This class's contract is that every expected failure is a modeled Error; an
        // unexplained one has to be modeled too, or the contract is only true of the failures someone
        // remembered.
        var created = entities.Load(id.Value!);
        if (created is null)
        {
            return Error.Unexpected(
                "entity_not_readable_after_create",
                $"Entity '{id.Value}' was created against definition '{entry.Id}' version {entry.Version} "
                + "but could not be read back immediately afterward.");
        }

        return created;
    }
}
