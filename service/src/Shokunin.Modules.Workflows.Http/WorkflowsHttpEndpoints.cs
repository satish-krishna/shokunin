using System.Reflection;

namespace Shokunin.Modules.Workflows.Transport;

/// <summary>Explicit assembly anchor for the Workflows module's HTTP endpoints.</summary>
public static class WorkflowsHttpEndpoints
{
    public static Assembly Assembly => typeof(WorkflowsHttpEndpoints).Assembly;
}
