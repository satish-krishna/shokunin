using System;
using System.Collections.Generic;
using Shokunin.Statecharts.Runtime;

namespace Shokunin.Modules.Definitions.Domain;

/// <summary>A publish request as the domain sees it. CreatedBy is supplied by the caller of the port
/// from ICurrentUser.Actor, never read from a request body: an unattributed publish is better than
/// one attributed to whatever the body claimed.</summary>
public sealed record DefinitionDraft(string Id, DefinitionKind Kind, string Text, string? CreatedBy);

/// <summary>One stored version, in full. Text is the raw JSON verbatim — these are the bytes Slice 2
/// replays for an entity pinned to this version, so nothing normalizes or reformats them.</summary>
public sealed record DefinitionRecord(
    string Id,
    int Version,
    DefinitionKind Kind,
    string Text,
    string ContentHash,
    DefinitionStatus Status,
    DateTime CreatedUtc,
    string? CreatedBy);

/// <summary>A listing row: everything in DefinitionRecord except the text, which no listing needs and
/// every listing would be dominated by.</summary>
public sealed record DefinitionSummary(
    string Id,
    int Version,
    DefinitionKind Kind,
    string ContentHash,
    DefinitionStatus Status,
    DateTime CreatedUtc,
    string? CreatedBy);

/// <summary>Which field a listing is ordered by. The tiebreak is ALWAYS Id, whichever is chosen.</summary>
public enum DefinitionSort
{
    CreatedUtc,
    Id
}

/// <summary>One position in the total order a listing walks: the sort field's value plus the Id
/// tiebreak. Composite for the same reason EntityKey is — two definitions published in the same tick
/// are ordinary, and a single-field cursor drops tied rows across a page boundary.</summary>
public sealed record DefinitionKey(DateTime CreatedUtc, string Id);

/// <summary>Listing filters and paging. Name is a case-insensitive substring match over the id,
/// ASCII only by documented contract — see the slice design's "Known limits".</summary>
public sealed record DefinitionQuery(
    DefinitionKind? Kind,
    bool IncludeDeprecated,
    string? Name,
    DefinitionSort Sort,
    SortOrder Order,
    DefinitionKey? After,
    int Limit);

/// <summary>One page of listing rows. Next is null when this is the final page.</summary>
public sealed record DefinitionPage(IReadOnlyList<DefinitionSummary> Items, DefinitionKey? Next);

/// <summary>What a publish did. Created distinguishes "minted version N" from "your content already
/// was version N", which the two calls cannot otherwise tell apart — a content-hash match returns a
/// perfectly ordinary record. The HTTP surface needs it to choose 201 over 200, and the alternative is
/// an extra read on the publish path to reconstruct a fact the store already knew.</summary>
public sealed record PublishOutcome(DefinitionRecord Record, bool Created);
