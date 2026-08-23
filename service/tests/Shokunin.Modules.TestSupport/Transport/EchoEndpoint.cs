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

    /// <summary>Populated from ICurrentUser in Task 6; null until then.</summary>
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

internal sealed class EchoEndpoint : ResultEndpoint<EchoRequest, EchoResponse>
{
    public override void Configure()
    {
        Post("/v1/__test/echo");
        AllowAnonymous();
    }

    public override async Task HandleAsync(EchoRequest req, CancellationToken ct)
    {
        Result<EchoResponse> result = new EchoResponse { Name = req.Name };
        await SendResultAsync(result, r => r, ct);
    }
}
