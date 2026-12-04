using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Shokunin.Persistence.Abstractions;
using Shokunin.Statecharts.Definition;
using Shokunin.Statecharts.Durable;
using Shokunin.Statecharts.Runtime;
using Shokunin.Workflows.Binding;
using Shokunin.Workflows.ErrorHandling;
using Shokunin.Workflows.Loading;
using Shokunin.Workflows.Schemas;
using Shokunin.Workflows.Steps;
using WorkflowCore.Interface;
using Xunit;

namespace Shokunin.Persistence.FileSystem.Tests;

/// <summary>
/// End-to-end proof of the single-user desktop/local-app Workflows + FileSystem stack registered
/// via <see cref="FileSystemPersistenceRegistration.AddFileSystemPersistence"/>: WorkflowCore runs
/// in-memory, entities and statechart definitions live as JSON files on disk, and entity state +
/// transition logs survive a full host restart.
/// </summary>
public sealed class FileSystemWorkflowDispatchTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"shokunin_desktop_host_{Guid.NewGuid():N}");
    private string EntitiesDir => Path.Combine(_root, "entities");
    private string DefinitionsDir => Path.Combine(_root, "definitions");

    private const string OrderStatechartJson = """
    {
      "entityType": "order",
      "version": 1,
      "initial": "draft",
      "states": {
        "draft": {
          "on": {
            "submit": [ { "to": "processing" } ]
          }
        },
        "processing": {
          "activity": "validate-order",
          "on": {
            "processing.succeeded": [ { "to": "review" } ]
          }
        },
        "review": {
          "on": {
            "approve": [ { "to": "completed" } ]
          }
        },
        "completed": { "terminal": true }
      }
    }
    """;

    private const string ValidateOrderWorkflowJson = """
    {
      "id": "validate-order",
      "version": 1,
      "metadata": { "displayName": "Test Workflow", "description": "Test workflow.", "category": "Test" },
      "steps": [
        {
          "id": "check",
          "stepType": "mark-validated",
          "input": { "entityId": "$.entityId" }
        }
      ]
    }
    """;

    public sealed record ValidateInput(string EntityId);
    public sealed record ValidateOutput(string Event, JsonObject Payload);

    public sealed class MarkValidatedStep : SchemaStep<ValidateInput, ValidateOutput>, Shokunin.Workflows.Metadata.IStepMetadata
    {
        public static Shokunin.Workflows.Metadata.StepMetadata Metadata { get; } = new("MarkValidatedStep", "Test step MarkValidatedStep.", "Test");

        protected override Task<ValidateOutput> Execute(ValidateInput input, IStepExecutionContext ctx) =>
            Task.FromResult(new ValidateOutput(
                "processing.succeeded",
                new JsonObject { ["validated"] = true }));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public async Task Dispatches_statechart_with_in_memory_workflow_activity_and_survives_host_restart()
    {
        FileSystemPathGuard.AtomicWriteText(
            Path.Combine(DefinitionsDir, "order", "v1.json"),
            OrderStatechartJson);

        var entityId = PseudoKey.New().ToString();

        // --- Host 1: create entity, submit, run activity workflow -> reaches "review" on disk ---
        await using (var host1 = await StartDesktopHost())
        {
            var dispatcher = host1.Services.GetRequiredService<IStatechartDispatcher>();

            await dispatcher.Create(entityId, "order", 1, new JsonObject { ["customer"] = "acme" });
            var submitOutcome = await dispatcher.Dispatch(
                entityId,
                new StateEvent("submit", new JsonObject(), By: "user:alice"));

            submitOutcome.Should().Be(DispatchOutcome.Transitioned);

            var reviewed = await PollUntilState(
                host1.Services.GetRequiredService<IEntityStore>(),
                entityId,
                expectedState: "review",
                timeout: TimeSpan.FromSeconds(10));

            reviewed.Status.Should().Be(EntityStatus.WaitingOnHuman);
            reviewed.Seq.Should().Be(2);
            File.Exists(Path.Combine(EntitiesDir, $"{entityId}.json")).Should().BeTrue();
        }

        // --- Host 2: fresh in-memory WorkflowCore host over the SAME Git folder resumes from "review" ---
        await using (var host2 = await StartDesktopHost())
        {
            var store = host2.Services.GetRequiredService<IEntityStore>();
            var beforeApprove = store.Load(entityId);
            beforeApprove.Should().NotBeNull();
            beforeApprove!.State.Should().Be("review");

            var dispatcher = host2.Services.GetRequiredService<IStatechartDispatcher>();
            var approveOutcome = await dispatcher.Dispatch(
                entityId,
                new StateEvent("approve", new JsonObject(), By: "user:bob"));

            approveOutcome.Should().Be(DispatchOutcome.Transitioned);

            var finalEntity = store.Load(entityId)!;
            finalEntity.State.Should().Be("completed");
            finalEntity.Status.Should().Be(EntityStatus.Completed);
            finalEntity.Seq.Should().Be(3);

            var log = store.Log(entityId);
            log.Should().HaveCount(3);
            log[0].To.Should().Be("processing");
            log[1].To.Should().Be("review");
            log[2].To.Should().Be("completed");
            log[2].By.Should().Be("user:bob");
        }
    }

    private async Task<DesktopHostHandle> StartDesktopHost()
    {
        var services = new ServiceCollection();
        services.AddLogging();

        // Single call wires WorkflowCore (in-memory), FileSystemEntityStore/Query,
        // InProcessEntityLock, and FileSystemDefinitionTextResolver.
        services.AddFileSystemPersistence(
            entitiesDirectory: EntitiesDir,
            definitionsDirectory: DefinitionsDir,
            pollInterval: TimeSpan.FromMilliseconds(50));

        // Engine services (step registry, loader, catalog, dispatcher, activity spine).
        services.AddSingleton<IBinderRegistry>(new BinderRegistry());
        services.AddSingleton<IStepSchemaProvider>(new StepSchemaProvider());
        services.AddSingleton<IStepErrorPolicyStore>(new StepErrorPolicyStore());
        services.AddSingleton<IStepTypeRegistry>(new StepTypeRegistry(new Dictionary<string, Type>
        {
            ["mark-validated"] = typeof(MarkValidatedStep),
        }));
        services.AddSingleton<ShokuninDefinitionLoader>();
        services.AddSingleton<StepErrorPolicyEnforcer>();
        services.AddTransient<MarkValidatedStep>();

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

        // Validate persistence registrations at build time, mirroring HostComposition.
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

        var loader = sp.GetRequiredService<ShokuninDefinitionLoader>();
        registry.RegisterWorkflow(loader.Load(ValidateOrderWorkflowJson));

        var workflowHost = sp.GetRequiredService<IWorkflowHost>();
        await workflowHost.StartAsync(CancellationToken.None);
        sp.GetRequiredService<ActivityLifecycleSubscriber>().Subscribe();
        await sp.GetRequiredService<ActivityStartupRecovery>().RecoverOrphanedActivities(CancellationToken.None);

        return new DesktopHostHandle(sp, workflowHost);
    }

    [Fact]
    public async Task Startup_recovery_relaunches_orphaned_in_progress_activity_and_skips_already_running_ones()
    {
        FileSystemPathGuard.AtomicWriteText(
            Path.Combine(DefinitionsDir, "order", "v1.json"),
            OrderStatechartJson);

        var entityId = PseudoKey.New().ToString();

        // Simulate an entity left InProgress in "processing" on disk after a crash killed Host 1
        // before "validate-order" completed (no WorkflowCore instance exists in memory on Host 2).
        var seedStore = new FileSystemEntityStore(EntitiesDir);
        seedStore.Create(new EntityInstance
        {
            Id = entityId,
            EntityType = "order",
            DefinitionId = "order",
            DefinitionVersion = 1,
            State = "processing",
            Status = EntityStatus.InProgress,
            Data = new JsonObject { ["customer"] = "acme" },
            Seq = 1,
            CreatedUtc = DateTime.UtcNow,
        });

        await using var host = await StartDesktopHost();

        var recovered = await PollUntilState(
            host.Services.GetRequiredService<IEntityStore>(),
            entityId,
            expectedState: "review",
            timeout: TimeSpan.FromSeconds(10));

        recovered.Status.Should().Be(EntityStatus.WaitingOnHuman);
        recovered.Seq.Should().Be(2);

        // Calling startup recovery again after the entity has moved on is a safe no-op.
        var secondPass = await host.Services
            .GetRequiredService<ActivityStartupRecovery>()
            .RecoverOrphanedActivities(CancellationToken.None);
        secondPass.Should().Be(0);
    }

    private static async Task<EntityInstance> PollUntilState(
        IEntityStore store,
        string entityId,
        string expectedState,
        TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            var current = store.Load(entityId);
            if (current is not null && current.State == expectedState)
            {
                return current;
            }

            await Task.Delay(50);
        }

        throw new TimeoutException(
            $"Entity '{entityId}' did not reach state '{expectedState}' within {timeout}. " +
            $"Current state: '{store.Load(entityId)?.State ?? "<missing>"}'.");
    }

    private sealed class DesktopHostHandle(ServiceProvider services, IWorkflowHost host) : IAsyncDisposable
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
