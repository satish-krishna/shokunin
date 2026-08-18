using System;

namespace Switchyard.Modules.Workflows.Domain;

/// <summary>The durable side effect the toy workflow produces — separate from workflow state,
/// which is the point: "write a record" means a real record in the outside world.</summary>
public sealed class ToyRecord
{
    public string Id { get; set; } = "";
    public string Payload { get; set; } = "";
    public DateTime CreatedUtc { get; set; }
}
