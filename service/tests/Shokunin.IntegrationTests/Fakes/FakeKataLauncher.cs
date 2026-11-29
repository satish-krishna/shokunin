using System;
using System.Threading.Tasks;
using System.Text.Json.Nodes;
using Shokunin.Modules.Workflows.Infrastructure.Kata;
using WorkflowCore.Interface;

namespace Shokunin.IntegrationTests.Fakes;

/// <summary>Test double for <c>IKataLauncher</c>: publishes a configurable outcome asynchronously,
/// with a deliberate delay to guarantee the workflow parks on the <c>waitFor</c> step before
/// the event arrives. This exercises the real park/resume path without requiring the actual
/// kata binary or runner infrastructure.</summary>
public sealed class FakeKataLauncher : IKataLauncher
{
    private readonly IWorkflowHost _host;

    /// <summary>The exit code to publish: one of "completed", "budget", "timeout", "turnCap", "cancelled", "error".</summary>
    public string Exit { get; set; } = "completed";

    /// <summary>The optional verdict object to include in the outcome. If null, the outcome
    /// will have a null verdict field.</summary>
    public JsonObject? Verdict { get; set; }

    public FakeKataLauncher(IWorkflowHost host)
    {
        _host = host;
    }

    /// <summary>Launch a kata run: spawn an async task that delays briefly, then publishes
    /// the configured outcome to resume the workflow. The delay (300ms) guarantees the workflow
    /// has subscribed to the event before publication, testing the real park/resume flow.</summary>
    public void Launch(KataRunSpec spec, string correlationKey)
    {
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromMilliseconds(300));
            await _host.PublishEvent("kata.done", correlationKey, KataOutcome.Build(Exit, Verdict));
        });
    }
}
