using System.Threading.Tasks;
using Newtonsoft.Json;
using Shokunin.Workflows.Steps;
using WorkflowCore.Interface;

namespace Shokunin.Modules.Workflows.Infrastructure.Kata;

/// <summary>The input DTO KataLaunchStep binds from the workflow document at its inputPath: the
/// kata run spec, in the shape callers seed under (e.g.) <c>$.spec</c>.</summary>
public sealed class KataLaunchIn
{
    public string Task { get; set; } = "";
    public string Workdir { get; set; } = "";
    public string[] Skills { get; set; } = System.Array.Empty<string>();
    public int MaxTurns { get; set; }
    public int TimeoutSecs { get; set; }
}

/// <summary>The output DTO KataLaunchStep writes to Data at its outputPath. The
/// <see cref="JsonProperty"/> attribute is REQUIRED: SchemaStep writes output via
/// <c>JToken.FromObject</c>, which defaults to PascalCase property names, but the downstream
/// <c>waitFor</c> step reads the key at the case-sensitive JSONPath <c>$.kata.correlationKey</c>
/// (camelCase). Without the attribute the key lands at <c>$.kata.CorrelationKey</c> and the
/// downstream step silently never finds it -- no exception, just a wait that never resumes.</summary>
public sealed class KataLaunchOut
{
    [JsonProperty("correlationKey")]
    public string CorrelationKey { get; set; } = "";
}

/// <summary>DI-constructed (the library's primary path): injects <see cref="IKataLauncher"/>,
/// computes a correlation key deterministic on workflow instance + step id, fires the kata launch,
/// and writes the key back to Data so the following <c>waitFor</c> step binds its <c>EventKey</c>
/// from it.</summary>
public sealed class KataLaunchStep : SchemaStep<KataLaunchIn, KataLaunchOut>
{
    private readonly IKataLauncher _launcher;

    public KataLaunchStep(IKataLauncher launcher)
    {
        _launcher = launcher;
    }

    protected override Task<KataLaunchOut> Execute(KataLaunchIn input, IStepExecutionContext ctx)
    {
        // Deterministic per instance+step: a recovery re-run (e.g. after a host crash between the
        // launcher call and the output write) recomputes the SAME key. At-least-once launch is
        // therefore inherent to this design -- slice-1 katas are read-only, so a double-launch is
        // tolerable; it is not idempotent, just harmless here.
        var key = $"{ctx.Workflow.Id}::{ctx.Step.ExternalId}";

        _launcher.Launch(
            new KataRunSpec
            {
                Task = input.Task,
                Workdir = input.Workdir,
                Skills = input.Skills,
                MaxTurns = input.MaxTurns,
                TimeoutSecs = input.TimeoutSecs,
            },
            key);

        return Task.FromResult(new KataLaunchOut { CorrelationKey = key });
    }
}
