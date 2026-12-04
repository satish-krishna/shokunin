using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Shokunin.Persistence.Abstractions;
using Shokunin.Persistence.FileSystem;
using Shokunin.Statecharts.Definition;
using Shokunin.Statecharts.Durable;
using Shokunin.Statecharts.Runtime;
using Shokunin.Workflows.Binding;
using Shokunin.Workflows.ErrorHandling;
using Shokunin.Workflows.Loading;
using Shokunin.Workflows.Schemas;
using Shokunin.Workflows.Steps;
using WorkflowCore.Interface;
using WorkflowCore.Models;
using Xunit;

namespace Shokunin.Persistence.FileSystem.Tests;

/// <summary>
/// End-to-end runtime proofs for Issue #72 items 1, 2, and 3 on the real FileSystem + in-memory
/// WorkflowCore stack (matching Hoshin's desktop sidecar topology):
/// 1. Pending deadline timers recovered across host restarts (remaining time & overdue immediate fire).
/// 2. Activities completing with payload and no event merge payload and settle in the current state,
///    self-transitions re-enter and re-run entry activities, and state deadlines survive settlement.
/// 3. Terminal states run their declared activity, close only once it settles (with or without an
///    event), and recover via <see cref="ActivityStartupRecovery"/> if the host stops mid-activity.
/// </summary>
public sealed class RuntimeLimitsTests : IDisposable
{
    private readonly string _rootDir = Path.Combine(
        Path.GetTempPath(),
        "shokunin-runtime-limits-tests-" + Guid.NewGuid().ToString("N"));

    private string EntitiesDir => Path.Combine(_rootDir, "entities");
    private string DefinitionsDir => Path.Combine(_rootDir, "definitions");

    public void Dispose()
    {
        if (Directory.Exists(_rootDir))
        {
            Directory.Delete(_rootDir, recursive: true);
        }
    }

    private const string DeadlineChartJson = """
    {
      "entityType": "ticket",
      "version": 1,
      "initial": "open",
      "states": {
        "open": {
          "on": { "assign": [ { "to": "waiting" } ] }
        },
        "waiting": {
          "deadline": { "after": "00:00:02", "emit": "wait.expired" },
          "on": {
            "resolved":     [ { "to": "closed" } ],
            "wait.expired": [ { "to": "escalated" } ]
          }
        },
        "escalated": { "terminal": true },
        "closed":    { "terminal": true }
      }
    }
    """;

    private const string SettleAndSelfLoopChartJson = """
    {
      "entityType": "repo-lock",
      "version": 1,
      "dataSchema": {
        "type": "object",
        "properties": {
          "holder": { "type": "string" },
          "count":  { "type": "integer" }
        }
      },
      "initial": "init",
      "states": {
        "init": {
          "on": { "start": [ { "to": "ready" } ] }
        },
        "ready": {
          "activity": "settle-no-event-wf",
          "on": {
            "claim": [ { "to": "ready" } ],
            "close": [ { "to": "done" } ]
          }
        },
        "done": { "terminal": true }
      }
    }
    """;

    private const string ActivityWithDeadlineChartJson = """
    {
      "entityType": "review-item",
      "version": 1,
      "initial": "draft",
      "states": {
        "draft": {
          "on": { "submit": [ { "to": "review" } ] }
        },
        "review": {
          "activity": "settle-no-event-wf",
          "deadline": { "after": "00:00:01", "emit": "review.timed-out" },
          "on": {
            "approved":         [ { "to": "done" } ],
            "review.timed-out": [ { "to": "escalated" } ]
          }
        },
        "done":      { "terminal": true },
        "escalated": { "terminal": true }
      }
    }
    """;

    private const string TerminalActivityChartJson = """
    {
      "entityType": "workspace",
      "version": 1,
      "initial": "active",
      "states": {
        "active": {
          "on": {
            "finish.no-event":   [ { "to": "archived" } ],
            "finish.with-event": [ { "to": "purged" } ]
          }
        },
        "archived": {
          "terminal": true,
          "activity": "terminal-no-event-wf"
        },
        "purged": {
          "terminal": true,
          "activity": "terminal-with-event-wf"
        }
      }
    }
    """;

    private const string SettleNoEventWorkflowJson = """
    {
      "id": "settle-no-event-wf",
      "version": 1,
      "metadata": { "displayName": "Test Workflow", "description": "Test workflow.", "category": "Test" },
      "steps": [
        { "id": "work", "stepType": "record-settle-payload" }
      ]
    }
    """;

