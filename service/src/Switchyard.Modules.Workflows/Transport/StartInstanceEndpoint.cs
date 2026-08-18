using System.Threading;
using System.Threading.Tasks;
using FastEndpoints;
using Newtonsoft.Json.Linq;
using Switchyard.SharedKernel;
using Switchyard.Web;
using WorkflowCore.Interface;

namespace Switchyard.Modules.Workflows.Transport;

public sealed class StartInstanceResponse
{
    public string InstanceId { get; set; } = "";
}

// EmptyRequest (FastEndpoints' own no-body request DTO), not a custom empty class: FastEndpoints'
// RequestBinder<T> static initializer throws NotSupportedException for any request DTO with zero
// publicly accessible properties, so a bespoke `StartInstanceRequest { }` 500s at bind time. Found
// by observing the first end-to-end run -- see task-4-report.md.
internal sealed class StartInstanceEndpoint(IWorkflowHost host)
    : ResultEndpoint<EmptyRequest, StartInstanceResponse>
{
    public override void Configure()
    {
        Post("/instances");
        AllowAnonymous();
    }

    public override async Task HandleAsync(EmptyRequest req, CancellationToken ct)
    {
        var instanceId = await host.StartWorkflow("toy", new JObject());
        Result<StartInstanceResponse> result = new StartInstanceResponse { InstanceId = instanceId };
        await SendResultAsync(result, r => r, ct);
    }
}
