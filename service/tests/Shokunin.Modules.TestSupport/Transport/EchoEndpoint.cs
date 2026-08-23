using System.Threading;
using System.Threading.Tasks;
using FastEndpoints;
using FluentValidation;
using Shokunin.SharedKernel;
using Shokunin.Web;

namespace Shokunin.Modules.TestSupport.Transport;

public sealed class EchoRequest
{
    public string Name { get; set; } = "";
}

public sealed class EchoResponse
{
    public string Name { get; set; } = "";

    /// <summary>Populated from ICurrentUser.Actor. Null until the caller is attributed, e.g. by the
    /// development actor header or, later, real authentication.</summary>
    public string? Actor { get; set; }
}

/// <summary>Carries a validator so the 400 path has something to reject, and echoes the resolved
/// actor so the ICurrentUser seam is observable over HTTP rather than only through DI.</summary>
internal sealed class EchoValidator : Validator<EchoRequest>
{
    public EchoValidator()
    {
        RuleFor(x => x.Name).NotEmpty();
    }
}

internal sealed class EchoEndpoint(ICurrentUser currentUser) : ResultEndpoint<EchoRequest, EchoResponse>
{
    public override void Configure()
    {
        Post("/v1/__test/echo");
        AllowAnonymous();
    }

    public override async Task HandleAsync(EchoRequest req, CancellationToken ct)
    {
        Result<EchoResponse> result = new EchoResponse { Name = req.Name, Actor = currentUser.Actor };
        await SendResultAsync(result, r => r, ct);
    }
}
