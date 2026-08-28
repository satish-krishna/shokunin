---
name: create-endpoint
description: Use when adding an HTTP endpoint to a module in the Shokunin service. Scaffolds a FastEndpoints endpoint in the module's Transport layer, deriving from ResultEndpoint so the Result envelope maps to an HTTP status in one place, on a versioned route, with an integration test.
---

# Create an endpoint

Read `docs/adr/0027-request-pipeline.md` first. Three of the rules below are compiler errors, not conventions.

## Steps

1. Confirm the target module and the service or store the endpoint calls. Modules live at `service/src/Shokunin.Modules.<Module>/`.
2. Create the endpoint in `service/src/Shokunin.Modules.<Module>/Transport/`, with its request and response records in the same file. Derive from `ResultEndpoint<TRequest, TResponse>`. Analyzer rule `SK0001` fails the build on an endpoint that derives straight from FastEndpoints' `Endpoint<,>`.
3. Declare the full versioned route: `Get("/v1/things/{id}")`. There is no global route prefix, deliberately, so that one endpoint can move to `/v2/` alone. Analyzer rule `SK0003` fails the build on a route without a `/v{n}/` segment, and on a route that is not a string literal.
4. Add `Policies(Shokunin.SharedKernel.Scopes.X)`, naming the scope this endpoint requires. `Shokunin.SharedKernel.Scopes` (`service/src/Shokunin.SharedKernel/Scopes.cs`) is the full list: `DefinitionsRead`, `DefinitionsPublish`, `EntitiesRead`, `EntitiesWrite`, `CommandsSubmit`, `CommandsRead`. Default is deny — a request without a valid bearer token carrying this scope never reaches the handler. `AllowAnonymous()` is an explicit exception, not a starting point: use it only for an endpoint that must genuinely be reachable without a token (a liveness probe, for example), and say why in a comment next to the call. Analyzer rule `SK0009` fails the build when an endpoint declares neither `Policies(...)` nor `AllowAnonymous()` anywhere in its own type or an inherited `Configure()` — it cannot tell you which scope is *correct*, only that you declared one, so get the scope right in review, not just present.
5. Never write a status code or an `if` for an expected failure in the handler. Return a `Result<T>` and let `SendResultAsync` map it: `Error.NotFound` becomes 404, `Error.Validation` 400, `Error.Conflict` 409.
6. Make the response a wire type, distinct from the domain or engine type. Never return `EntityInstance`, and never a `JObject` serialized to a string — a caller should not parse a field twice. If a field is a `JsonElement?` sourced from a Newtonsoft `JObject`, bridge it once at the boundary the way `GetInstanceStatusEndpoint.ToJsonElement` does.
7. For shape validation, add a `Validator<TRequest>` beside the request. For a business rule, return a modeled `Error` from the service instead.
8. If the endpoint records who acted, read it from `ICurrentUser.Actor`. Never accept an actor from the request body.
9. Add an integration test in `service/tests/Shokunin.IntegrationTests/`, driven through `SkeletonAppFactory`. Every production endpoint now requires authentication, so the test class needs `[Collection(KeycloakCollection.Name)]` and a constructor taking `KeycloakFixture keycloak`; construct `SkeletonAppFactory` with `Authority = keycloak.Authority`, and get an authenticated client with `_factory.CreateAuthenticatedClient(await keycloak.ServiceTokenAsync(Shokunin.SharedKernel.Scopes.X))` (or `Scopes.All` for a test that is not itself about authorization). `DefinitionEndpointTests` is a working example of this shape end to end. A host built with no `Authority` configured throws `Security:Authority is not configured` at startup — that is the failure you get if you skip this and drive `SkeletonAppFactory` bare. Read `SkeletonAppFactory`'s remarks too: configuration reaches the host through process environment variables set before `CreateClient()`, because `Program.cs` reads config eagerly before `Build()`, and only one factory may be fully initialized at a time — `xunit.runner.json` is what makes that hold across the test project.

## A parameterless request needs an extra step

`FastEndpoints.Swagger` throws `NotSupportedException` when building the OpenAPI document for a request DTO with zero public properties — this hits every parameterless `GET`. Add `Options(x => x.ExcludeFromDescription())` inside `Configure()` for that endpoint. Do not reach for `Description(b => b.ExcludeFromDescription())` — that is a minimal-API `RouteHandlerBuilder` extension method and is the wrong surface here; it does not apply to a FastEndpoints class endpoint and will not compile against one the way you expect.

## The shape it emits

```csharp
public sealed class GetThingRequest
{
    public string Id { get; set; } = "";
}

public sealed class ThingResponse
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
}

internal sealed class GetThingEndpoint(IThingStore things)
    : ResultEndpoint<GetThingRequest, ThingResponse>
{
    public override void Configure()
    {
        Get("/v1/things/{id}");
        Policies(Shokunin.SharedKernel.Scopes.EntitiesRead);
    }

    public override async Task HandleAsync(GetThingRequest req, CancellationToken ct)
    {
        var result = await things.Get(req.Id, ct);
        await SendResultAsync(result, t => t.ToResponse(), ct);
    }
}
```

## Finally

Run `dotnet test Shokunin.sln -maxcpucount:1`. The `-maxcpucount:1` is required, not optional.

Then `docker compose up -d && bun run codegen`, and commit the regenerated `tools/codegen/openapi.json` and `clients/typescript/`. CI's `codegen-drift` job fails the pull request if the committed client has drifted from the API.
