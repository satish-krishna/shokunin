using System;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Switchyard.SharedKernel;
using Switchyard.Web;
using WorkflowCore.Interface;
using WorkflowCore.Models;

namespace Switchyard.Modules.Workflows.Transport;

public sealed class GetInstanceRequest
{
    public string Id { get; set; } = "";
}

public sealed class InstanceStatusResponse
{
    public string InstanceId { get; set; } = "";
    public string Status { get; set; } = "";
    public string Data { get; set; } = "";
}

internal sealed class GetInstanceStatusEndpoint(IPersistenceProvider persistence)
    : ResultEndpoint<GetInstanceRequest, InstanceStatusResponse>
{
    public override void Configure()
    {
        Get("/instances/{id}");
        AllowAnonymous();
    }

    public override async Task HandleAsync(GetInstanceRequest req, CancellationToken ct)
    {
        // Observed against the Mongo persistence provider: GetWorkflowInstance does not return
        // null for an unrecognized id, it throws InvalidOperationException ("Sequence contains no
        // elements") from its internal single-document lookup. Map that to NotFound rather than
        // letting it surface as a 500 -- an unknown instance id is a routine client-facing
        // condition, not a server fault.
        WorkflowInstance? instance;
        try
        {
            instance = await persistence.GetWorkflowInstance(req.Id);
        }
        catch (InvalidOperationException)
        {
            instance = null;
        }

        Result<InstanceStatusResponse> result = instance is null
            ? Error.NotFound($"instance {req.Id} not found")
            : new InstanceStatusResponse
            {
                InstanceId = instance.Id,
                Status = instance.Status.ToString(),
                Data = (instance.Data as JObject)?.ToString(Newtonsoft.Json.Formatting.None) ?? "",
            };
        await SendResultAsync(result, r => r, ct);
    }
}
