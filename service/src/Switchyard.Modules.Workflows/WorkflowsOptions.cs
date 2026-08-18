namespace Switchyard.Modules.Workflows;

/// <summary>Bound from the "Workflows" configuration section.</summary>
public sealed class WorkflowsOptions
{
    public string ConnectionString { get; set; } = "";
    public string DatabaseName { get; set; } = "switchyard";
    /// <summary>The URL CallApiStep fetches. Stubbed in tests; a real endpoint in deployment.</summary>
    public string ApiUrl { get; set; } = "";
}
