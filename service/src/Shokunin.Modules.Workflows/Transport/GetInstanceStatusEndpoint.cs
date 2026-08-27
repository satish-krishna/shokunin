using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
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
        // GetWorkflowInstance does not return null for an unrecognized id -- both bundled
        // workflow-core providers throw instead. Observed against the Mongo provider:
        // InvalidOperationException ("Sequence contains no elements") from its internal
        // single-document lookup. Observed against the EF/Postgres provider: FormatException
        // ("Unrecognized Guid format") because it parses the id as a Guid before querying. Map
        // both to NotFound rather than letting either surface as a 500 -- an unknown or
        // malformed instance id is a routine client-facing condition, not a server fault.
        //
        // A Guid.TryParse guard ahead of the call was considered and rejected: workflow-core
        // instance ids are opaque strings, not guaranteed GUIDs, and a Mongo-hosted deployment
        // holding a legitimately non-GUID id would then get a false 404 for a record that
        // actually exists -- trading a coupling to provider exception types for a coupling to a
        // provider-specific id format, which is not an improvement. The correct fix is a
        // provider-agnostic "try get instance" seam on the persistence port; that is bigger than
        // this endpoint and is deferred to the follow-on persistence work.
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
                Data = ToJsonElement(instance.Data as JObject),
            };
        await SendResultAsync(result, r => r, ct);
    }

    /// <summary>Workflow data is a Newtonsoft JObject (ADR-0003) and the response is serialized by
    /// System.Text.Json, so the two are bridged once, here, rather than by putting Newtonsoft on
    /// the wire path.</summary>
    private static JsonElement? ToJsonElement(JObject? data)
    {
        if (data is null)
        {
            return null;
        }

        using var document = JsonDocument.Parse(data.ToString(Newtonsoft.Json.Formatting.None));
        return document.RootElement.Clone();
    }
}