    private const string TerminalNoEventWorkflowJson = """
    {
      "id": "terminal-no-event-wf",
      "version": 1,
      "metadata": { "displayName": "Test Workflow", "description": "Test workflow.", "category": "Test" },
      "steps": [
        { "id": "cleanup", "stepType": "terminal-cleanup-no-event" }
      ]
    }
    """;

    private const string TerminalWithEventWorkflowJson = """
    {
      "id": "terminal-with-event-wf",
      "version": 1,
      "metadata": { "displayName": "Test Workflow", "description": "Test workflow.", "category": "Test" },
      "steps": [
        { "id": "purge", "stepType": "terminal-cleanup-with-event" }
      ]
    }
    """;

    private sealed class RecordSettlePayloadStep : StepBody, Shokunin.Workflows.Metadata.IStepMetadata
    {
        public static Shokunin.Workflows.Metadata.StepMetadata Metadata { get; } =
            new("Record Settle Payload", "Test step recording settle payload.", "Test");

        public override ExecutionResult Run(IStepExecutionContext context)
        {
            var data = (JsonObject)context.Workflow.Data;
            var currentCount = data["data"]?["count"]?.GetValue<int>() ?? 0;
            var nextCount = currentCount + 1;
            data["payload"] = new JsonObject
            {
                ["holder"] = $"worker-{nextCount}",
                ["count"] = nextCount,
            };
            // Deliberately emits NO "event" property.
            return ExecutionResult.Next();
        }
    }

    private sealed class TerminalCleanupNoEventStep : StepBody, Shokunin.Workflows.Metadata.IStepMetadata
    {
        public static Shokunin.Workflows.Metadata.StepMetadata Metadata { get; } =
            new("Terminal Cleanup No Event", "Test terminal cleanup step without event.", "Test");

        public override ExecutionResult Run(IStepExecutionContext context)
        {
            var data = (JsonObject)context.Workflow.Data;
            data["payload"] = new JsonObject { ["cleanedUp"] = true };
            return ExecutionResult.Next();
        }
    }

    private sealed class TerminalCleanupWithEventStep : StepBody, Shokunin.Workflows.Metadata.IStepMetadata
    {
        public static Shokunin.Workflows.Metadata.StepMetadata Metadata { get; } =
            new("Terminal Cleanup With Event", "Test terminal cleanup step with event.", "Test");

        public override ExecutionResult Run(IStepExecutionContext context)
        {
            var data = (JsonObject)context.Workflow.Data;
            data["event"] = "purge.completed";
            data["payload"] = new JsonObject { ["purged"] = true };
            return ExecutionResult.Next();
        }
    }

    [Fact]
    public async Task Pending_deadline_timer_is_rearmed_across_host_restart_and_fires()
    {
        WriteDefinition("ticket", DeadlineChartJson);
        var entityId = PseudoKey.New().ToString();

        // Host 1 enters "waiting" (which arms a 2s deadline) and then stops immediately, simulating
        // a desktop sidecar shutting down before the deadline elapses.
        await using (var host1 = await StartHost())
        {
            var dispatcher = host1.Services.GetRequiredService<IStatechartDispatcher>();
            await dispatcher.Create(entityId, "ticket", 1, new JsonObject());
            (await dispatcher.Dispatch(entityId, new StateEvent("assign")))
                .Should().Be(DispatchOutcome.Transitioned);

            var beforeStop = host1.Services.GetRequiredService<IEntityStore>().Load(entityId)!;
            beforeStop.State.Should().Be("waiting");
            beforeStop.Status.Should().Be(EntityStatus.WaitingOnHuman);
        }

        // Host 2 starts on the same folder with an empty in-memory WorkflowCore store.
        // DeadlineStartupRecovery must re-arm the missing deadline for its remaining duration.
        await using (var host2 = await StartHost())
        {
            var store = host2.Services.GetRequiredService<IEntityStore>();
            var escalated = await PollUntil(
                () => store.Load(entityId),
                e => e is not null && e.State == "escalated",
                ScaleTimeout(TimeSpan.FromSeconds(10)));

            escalated.Status.Should().Be(EntityStatus.Completed);
            escalated.ClosedAt.Should().NotBeNull();

            // Calling recovery again after the entity has moved is a no-op.
            var secondPass = await host2.Services
                .GetRequiredService<DeadlineStartupRecovery>()
                .RecoverOrphanedDeadlines(CancellationToken.None);
            secondPass.Should().Be(0);
        }
    }

