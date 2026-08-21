namespace Shokunin.Modules.Workflows;

/// <summary>Bound from the "Workflows" configuration section.</summary>
public sealed class WorkflowsOptions
{
    public string ConnectionString { get; set; } = "";
    public string DatabaseName { get; set; } = "shokunin";
}
