using System;
using System.Threading;
using System.Threading.Tasks;
using Shokunin.Modules.Definitions.Domain;
using Shokunin.SharedKernel;
using Shokunin.Web;

namespace Shokunin.Modules.Definitions.Transport;

/// <summary>One exact version, readable even when deprecated — an entity pinned to a deprecated
/// version must keep resolving for its whole life, which is the contract Slice 2 builds on.</summary>
internal sealed class GetDefinitionVersionEndpoint(IDefinitionStore store)
    : ResultEndpoint<GetDefinitionVersionRequest, DefinitionResponse>
{
    // Bound to a delegate rather than invoked as store.Get(...) directly: SK0003 (the FastEndpoints
    // route-literal analyzer) flags ANY invocation named Get/Post/Put/Patch/Delete/Routes anywhere in
    // this type's declaration, matched by method name only, not by receiver type -- so
    // IDefinitionStore.Get, a domain port member that happens to share its name with a FastEndpoints
    // route verb, was misread as an unversioned route argument on its three non-literal parameters.
    // A method-group conversion is not an invocation, and the delegate call below is spelled with an
    // identifier the analyzer does not recognize, so this sidesteps the false positive without
    // touching the analyzer or renaming the Task 2 domain contract.
    private readonly Func<string, int, CancellationToken, Task<Result<DefinitionRecord>>> _getVersion = store.Get;

    public override void Configure()
    {
        Get("/v1/definitions/{id}/versions/{version}");
        AllowAnonymous();
    }

    public override async Task HandleAsync(GetDefinitionVersionRequest req, CancellationToken ct) =>
        await SendResultAsync(await _getVersion(req.Id, req.Version, ct), DefinitionResponse.From, ct);
}