    [Fact]
    public async Task Overdue_deadline_fires_immediately_on_host_startup_recovery()
    {
        WriteDefinition("ticket", DeadlineChartJson);
        var entityId = PseudoKey.New().ToString();

        // Seed an entity that entered "waiting" 10 minutes ago (far past its 2s deadline).
        var enteredAt = DateTimeOffset.UtcNow.AddMinutes(-10);
        var seedStore = new FileSystemEntityStore(EntitiesDir);
        seedStore.Create(new EntityInstance
        {
            Id = entityId,
            EntityType = "ticket",
            DefinitionId = "ticket",
            DefinitionVersion = 1,
            State = "waiting",
            Status = EntityStatus.WaitingOnHuman,
            Data = new JsonObject(),
            Seq = 1,
            CreatedUtc = enteredAt.UtcDateTime,
        });
        seedStore.AppendLog(new TransitionRecord(
            PseudoKey.New(), entityId, 0, "open", "assign", null, "waiting", null, enteredAt));

        await using var host = await StartHost();

        // Overdue deadlines fire synchronously during DeadlineStartupRecovery before StartHost returns.
        var after = host.Services.GetRequiredService<IEntityStore>().Load(entityId)!;
        after.State.Should().Be("escalated");
        after.Status.Should().Be(EntityStatus.Completed);
    }

    [Fact]
    public async Task Activity_without_event_merges_payload_settles_entity_and_self_transition_reruns_activity()
    {
        WriteDefinition("repo-lock", SettleAndSelfLoopChartJson);
        var entityId = PseudoKey.New().ToString();

        await using var host = await StartHost();
        var dispatcher = host.Services.GetRequiredService<IStatechartDispatcher>();
        var store = host.Services.GetRequiredService<IEntityStore>();

        await dispatcher.Create(entityId, "repo-lock", 1, new JsonObject { ["count"] = 0 });
        await dispatcher.Dispatch(entityId, new StateEvent("start"));

        // Activity completes without an event -> payload merged, status settled to WaitingOnHuman.
        var settled = await PollUntil(
            () => store.Load(entityId),
            e => e is not null && e.Status == EntityStatus.WaitingOnHuman && e.State == "ready",
            ScaleTimeout(TimeSpan.FromSeconds(10)));

        settled.Data["holder"]!.GetValue<string>().Should().Be("worker-1");
        settled.Data["count"]!.GetValue<int>().Should().Be(1);
        var seqAfterFirstSettle = settled.Seq;

        // Recovery must NOT relaunch a settled entity's activity.
        var recovered = await host.Services
            .GetRequiredService<ActivityStartupRecovery>()
            .RecoverOrphanedActivities(CancellationToken.None);
        recovered.Should().Be(0);

        // Self-transition (ready --claim--> ready) re-enters the state, re-runs its entry activity,
        // merges updated payload, and settles back to WaitingOnHuman.
        (await dispatcher.Dispatch(entityId, new StateEvent("claim")))
            .Should().Be(DispatchOutcome.Transitioned);

        var afterSelfLoop = await PollUntil(
            () => store.Load(entityId),
            e => e is not null
                 && e.Status == EntityStatus.WaitingOnHuman
                 && e.Data["count"]?.GetValue<int>() == 2,
            ScaleTimeout(TimeSpan.FromSeconds(10)));

        afterSelfLoop.State.Should().Be("ready");
        afterSelfLoop.Data["holder"]!.GetValue<string>().Should().Be("worker-2");
        afterSelfLoop.Seq.Should().BeGreaterThan(seqAfterFirstSettle);
    }

    [Fact]
    public async Task State_with_both_activity_and_deadline_still_fires_deadline_after_activity_settles()
    {
        WriteDefinition("review-item", ActivityWithDeadlineChartJson);
        var entityId = PseudoKey.New().ToString();

        await using var host = await StartHost();
        var dispatcher = host.Services.GetRequiredService<IStatechartDispatcher>();
        var store = host.Services.GetRequiredService<IEntityStore>();

        await dispatcher.Create(entityId, "review-item", 1, new JsonObject { ["count"] = 0 });
        await dispatcher.Dispatch(entityId, new StateEvent("submit"));

        // First the entry activity settles (advancing Seq from 1 -> 2), then the 1s deadline must
        // still fire (re-armed against Seq = 2) and move the entity to "escalated".
        var escalated = await PollUntil(
            () => store.Load(entityId),
            e => e is not null && e.State == "escalated",
            ScaleTimeout(TimeSpan.FromSeconds(10)));

        escalated.Status.Should().Be(EntityStatus.Completed);
        escalated.Data["holder"]!.GetValue<string>().Should().Be("worker-1");
    }

