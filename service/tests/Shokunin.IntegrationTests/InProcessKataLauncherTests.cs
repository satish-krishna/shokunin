using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http.Json;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using System.Text.Json.Nodes;
using Shokunin.Modules.Workflows.Domain;
using Shokunin.Modules.Workflows.Infrastructure.Kata;
using Shokunin.Modules.Workflows.Persistence.Postgres;
using Shokunin.SharedKernel;
using Shokunin.Workflows.Binding;
using Shokunin.Workflows.ErrorHandling;
using Shokunin.Workflows.Loading;
using Shokunin.Workflows.Schemas;
using WorkflowCore.Interface;
using WorkflowCore.Models;
using Xunit;

namespace Shokunin.IntegrationTests;

/// <summary>
/// Task 10: the real in-process kata runner, end to end. Task 9's <c>TriageWorkflowTests</c>
/// proved the launch/wait/branch/record spine using the publishing <c>FakeKataLauncher</c> test
/// double in place of a real process. This proves the same spine through the REAL
/// <see cref="InProcessKataLauncher"/> -- the production <c>IKataLauncher</c> registration in
/// <c>WorkflowsModule</c> is left untouched (no <c>ConfigureTestServices</c> override), and only
/// <c>Kata:BinaryPath</c> config points it at a FAKE kata binary fixture
/// (<c>fixtures/fake-kata.cmd</c> on Windows, <c>fixtures/fake-kata.sh</c> elsewhere) that writes
/// a canned <c>result.json</c> and exits 0.
///
/// CI cannot run a real, authenticated <c>claude</c>, so the fake binary is what's automated. The
/// fully-real run (an actual <c>kata</c> build driving a real <c>claude -p</c>) is a LOCAL/manual
/// step, not part of this suite:
///
/// 1. Build (or locate) a real <c>kata</c> binary from the sibling `../kata` repo, with an
///    authenticated `claude` available in PATH/environment for it to drive.
/// 2. Author (or reuse) a triage kata under <c>skills/triage-alert</c> (or point at whatever the
///    real kata build expects) that investigates its <c>workdir</c> and writes
///    <c>result.json</c> shaped <c>{ "severity": "high|medium|low",
///    "recommendedAction": "escalate|auto-remediate|ignore" }</c> before exiting 0.
/// 3. Run the service with <c>Kata__BinaryPath</c> set to the real kata binary's absolute path.
///    <see cref="InProcessKataLauncher"/> invokes it as <c>kata run &lt;run-spec-file&gt;</c> --
///    kata's real, frozen CLI contract (see <c>KataRunSpecWriter</c>) -- so no local adjustment
///    should be needed unless a future kata release changes that contract.
/// 4. Start the "triage" workflow by calling
///    <c>IWorkflowHost.StartWorkflow("triage", seed)</c> directly, as this file's own tests do,
///    with a real alert payload and a real, writable <c>workdir</c>, and confirm a
///    <see cref="TriageDecision"/> lands in the "triage_decisions" collection whose
///    severity/recommendedAction reflect the real agent's actual verdict.
///
/// That is the thesis proof for slice 1 (see ADR-0014): a JSON-authored workflow launching a REAL kata, reading its
/// structured verdict, and branching on it, durably, without blocking a thread for the run.
/// </summary>
[Collection(KeycloakCollection.Name)]
public class InProcessKataLauncherTests(KeycloakFixture keycloak)
{
    private sealed record StatusResponse(string Status);

    // .cmd on Windows (Win32's CreateProcess cannot launch a batch file directly with
    // UseShellExecute=false, so InProcessKataLauncher.BuildStartInfo wraps it through cmd.exe
    // /c), the POSIX .sh sibling everywhere else -- InProcessKataLauncher spawns a non-.cmd/.bat
    // path directly, so the shebang plus the executable bit (set via `git update-index
    // --chmod=+x` on fake-kata.sh) is all Linux needs.
    private static readonly string FakeKataBinaryPath = Path.Combine(
        AppContext.BaseDirectory, "fixtures", OperatingSystem.IsWindows() ? "fake-kata.cmd" : "fake-kata.sh");

