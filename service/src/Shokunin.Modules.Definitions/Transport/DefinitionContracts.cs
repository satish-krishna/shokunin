using System;
using Shokunin.Modules.Definitions.Domain;

namespace Shokunin.Modules.Definitions.Transport;

/// <summary>
/// The catalog's wire shapes.
/// </summary>
/// <remarks>
/// Text is a string, not a JsonElement. A schema for JsonElement? carries no "type" keyword, so the
/// generated TypeScript client types such a field as "void | null" — a known, tracked defect on
/// GetInstanceStatusEndpoint. It does not apply here, and not by luck: the catalog stores raw text
/// verbatim, because those are the bytes an entity pinned to this version replays for its whole life.
/// Parsing and re-serializing it on the way out would change the bytes.
/// </remarks>
public sealed class PublishDefinitionRequest
{
    public string Id { get; set; } = "";

    /// <summary>"Workflow" or "Statechart", parsed case-insensitively. A string rather than the enum so
    /// an unknown value is a 400 the endpoint words itself, not a model-binding failure.</summary>
    public string Kind { get; set; } = "";

    public string Text { get; set; } = "";
}

public sealed class DefinitionResponse
{
    public string Id { get; set; } = "";
    public int Version { get; set; }
    public string Kind { get; set; } = "";
    public string Text { get; set; } = "";
    public string ContentHash { get; set; } = "";
    public string Status { get; set; } = "";
    public DateTime CreatedUtc { get; set; }
    public string? CreatedBy { get; set; }

    public static DefinitionResponse From(DefinitionRecord r) => new()
    {
        Id = r.Id,
        Version = r.Version,
        Kind = r.Kind.ToString(),
        Text = r.Text,
        ContentHash = r.ContentHash,
        Status = r.Status.ToString(),
        CreatedUtc = r.CreatedUtc,
        CreatedBy = r.CreatedBy,
    };
}

public sealed class DefinitionSummaryResponse
{
    public string Id { get; set; } = "";
    public int Version { get; set; }
    public string Kind { get; set; } = "";
    public string ContentHash { get; set; } = "";
    public string Status { get; set; } = "";
    public DateTime CreatedUtc { get; set; }
    public string? CreatedBy { get; set; }

    public static DefinitionSummaryResponse From(DefinitionSummary s) => new()
    {
        Id = s.Id,
        Version = s.Version,
        Kind = s.Kind.ToString(),
        ContentHash = s.ContentHash,
        Status = s.Status.ToString(),
        CreatedUtc = s.CreatedUtc,
        CreatedBy = s.CreatedBy,
    };
}

/// <summary>Multiple public properties, so FastEndpoints.Swagger builds a schema for it (Issue #24's
/// NotSupportedException needs a request DTO with ZERO public properties, and this one always had
/// more than zero). Cursor, Sort, Order and Limit follow the same idiom ListEntitiesRequest already
/// established, rather than inventing a second paging shape for this catalog.</summary>
public sealed class ListDefinitionsRequest
{
    /// <summary>Bound from the "type" query parameter for the caller, named Kind internally so it never
    /// reads as System.Type. Null means every kind.</summary>
    [FastEndpoints.BindFrom("type")]
    public string? Kind { get; set; }

    /// <summary>Nullable so the generated spec renders it optional. A non-nullable bool is emitted as
    /// required:true even though the endpoint defaults it happily, which tells every generated client
    /// that a plain list call must send a value it does not have to send. Null means false.</summary>
    public bool? IncludeDeprecated { get; set; }

    /// <summary>Case-insensitive substring match over the id. Null means no filter.</summary>
    public string? Name { get; set; }

    /// <summary>"createdUtc" or "id", parsed case-insensitively. Null means "createdUtc".</summary>
    public string? Sort { get; set; }

    /// <summary>"asc" or "desc", parsed case-insensitively. Null means the direction that matches
    /// Sort's default.</summary>
    public string? Order { get; set; }

    public string? Cursor { get; set; }

    public int? Limit { get; set; }
}

/// <summary>Wrapped in an object rather than returned as a bare array: a top-level array has nowhere to
/// grow a paging cursor, and changing the envelope later is a breaking change where adding a field to
/// one is not.</summary>
public sealed class ListDefinitionsResponse
{
    public DefinitionSummaryResponse[] Definitions { get; set; } = [];

    public string? NextCursor { get; set; }
}

public sealed class GetDefinitionRequest
{
    public string Id { get; set; } = "";
}

public sealed class GetDefinitionVersionRequest
{
    public string Id { get; set; } = "";
    public int Version { get; set; }
}

public sealed class DeprecateDefinitionRequest
{
    public string Id { get; set; } = "";
    public int Version { get; set; }
}

public sealed class DeprecateDefinitionResponse
{
    public string Id { get; set; } = "";
    public int Version { get; set; }
    public string Status { get; set; } = "";
}