    [Fact]
    public async Task Terminal_state_runs_activity_and_closes_when_settled_without_or_with_event()
    {
        WriteDefinition("workspace", TerminalActivityChartJson);

        await using var host = await StartHost();
        var dispatcher = host.Services.GetRequiredService<IStatechartDispatcher>();
        var store = host.Services.GetRequiredService<IEntityStore>();

        // Case 1: terminal activity completes with payload and NO event.
        var id1 = PseudoKey.New().ToString();
        await dispatcher.Create(id1, "workspace", 1, new JsonObject());
        await dispatcher.Dispatch(id1, new StateEvent("finish.no-event"));

        var archived = await PollUntil(
            () => store.Load(id1),
            e => e is not null && e.Status == EntityStatus.Completed,
            ScaleTimeout(TimeSpan.FromSeconds(10)));

        archived.State.Should().Be("archived");
        archived.ClosedAt.Should().NotBeNull();
        archived.Data["cleanedUp"]!.GetValue<bool>().Should().BeTrue();

        // Case 2: terminal activity completes WITH an event (and payload) and closes the entity.
        var id2 = PseudoKey.New().ToString();
        await dispatcher.Create(id2, "workspace", 1, new JsonObject());
        await dispatcher.Dispatch(id2, new StateEvent("finish.with-event"));

        var purged = await PollUntil(
            () => store.Load(id2),
            e => e is not null && e.Status == EntityStatus.Completed,
            ScaleTimeout(TimeSpan.FromSeconds(10)));

        purged.State.Should().Be("purged");
        purged.ClosedAt.Should().NotBeNull();
        purged.Data["purged"]!.GetValue<bool>().Should().BeTrue();
    }

    [Fact]
    public async Task Startup_recovery_relaunches_orphaned_terminal_state_activity_and_closes_entity()
    {
        WriteDefinition("workspace", TerminalActivityChartJson);
        var entityId = PseudoKey.New().ToString();

        // Simulate a host crash while an entity was InProgress inside terminal state "archived".
        var seedStore = new FileSystemEntityStore(EntitiesDir);
        seedStore.Create(new EntityInstance
        {
            Id = entityId,
            EntityType = "workspace",
            DefinitionId = "workspace",
            DefinitionVersion = 1,
            State = "archived",
            Status = EntityStatus.InProgress,
            Data = new JsonObject(),
            Seq = 1,
            CreatedUtc = DateTime.UtcNow,
        });

        await using var host = await StartHost();
        var store = host.Services.GetRequiredService<IEntityStore>();

        var closed = await PollUntil(
            () => store.Load(entityId),
            e => e is not null && e.Status == EntityStatus.Completed,
            ScaleTimeout(TimeSpan.FromSeconds(10)));

        closed.State.Should().Be("archived");
        closed.ClosedAt.Should().NotBeNull();
        closed.Data["cleanedUp"]!.GetValue<bool>().Should().BeTrue();
    }

    private void WriteDefinition(string id, string json) =>
        FileSystemPathGuard.AtomicWriteText(Path.Combine(DefinitionsDir, id, "v1.json"), json);

