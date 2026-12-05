using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shokunin.Persistence.Abstractions;
using Shokunin.Statecharts.Definition;
using Shokunin.Statecharts.Durable;
using Shokunin.Statecharts.Runtime;
using Shokunin.Workflows.Binding;
using Shokunin.Workflows.ErrorHandling;
using Shokunin.Workflows.Loading;
using Shokunin.Workflows.Metadata;
using Shokunin.Workflows.Schemas;
using Shokunin.Workflows.Steps;
using WorkflowCore.Interface;
using WorkflowCore.Models;
using Xunit;

namespace Shokunin.Persistence.Sqlite.Tests;

/// <summary>
/// Proves end-to-end durable WorkflowCore + Statechart execution over a real SQLite file using
/// <see cref="SqlitePersistenceRegistration.AddSqlitePersistence"/> and
/// <see cref="WorkflowCoreJsonNodeSerializer"/>, including survival across a full host restart.
/// </summary>
public sealed class SqliteWorkflowDurableTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"shokunin_sqlite_wf_{Guid.NewGuid():N}");
    private string DbPath => Path.Combine(_directory, "shokunin.db");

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
          "input": { "entityId": "$.entityId" },
          "output": { "event": "$.event", "payload": "$.payload" }
        }
      ]
    }
    """;

    public SqliteWorkflowDurableTests()
    {
        Directory.CreateDirectory(_directory);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    [Fact]
    public async Task Workflow_and_statechart_persist_durably_in_one_Sqlite_file_across_restart()
    {
        var entityId = PseudoKey.New().ToString();
        string workflowId;

        await using (var host1 = await StartHost())
        {
            var workflowHost = host1.Services.GetRequiredService<IWorkflowHost>();
            workflowId = await workflowHost.StartWorkflow(
                "validate-order",
                1,
                new JsonObject { ["entityId"] = "standalone-wf" });

            var completed = await PollUntilWorkflowComplete(workflowHost, workflowId, TimeSpan.FromSeconds(10));
            completed.Status.Should().Be(WorkflowStatus.Complete);
            var wfData = completed.Data.Should().BeOfType<JsonObject>().Subject;
            wfData["event"]!.GetValue<string>().Should().Be("processing.succeeded");

            var dispatcher = host1.Services.GetRequiredService<IStatechartDispatcher>();
            await dispatcher.Create(entityId, "order", 1, new JsonObject { ["customer"] = "acme" });

            var submitOutcome = await dispatcher.Dispatch(
                entityId,
                new StateEvent("submit", new JsonObject(), By: "user:alice"));
            submitOutcome.Should().Be(DispatchOutcome.Transitioned);

            var reviewed = await PollUntilState(host1.Services, entityId, "review", TimeSpan.FromSeconds(10));
            reviewed.Status.Should().Be(EntityStatus.WaitingOnHuman);
            reviewed.Seq.Should().Be(2);
            File.Exists(DbPath).Should().BeTrue();
        }

        // Fresh host instance against the SAME SQLite file: verifies both WorkflowCore's persisted
        // workflow instance AND the statechart entity + transition log survive process restart.
        await using (var host2 = await StartHost())
        {
            var workflowHost = host2.Services.GetRequiredService<IWorkflowHost>();
            var reloadedWf = await workflowHost.PersistenceStore.GetWorkflowInstance(workflowId);
            reloadedWf.Status.Should().Be(WorkflowStatus.Complete);
            reloadedWf.Data.Should().BeOfType<JsonObject>()
                .Which["event"]!.GetValue<string>().Should().Be("processing.succeeded");

            var dispatcher = host2.Services.GetRequiredService<IStatechartDispatcher>();
            var approveOutcome = await dispatcher.Dispatch(
                entityId,
                new StateEvent("approve", new JsonObject(), By: "user:bob"));
            approveOutcome.Should().Be(DispatchOutcome.Transitioned);

            using var scope = host2.Services.CreateScope();
            var store = scope.ServiceProvider.GetRequiredService<IEntityStore>();
            var completedEntity = store.Load(entityId);
            completedEntity.Should().NotBeNull();
            completedEntity!.State.Should().Be("completed");
            completedEntity.Status.Should().Be(EntityStatus.Completed);
            completedEntity.Seq.Should().Be(3);

            var log = store.Log(entityId);
            log.Should().HaveCount(3);
            log[2].By.Should().Be("user:bob");
        }
    }

    private async Task<HostHandle> StartHost()
    {
        var services = new ServiceCollection();
        services.AddLogging(b => b.SetMinimumLevel(LogLevel.Warning));
        services.AddSqlitePersistence(DbPath, pollInterval: TimeSpan.FromMilliseconds(50));

        services.AddSingleton<IDefinitionTextResolver>(new StaticDefinitionResolver(OrderStatechartJson));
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

        return new HostHandle(sp, workflowHost);
    }

    private static async Task<WorkflowInstance> PollUntilWorkflowComplete(
        IWorkflowHost host, string workflowId, TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            var instance = await host.PersistenceStore.GetWorkflowInstance(workflowId);
            if (instance.Status is WorkflowStatus.Complete or WorkflowStatus.Terminated)
            {
                return instance;
            }

            await Task.Delay(50);
        }

        throw new TimeoutException($"Workflow '{workflowId}' did not finish within {timeout}.");
    }

    private static async Task<EntityInstance> PollUntilState(
        IServiceProvider services, string entityId, string expectedState, TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            using var scope = services.CreateScope();
            var current = scope.ServiceProvider.GetRequiredService<IEntityStore>().Load(entityId);
            if (current is not null && current.State == expectedState)
            {
                return current;
            }

            await Task.Delay(50);
        }

        throw new TimeoutException($"Entity '{entityId}' did not reach state '{expectedState}' within {timeout}.");
    }

    public sealed record ValidateInput(string EntityId);
    public sealed record ValidateOutput(string Event, JsonObject Payload);

    public sealed class MarkValidatedStep : SchemaStep<ValidateInput, ValidateOutput>, IStepMetadata
    {
        public static StepMetadata Metadata { get; } = new("MarkValidatedStep", "Test step MarkValidatedStep.", "Test");

        protected override Task<ValidateOutput> Execute(ValidateInput input, IStepExecutionContext ctx) =>
            Task.FromResult(new ValidateOutput(
                "processing.succeeded",
                new JsonObject { ["validated"] = true }));
    }

    private sealed class StaticDefinitionResolver(string text) : IDefinitionTextResolver
    {
        public Task<string?> Resolve(string definitionId, int version, CancellationToken ct) =>
            Task.FromResult<string?>(definitionId == "order" && version == 1 ? text : null);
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
