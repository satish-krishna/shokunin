using System;
using System.Threading.Tasks;
using WorkflowCore.Interface;
using WorkflowCore.Models;

namespace Shokunin.Statecharts.Durable.Tests;

/// <summary>
/// The repo's standard bounded-poll helper for waiting on a workflow instance's terminal status,
/// copied from <c>Shokunin.Persistence.Postgres.Tests.Poll</c> (internal, not visible across
/// projects).
/// </summary>
internal static class Poll
{
    public static async Task<WorkflowInstance> UntilComplete(
        IPersistenceProvider persistence, string workflowId, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        WorkflowInstance? instance = null;
        while (DateTime.UtcNow < deadline)
        {
            instance = await persistence.GetWorkflowInstance(workflowId);
            if (instance.Status is WorkflowStatus.Complete or WorkflowStatus.Terminated)
            {
                return instance;
            }
            await Task.Delay(100);
        }
        return instance ?? throw new InvalidOperationException("Workflow instance was never persisted.");
    }
}