    private async Task<HostHandle> StartHost()
    {
        var services = new ServiceCollection();
        services.AddLogging();

        services.AddFileSystemPersistence(
            entitiesDirectory: EntitiesDir,
            definitionsDirectory: DefinitionsDir,
            pollInterval: TimeSpan.FromMilliseconds(50));

        services.AddSingleton<IBinderRegistry>(new BinderRegistry());
        services.AddSingleton<IStepSchemaProvider>(new StepSchemaProvider());
        services.AddSingleton<IStepErrorPolicyStore>(new StepErrorPolicyStore());
        services.AddSingleton<IStepTypeRegistry>(new StepTypeRegistry(new Dictionary<string, Type>
        {
            ["record-settle-payload"] = typeof(RecordSettlePayloadStep),
            ["terminal-cleanup-no-event"] = typeof(TerminalCleanupNoEventStep),
            ["terminal-cleanup-with-event"] = typeof(TerminalCleanupWithEventStep),
        }));
        services.AddSingleton<ShokuninDefinitionLoader>();
        services.AddSingleton<StepErrorPolicyEnforcer>();
        services.AddTransient<RecordSettlePayloadStep>();
        services.AddTransient<TerminalCleanupNoEventStep>();
        services.AddTransient<TerminalCleanupWithEventStep>();

        services.AddSingleton<StatechartLoader>();
        services.AddSingleton<StatechartCatalog>(sp => new StatechartCatalog(
            sp.GetRequiredService<IDefinitionTextResolver>(),
            sp.GetRequiredService<StatechartLoader>(),
            sp.GetRequiredService<IBinderRegistry>().Resolve("jmespath")));
        services.AddSingleton<Func<DateTimeOffset>>(() => DateTimeOffset.UtcNow);
        services.AddSingleton<IStatechartDispatcher, StatechartDispatcher>();
        services.AddTransient<ApplyTransitionStep>();
        services.AddTransient<EnterStateStep>();
        services.AddTransient<PublishEventStep>();
        services.AddTransient<EscalationDispatchStep>();
        services.AddSingleton<IActivityLauncher, WorkflowActivityLauncher>();
        services.AddSingleton<ActivityOutcomeDispatcher>();
        services.AddSingleton<ActivityLifecycleSubscriber>();
        services.AddSingleton<ActivityStartupRecovery>();
        services.AddSingleton<DeadlineStartupRecovery>();

        var factory = new ValidatingPersistenceServiceProviderFactory(
            new DefaultServiceProviderFactory(new ServiceProviderOptions
            {
                ValidateScopes = true,
                ValidateOnBuild = true,
            }),
            requireProvider: true);

        var sp = (ServiceProvider)factory.CreateServiceProvider(factory.CreateBuilder(services));

        using (var scope = sp.CreateScope())
        {
            foreach (var init in scope.ServiceProvider.GetServices<ISchemaInitializer>())
            {
                await init.Initialize(CancellationToken.None);
            }
        }

        var registry = sp.GetRequiredService<IWorkflowRegistry>();
        registry.RegisterWorkflow(TransitionWorkflow.Build());
        registry.RegisterWorkflow(EscalationTimerWorkflow.Build());
        registry.RegisterWorkflow(EscalationBridgeWorkflow.Build());

        registry.RegisterWorkflow(BuildSingleStepWorkflow<RecordSettlePayloadStep>("settle-no-event-wf"));
        registry.RegisterWorkflow(BuildSingleStepWorkflow<TerminalCleanupNoEventStep>("terminal-no-event-wf"));
        registry.RegisterWorkflow(BuildSingleStepWorkflow<TerminalCleanupWithEventStep>("terminal-with-event-wf"));

        var workflowHost = sp.GetRequiredService<IWorkflowHost>();
        await workflowHost.StartAsync(CancellationToken.None);
        sp.GetRequiredService<ActivityLifecycleSubscriber>().Subscribe();
        await sp.GetRequiredService<ActivityStartupRecovery>().RecoverOrphanedActivities(CancellationToken.None);
        await sp.GetRequiredService<DeadlineStartupRecovery>().RecoverOrphanedDeadlines(CancellationToken.None);

        return new HostHandle(sp, workflowHost);
    }

    private static WorkflowDefinition BuildSingleStepWorkflow<TStep>(string id) where TStep : IStepBody
    {
        var def = new WorkflowDefinition
        {
            Id = id,
            Version = 1,
            DataType = typeof(JsonObject),
        };
        def.Steps.Add(new WorkflowStep<TStep>
        {
            Id = 0,
            Name = "run",
            ExternalId = "run",
            ErrorBehavior = WorkflowErrorHandling.Terminate,
        });
        return def;
    }

    private static TimeSpan ScaleTimeout(TimeSpan baseTimeout)
    {
        var raw = Environment.GetEnvironmentVariable("SHOKUNIN_TEST_TIMEOUT_SCALE");
        return double.TryParse(raw, System.Globalization.CultureInfo.InvariantCulture, out var scale) && scale > 0
            ? TimeSpan.FromTicks((long)(baseTimeout.Ticks * scale))
            : baseTimeout;
    }

    private static async Task<EntityInstance> PollUntil(
        Func<EntityInstance?> load,
        Func<EntityInstance?, bool> predicate,
        TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        EntityInstance? last = null;
        while (DateTimeOffset.UtcNow < deadline)
        {
            last = load();
            if (predicate(last))
            {
                return last!;
            }

            await Task.Delay(50);
        }

        throw new TimeoutException(
            $"Condition not met within {timeout}. Last entity state: '{last?.State ?? "<missing>"}', "
            + $"status: '{last?.Status.ToString() ?? "<missing>"}', seq: {last?.Seq}.");
    }

    private sealed class HostHandle(ServiceProvider services, IWorkflowHost host) : IAsyncDisposable
    {
        public ServiceProvider Services { get; } = services;

        public async ValueTask DisposeAsync()
        {
            try
            {
                await host.StopAsync(CancellationToken.None);
            }
            catch
            {
                // WorkflowCore's LifeCycleEventPublisher.Stop() is not idempotent during shutdown.
            }

            await Services.DisposeAsync();
        }
    }
}