    [Fact]
    public async Task Real_launcher_spawns_the_fake_binary_and_the_triage_decision_lands()
    {
        File.Exists(FakeKataBinaryPath)
            .Should().BeTrue($"the selected fake-kata fixture must be copied to test output at '{FakeKataBinaryPath}'");

        var workdir = Path.Combine(Path.GetTempPath(), "kata-e2e-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workdir);

        // Env var, not ConfigureTestServices: WorkflowsModule's registration order means the
        // production IKataLauncher (InProcessKataLauncher, this is Task 10's whole point) is what
        // gets resolved -- this test proves the REAL registration, not a substitute. Must be set
        // before CreateClient() triggers Program.Main, per SkeletonAppFactory's own remarks on
        // env-var timing.
        Environment.SetEnvironmentVariable("Kata__BinaryPath", FakeKataBinaryPath);

        var factory = new SkeletonAppFactory { Authority = keycloak.Authority };
        await ((IAsyncLifetime)factory).InitializeAsync();
        try
        {
            var client = factory.CreateAuthenticatedClient(await keycloak.ServiceTokenAsync(Scopes.All));
            var host = factory.Services.GetRequiredService<IWorkflowHost>();

            var seed = new JsonObject
            {
                ["spec"] = new JsonObject
                {
                    ["task"] = "triage-alert",
                    ["workdir"] = workdir,
                    ["skills"] = new JsonArray("triage-alert"),
                    ["maxTurns"] = 8,
                    ["timeoutSecs"] = 600,
                },
            };
            var instanceId = await host.StartWorkflow("triage", seed);
            instanceId.Should().NotBeNullOrEmpty();

            // Bounded poll: a real process spawn plus a real park/resume round trip is slower
            // than the in-memory FakeKataLauncher path, so this gets a longer deadline than
            // TriageWorkflowTests' -- still bounded, so a genuine hang fails loud, not silent.
            // 60s (not the original 30s): matching the generous headroom given to
            // WalkingSkeletonTests/TriageWorkflowTests after the cross-assembly Mongo/CPU
            // contention flake (the actual fix is `dotnet test Shokunin.sln -maxcpucount:1`,
            // see CLAUDE.md; this is defense in depth) -- this test shares the same HTTP+Mongo
            // shape plus a real child-process spawn on top, so it's at least as exposed.
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(60);
            string? status = null;
            while (DateTime.UtcNow < deadline)
            {
                var resp = await client.GetAsync($"/v1/instances/{instanceId}");
                if (resp.IsSuccessStatusCode)
                {
                    var body = await resp.Content.ReadFromJsonAsync<StatusResponse>();
                    status = body!.Status;
                    if (status == "Complete")
                    {
                        break;
                    }
                }
                await Task.Delay(200);
            }

            status.Should().Be("Complete");

            // The fake binary really ran and really wrote the file -- not just an assertion on
            // Mongo state, but on the actual filesystem side effect of the spawned process.
            File.Exists(Path.Combine(workdir, "result.json")).Should().BeTrue();

            // The run-spec file InProcessKataLauncher wrote before spawning is still there too
            // (fake-kata.cmd ignores it, but it proves the real kata run <spec-file> invocation
            // shape actually happened, end to end -- not just in the unit-tested writer).
            var runSpecPath = Path.Combine(workdir, ".shokunin-run-spec.json");
            File.Exists(runSpecPath).Should().BeTrue();
            var runSpec = JsonNode.Parse(File.ReadAllText(runSpecPath))!.AsObject();
            runSpec["schema"]!.GetValue<int>().Should().Be(1);
            runSpec["task"]!.GetValue<string>().Should().Be("triage-alert");
            runSpec["workdir"]!.GetValue<string>().Should().Be(workdir);

            using var db = new TriageDbContext(
                new DbContextOptionsBuilder<TriageDbContext>().UseNpgsql(factory.ConnectionString).Options);
            var records = await new PgTriageDecisionStore(db).All(CancellationToken.None);

            // fake-kata.cmd unconditionally writes severity=high, recommendedAction=escalate.
            records.Should().ContainSingle();
            records[0].Severity.Should().Be("high");
            records[0].RecommendedAction.Should().Be("escalate");
            records[0].Decision.Should().Be("would-escalate");
        }
        finally
        {
            await ((IAsyncLifetime)factory).DisposeAsync();
            Environment.SetEnvironmentVariable("Kata__BinaryPath", null);
            Directory.Delete(workdir, recursive: true);
        }
    }

    /// <summary>The direct fix-verification for the code-review finding: <see
    /// cref="InProcessKataLauncher.BuildStartInfo"/> must invoke kata as <c>run &lt;spec-file&gt;</c>
    /// -- a positional path -- and must never emit any of the old, nonexistent
    /// <c>--task</c>/<c>--workdir</c>/<c>--skills</c>/<c>--max-turns</c>/<c>--timeout</c> flags.
    /// Covers both invocation shapes: a plain binary (<c>kata.exe</c>-style, argv is exactly
    /// <c>["run", specPath]</c>) and the <c>.cmd</c>/<c>.bat</c> fake-binary fixture's wrapped
    /// shape (<c>cmd.exe /c &lt;binary&gt; run &lt;specPath&gt;</c>).</summary>
    [Theory]
    [InlineData(@"C:\tools\kata.exe")]
    [InlineData(@"C:\fixtures\fake-kata.cmd")]
    public void BuildStartInfo_invokes_kata_as_run_specfile_never_the_old_guessed_flags(string binaryPath)
    {
        const string workdir = @"C:\work\run-1";
        const string specPath = @"C:\work\run-1\.shokunin-run-spec.json";
        var isWrapped = binaryPath.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase);

        var psi = InProcessKataLauncher.BuildStartInfo(binaryPath, workdir, specPath);

        // A plain binary is launched directly (FileName is the binary's own path); a .cmd/.bat
        // fixture is wrapped through cmd.exe (Win32's CreateProcess cannot launch a batch file
        // directly with UseShellExecute=false).
        psi.FileName.Should().Be(isWrapped ? "cmd.exe" : binaryPath);
        psi.WorkingDirectory.Should().Be(workdir);

        var expectedArgs = isWrapped
            ? new[] { "/c", binaryPath, "run", specPath }
            : new[] { "run", specPath };
        psi.ArgumentList.Should().Equal(expectedArgs);

        // The load-bearing negative assertion: none of the old guessed flags anywhere in argv.
        psi.ArgumentList.Should().NotContain(new[]
        {
            "--task", "--workdir", "--skills", "--max-turns", "--timeout",
        });
    }

