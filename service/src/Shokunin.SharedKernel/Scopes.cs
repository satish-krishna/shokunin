namespace Shokunin.SharedKernel;

/// <summary>
/// Every scope the service recognises, in one place. Each is also the name of the authorization
/// policy registered for it, so an endpoint's Policies(...) argument and the token's scope string
/// are the same value and cannot drift apart. Lives in SharedKernel, not Shokunin.Host.Security,
/// because every module's Transport layer references it from Configure() -- a module cannot
/// reference Shokunin.Host without an illegal circular assembly reference, since Shokunin.Host
/// already references every module for DI wiring.
/// </summary>
public static class Scopes
{
    public const string DefinitionsRead = "definitions:read";
    public const string DefinitionsPublish = "definitions:publish";
    public const string EntitiesRead = "entities:read";
    public const string EntitiesWrite = "entities:write";
    public const string CommandsSubmit = "commands:submit";
    public const string CommandsRead = "commands:read";

    public static readonly string[] All =
    [
        DefinitionsRead, DefinitionsPublish, EntitiesRead, EntitiesWrite, CommandsSubmit, CommandsRead,
    ];
}
