using System;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Shokunin.SharedKernel;
using Shokunin.Web;
using WorkflowCore.Interface;
using WorkflowCore.Models;

namespace Shokunin.Modules.Workflows.Transport;

public sealed class GetInstanceRequest
{
    public string Id { get; set; } = "";
}

public sealed class InstanceStatusResponse
{
    public string InstanceId { get; set; } = "";
    public string Status { get; set; } = "";

    /// <summary>The instance's workflow data as JSON, not as a string containing JSON. A caller
    /// should not have to parse a field twice, and a stringified payload is invisible to the
    /// generated client's types.</summary>
    public JsonElement? Data { get; set; }
}

internal sealed class GetInstanceStatusEndpoint(IPersistenceProvider persistence)
    : ResultEndpoint<GetInstanceRequest, InstanceStatusResponse>
{
    public override void Configure()
    {
        Get("/v1/instances/{id}");
        Policies(Shokunin.SharedKernel.Scopes.EntitiesRead);
    }

    public override async Task HandleAsync(GetInstanceRequest req, CancellationToken ct)
    {
        WorkflowInstance? instance;
        try
        {
            instance = await persistence.GetWorkflowInstance(req.Id);
        }
        catch (Exception ex) when (ex is InvalidOperationException or FormatException)
        {
            instance = null;
        }

        Result<InstanceStatusResponse> result = instance is null
            ? Error.NotFound($"instance {req.Id} not found")
            : new InstanceStatusResponse
            {
                InstanceId = instance.Id,
                Status = instance.Status.ToString(),
                Data = ToJsonElement(instance.Data as JsonObject),
            };
        await SendResultAsync(result, r => r, ct);
    }

    private static JsonElement? ToJsonElement(JsonObject? data) =>
        data is null ? null : JsonSerializer.SerializeToElement(data);
}