    /// <summary>The never-hang contract, proven directly: when the configured binary cannot be
    /// started at all (here, a path that does not exist), the launcher must still publish
    /// SOMETHING -- an "error" outcome -- so the parked <c>waitFor</c> step resumes instead of
    /// hanging forever. Uses workflow-core's default in-memory persistence provider (mirrors
    /// <c>KataLaunchStepTests.BuildHost</c>) -- no Mongo needed, and no branch/record steps
    /// needed either; this only inspects the outcome the <c>waitFor</c> step wrote to Data.</summary>
    [Fact]
    public async Task Launch_publishes_an_error_outcome_when_the_binary_cannot_start()
    {
        const string json = """
        {
          "id": "kata-error-only",
          "version": 1,
          "steps": [
            { "id": "launch", "stepType": "kata-launch", "inputPath": "$.spec", "outputPath": "$.kata", "next": "wait" },
            { "id": "wait", "stepType": "noop", "waitFor": { "event": "kata.done", "key": "$.kata.correlationKey" }, "outputPath": "$.outcome" }
          ]
        }
        """;

        // Declared against the interface, not the concrete type, so AddSingleton below registers
        // IBinderRegistry/IStepTypeRegistry -- exactly what ShokuninDefinitionLoader's constructor
        // needs (mirrors KataLaunchStepTests.BuildHost, whose parameters are typed this way).
        IBinderRegistry registry = new BinderRegistry();
        IStepTypeRegistry stepTypes = new StepTypeRegistry(new Dictionary<string, Type>
        {
            ["kata-launch"] = typeof(KataLaunchStep),
        });

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddWorkflow(); // no .UseMongoDB(...) -> in-memory persistence, same as KataLaunchStepTests
        services.AddSingleton(registry);
        services.AddSingleton(stepTypes);
        services.AddSingleton<IStepSchemaProvider>(new StepSchemaProvider());
        services.AddSingleton<IStepErrorPolicyStore>(new StepErrorPolicyStore());
        services.AddSingleton<ShokuninDefinitionLoader>();
        services.Configure<KataOptions>(o =>
        {
            // A path that does not exist -- Process.Start must throw a Win32Exception, and
            // InProcessKataLauncher must catch it rather than let it become an unobserved task
            // exception on the fire-and-forget background Task.
            o.BinaryPath = Path.Combine(Path.GetTempPath(), "kata-binary-that-does-not-exist-" + Guid.NewGuid().ToString("N") + ".exe");
        });
        services.AddSingleton<IKataLauncher, InProcessKataLauncher>();
        services.AddTransient<KataLaunchStep>();

        using var provider = services.BuildServiceProvider();
        var host = provider.GetRequiredService<IWorkflowHost>();
        var workflowRegistry = provider.GetRequiredService<IWorkflowRegistry>();
        var persistence = provider.GetRequiredService<IPersistenceProvider>();

        var loader = provider.GetRequiredService<ShokuninDefinitionLoader>();
        workflowRegistry.RegisterWorkflow(loader.Load(json));

        host.Start();
        try
        {
            var seed = new JsonObject
            {
                ["spec"] = new JsonObject
                {
                    ["task"] = "triage-alert",
                    ["workdir"] = Path.GetTempPath(),
                    ["skills"] = new JsonArray("triage-alert"),
                    ["maxTurns"] = 8,
                    ["timeoutSecs"] = 600,
                },
            };
            var workflowId = await host.StartWorkflow("kata-error-only", seed);

            var instance = await WaitForCompletionOrTimeout(persistence, workflowId, TimeSpan.FromSeconds(15));

            // Never hung: the instance resumed and completed, it did not park forever.
            instance.Status.Should().Be(WorkflowStatus.Complete);

            var data = instance.Data.Should().BeOfType<JsonObject>().Subject;
            var outcome = data["outcome"]!.AsObject();
            outcome["exit"]!.GetValue<string>().Should().Be("error");
            outcome.ContainsKey("verdict").Should().BeTrue();
            outcome["verdict"].Should().BeNull();
        }
        finally
        {
            host.Stop();
        }
    }

    private static async Task<WorkflowInstance> WaitForCompletionOrTimeout(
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
