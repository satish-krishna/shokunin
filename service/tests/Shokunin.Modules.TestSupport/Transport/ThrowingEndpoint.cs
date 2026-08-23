using System;
using System.Threading;
using System.Threading.Tasks;
using FastEndpoints;
using Shokunin.Web;

namespace Shokunin.Modules.TestSupport.Transport;

public sealed class ThrowRequest
{
    // FastEndpoints.Swagger's operation processor rejects a request DTO with no publicly
    // accessible properties (NotSupportedException while generating the document). This DTO
    // carries no real request data -- the endpoint always throws -- so the property exists only
    // to satisfy that requirement. .claude/skills/create-endpoint/SKILL.md tells readers to
    // prefer Options(x => x.ExcludeFromDescription()) over this pattern; it is kept here, with
    // this note, so the worked example does not silently teach the pattern the skill warns against.
    public string? Unused { get; set; }
}

public sealed class ThrowResponse
{
    public string Never { get; set; } = "";
}

/// <summary>Proves the unhandled-exception path returns one ProblemDetails shape and leaks nothing.
/// There is no production endpoint that can be made to throw on demand, and a pipeline guarantee
/// asserted only in a unit test is a guarantee about a mock.</summary>
internal sealed class ThrowingEndpoint : ResultEndpoint<ThrowRequest, ThrowResponse>
{
    public override void Configure()
    {
        Get("/v1/__test/throw");
        AllowAnonymous();
    }

    public override Task HandleAsync(ThrowRequest req, CancellationToken ct) =>
        throw new InvalidOperationException("deliberate test failure");
}
