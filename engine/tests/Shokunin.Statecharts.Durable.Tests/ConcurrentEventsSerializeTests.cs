using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;
using Npgsql;
using Shokunin.Persistence.EntityFramework;
using Shokunin.Persistence.Postgres;
using Shokunin.Statecharts.Definition;
using Shokunin.Statecharts.Durable;
using Shokunin.Statecharts.Runtime;
using Shokunin.Workflows.Binding;
using WorkflowCore.Interface;
using WorkflowCore.Models;
using Xunit;
using Xunit.Abstractions;

namespace Shokunin.Statecharts.Durable.Tests;

/// <summary>
/// Task 10 of the statechart-durability plan -- the concurrency-serialize gate: two valid events for
/// ONE entity, applied concurrently, must serialize with no lost update and no torn read. Plan 2
/// relies on the optimistic <c>seq</c> fence alone (the fenced distributed lock is Plan 3); this test
/// proves the fence rejects the lost update on real Postgres.
/// </summary>
/// <remarks>
/// <para>
/// <b>Absent the Plan 3 lock, this is acceptable, not transparent, serialization.</b> The loser's
/// <see cref="ApplyTransitionStep"/> surfaces <see cref="ConcurrencyException"/> and -- per Task 10's
/// <see cref="TransitionWorkflow"/> <c>ErrorBehavior=Terminate</c> choice -- that instance ends
/// <see cref="WorkflowStatus.Terminated"/> rather than transparently retrying onto the winner's new
/// state. That is the CORRECT, documented Plan 2 behavior: the entity row is never torn or
/// double-written, but the loser's event is simply dropped, not silently re-applied. Plan 3's fenced
/// lock is what turns this into transparent serialization (the loser blocks, then applies cleanly
/// onto the new state, instead of failing) -- a throughput/UX improvement, not a correctness one --
/// and <see cref="TransparentSerializeTests"/> is the proof that it does: driven through the
/// lock-wired <see cref="StatechartDispatcher"/> instead of raw <c>host.StartWorkflow</c>, the SAME
/// shape of concurrent-valid-events race ends with BOTH applying (<c>seq=2</c>, two logged hops,
/// neither instance <see cref="WorkflowStatus.Terminated"/>) instead of one dropping here.
/// Correctness -- the thing THIS test proves -- already holds under the bare <c>seq</c> fence alone.
/// </para>
/// <para>
/// <b>Forcing the race deterministically.</b> workflow-core's <c>WorkflowConsumer</c> dispatches
/// dequeued, runnable instances to up to <c>Math.Max(Environment.ProcessorCount, 4)</c> concurrent
/// worker tasks by default (decompile-confirmed, <c>WorkflowOptions.MaxConcurrentWorkflows</c>/
/// <c>QueueConsumer.Execute</c>, WorkflowCore.dll 3.14.0), so two <see cref="TransitionWorkflow"/>
/// instances for the SAME entity genuinely CAN run concurrently -- but nothing guarantees they will
/// both load the entity at the SAME pre-write <c>seq</c> rather than happening to run one after the
/// other. <see cref="RacingEntityStore"/> (an <see cref="IEntityStore"/> decorator swapped in for
/// <see cref="EfEntityStore"/> in this test's DI container only) closes that gap: it blocks the FIRST
/// TWO <c>Load</c> calls for the racing entity id on a two-party <see cref="Barrier"/> until both have
/// arrived, then releases both together. Since <see cref="ApplyTransitionStep.RunAsync"/> calls
/// <c>Load</c> before it resolves or writes anything, this guarantees both instances read the entity
/// at the identical pre-write <c>seq</c> before either one attempts its write -- the genuine race the
/// brief calls for, forced deterministically rather than hoped for via timing. All Load calls past the
/// first two (e.g. <see cref="EnterStateStep"/>'s own Load, or this test's own polling) pass straight
/// through, un-gated.
/// </para>
/// <para>
/// <b>Two valid events, not one repeated.</b> The entity is seeded in <c>feature.statechart.json</c>'s
/// <c>build</c> state (<c>riskLevel: high</c>), which accepts TWO different events from that one
/// state: <c>build.succeeded</c> (guarded, routes to <c>test</c> for a high-risk feature) and
/// <c>build.failed</c> (unconditional self-loop back to <c>build</c>). Both resolve to a genuine,
/// distinct transition at <c>seq=0</c> -- exactly the "two valid events... race" scenario the task
/// brief describes, and closer to a real double-submit than dispatching the same event twice.
/// </para>
/// </remarks>
public class ConcurrentEventsSerializeTests : IClassFixture<PostgresFixture>
{
    private readonly PostgresFixture _fixture;
    private readonly ITestOutputHelper _output;

    public ConcurrentEventsSerializeTests(PostgresFixture fixture, ITestOutputHelper output)
    {
        _fixture = fixture;
        _output = output;
    }

    // TEMPORARY DIAGNOSTIC INSTRUMENTATION (issue: CI-only stall of this test). Writes to the xunit
    // output sink -- which the console logger prints for a failing test -- and to stdout as a
    // fallback. Revert this whole block, the ITestOutputHelper constructor parameter, the
    // DiagnosticLoggerProvider, the RacingGate trace, and the DumpStallEvidence call once the CI
    // evidence has been collected.
    private void Diag(string line)
    {
        _output.WriteLine(line);
        Console.WriteLine(line);
    }

    // ------------------------------------------------------------------------------------------
    // The race-forcing test doubles.
    // ------------------------------------------------------------------------------------------

    /// <summary>
    /// A two-party rendezvous, keyed to one entity id: the first two <see cref="IEntityStore.Load"/>
    /// calls for that id block until both have arrived, then release together. Every call after the
    /// first two is a no-op pass-through. Registered as a DI SINGLETON so its state (the counter, the
    /// <see cref="Barrier"/>) is shared across the per-scope <see cref="RacingEntityStore"/> instances
    /// each <see cref="ApplyTransitionStep"/> resolves through its own fresh
    /// <see cref="IServiceScopeFactory"/> scope.
    /// </summary>
    private sealed class RacingGate(string entityId)
    {
        private readonly Barrier _barrier = new(2);
        private int _armed;

        /// <summary>TEMPORARY DIAGNOSTIC: arrival and release records for the CI stall investigation.</summary>
        public ConcurrentQueue<string> Trace { get; } = new();

        public void MaybeBlock(string id)
        {
            if (id == entityId)
            {
                var arrival = Interlocked.Increment(ref _armed);
                if (arrival <= 2)
                {
                    Trace.Enqueue(
                        $"{DateTimeOffset.UtcNow:O} arrival #{arrival} entering barrier "
                        + $"(thread {Environment.CurrentManagedThreadId}).");
                    var released = _barrier.SignalAndWait(TestTimeouts.ToFinish(TimeSpan.FromSeconds(20)));
                    Trace.Enqueue(
                        $"{DateTimeOffset.UtcNow:O} arrival #{arrival} left barrier, released={released} "
                        + $"(false means the barrier wait TIMED OUT).");
                }
                else
                {
                    Trace.Enqueue($"{DateTimeOffset.UtcNow:O} arrival #{arrival} passed through un-gated.");
                }
            }
        }
    }

    /// <summary>
    /// An <see cref="IEntityStore"/> decorator over a real, scope-owned <see cref="EfEntityStore"/>:
    /// every other member delegates straight through unchanged; <see cref="Load"/> alone consults the
    /// shared <see cref="RacingGate"/> first. This is what makes the race deterministic instead of a
    /// timing gamble -- see this class's remarks.
    /// </summary>
    private sealed class RacingEntityStore(EfEntityStore inner, RacingGate gate) : IEntityStore
    {
        public EntityInstance? Load(string id)
        {
            gate.MaybeBlock(id);
            return inner.Load(id);
        }

        public void Create(EntityInstance entity) => inner.Create(entity);
        public void Save(EntityInstance entity) => inner.Save(entity);
        public void AppendLog(TransitionRecord record) => inner.AppendLog(record);
        public void SaveWithLog(EntityInstance entity, TransitionRecord record) => inner.SaveWithLog(entity, record);
        public System.Collections.Generic.IReadOnlyList<TransitionRecord> Log(string id) => inner.Log(id);
    }

    /// <summary>A launcher that does nothing -- this test asserts on the entity row and transition
    /// log only, never on activity launches, so no observable side effect is needed here.</summary>
    private sealed class NoOpActivityLauncher : IActivityLauncher
    {
        public Task Launch(string activityId, EntityInstance entity) => Task.CompletedTask;
    }

    /// <summary>
    /// TEMPORARY DIAGNOSTIC: buffers every log line this test's host emits (the engine's own
    /// ILogger calls and workflow-core's) so the stall dump can replay them. Buffered rather than
    /// written straight through, because a background workflow-core thread logging after the test
    /// method returns would throw on a closed <see cref="ITestOutputHelper"/>. Scoped to this one
    /// test's container; no shared fixture is touched.
    /// </summary>
    private sealed class DiagnosticLoggerProvider : ILoggerProvider
    {
        public ConcurrentQueue<string> Lines { get; } = new();

        public ILogger CreateLogger(string categoryName) => new DiagnosticLogger(categoryName, Lines);

        public void Dispose() { }

        private sealed class DiagnosticLogger(string category, ConcurrentQueue<string> lines) : ILogger
        {
            public IDisposable BeginScope<TState>(TState state) where TState : notnull => NullScope.Instance;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(
                LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                var line = $"{DateTimeOffset.UtcNow:O} [{logLevel}] {category}: {formatter(state, exception)}";
                if (exception is not null)
                {
                    line += Environment.NewLine + "        EXCEPTION: " + exception;
                }

                lines.Enqueue(line);
            }
        }

        private sealed class NullScope : IDisposable
        {
            public static readonly NullScope Instance = new();
            public void Dispose() { }
        }
    }

    // ------------------------------------------------------------------------------------------
    // Host construction -- mirrors DurableTransitionTests.BuildHost, minus the loader plumbing
    // (this test needs no observer workflow), with IEntityStore swapped for the racing decorator.
    // ------------------------------------------------------------------------------------------

    private static ServiceProvider BuildHost(
        string connectionString, StatechartDefinition def, IPathBinder binder, RacingGate gate,
        DiagnosticLoggerProvider diagnosticLogs)
    {
        var services = new ServiceCollection();
        // TEMPORARY DIAGNOSTIC: was `services.AddLogging()`. Debug level so workflow-core's own
        // step-execution and error logging is captured alongside the engine's (ADR-0024).
        services.AddLogging(b =>
        {
            b.SetMinimumLevel(LogLevel.Debug);
            // EF Core's own Debug logging is one SQL command dump per poll; it would bury
            // workflow-core's execution and error logging, which is what this dump is for.
            b.AddFilter("Microsoft.EntityFrameworkCore", LogLevel.Warning);
            b.AddFilter("Npgsql", LogLevel.Warning);
            b.AddProvider(diagnosticLogs);
        });
        services.AddPostgresPersistence(connectionString, pollInterval: TimeSpan.FromMilliseconds(250));

        services.AddSingleton(def);
        services.AddSingleton(binder);
        services.AddSingleton(new TransitionResolver(binder));
        services.AddSingleton(new DataSchemaValidator(def.DataSchema));
        services.AddSingleton<Func<DateTimeOffset>>(() => DateTimeOffset.UtcNow);
        services.AddSingleton<IActivityLauncher, NoOpActivityLauncher>();

        // The footgun (Task 4): every hand-built, DI-dependent step type TransitionWorkflow
        // references MUST be registered explicitly, or workflow-core silently stalls the instance.
        services.AddTransient<ApplyTransitionStep>();
        services.AddTransient<EnterStateStep>();

        // Overrides AddPostgresPersistence's own `services.AddScoped<IEntityStore, EfEntityStore>()`
        // (last registration wins for a single GetRequiredService<IEntityStore>() resolution) with the
        // race-forcing decorator. Still one EfEntityStore per scope (over that scope's own
        // StatechartDbContext) underneath -- only Load()'s timing is altered, nothing about how a
        // write is fenced or committed.
        services.AddSingleton(gate);
        services.AddScoped<IEntityStore>(sp => new RacingEntityStore(
            new EfEntityStore(sp.GetRequiredService<StatechartDbContext>(), new NpgsqlUniqueViolationClassifier()),
            sp.GetRequiredService<RacingGate>()));

        // ValidateScopes: true -- proves IEntityStore is resolved through a fresh scope inside each
        // step (not captured as a singleton), since EfEntityStore/StatechartDbContext are Scoped.
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    [Fact]
    public async Task Two_concurrent_valid_events_on_one_entity_serialize_via_the_seq_fence_no_lost_update()
    {
        var connectionString = TestDb.NewIsolatedConnectionString(_fixture.ConnectionString);

        var loader = new StatechartLoader();
        var json = File.ReadAllText(Path.Combine("fixtures", "feature.statechart.json"));
        var def = loader.Load(json);
        var binder = new BinderRegistry().Resolve("jmespath");

        var gate = new RacingGate("f1");
        var diagnosticLogs = new DiagnosticLoggerProvider();
        using var provider = BuildHost(connectionString, def, binder, gate, diagnosticLogs);

        using (var schemaScope = provider.CreateScope())
        {
            var db = schemaScope.ServiceProvider.GetRequiredService<StatechartDbContext>();
            await new EfSchemaInitializer<StatechartDbContext>(db, StatechartSchema.ProbeTable)
                .Initialize(CancellationToken.None);
        }

        // Seed directly in "build" (seq=0, riskLevel=high) -- Create() is never gated by RacingGate,
        // only Load() is, so seeding is unaffected by the race machinery.
        using (var seedScope = provider.CreateScope())
        {
            var store = seedScope.ServiceProvider.GetRequiredService<IEntityStore>();
            store.Create(new EntityInstance
            {
                Id = "f1",
                EntityType = "feature",
                State = "build",
                Status = EntityStatus.InProgress,
                Data = new JObject { ["title"] = "Some feature", ["riskLevel"] = "high" },
                Seq = 0,
            });
        }

        var host = provider.GetRequiredService<IWorkflowHost>();
        var registry = provider.GetRequiredService<IWorkflowRegistry>();
        var persistence = provider.GetRequiredService<IPersistenceProvider>();

        registry.RegisterWorkflow(TransitionWorkflow.Build());

        host.Start();
        try
        {
            // Two DIFFERENT valid events from "build": build.succeeded (high-risk -> test) and
            // build.failed (-> build, self-loop). Both resolve against seq=0 -- RacingEntityStore
            // (via `gate`) forces both ApplyTransitionSteps to actually load at that same seq before
            // either can write, regardless of which StartWorkflow call the host schedules first.
            var instanceAId = await host.StartWorkflow(TransitionWorkflow.Id, new StateEventInput
            {
                EntityId = "f1",
                Type = "build.succeeded",
                By = "user:a",
            });
            var instanceBId = await host.StartWorkflow(TransitionWorkflow.Id, new StateEventInput
            {
                EntityId = "f1",
                Type = "build.failed",
                By = "user:b",
            });

            var instanceA = await Poll.UntilComplete(persistence, instanceAId, TestTimeouts.ToFinish(TimeSpan.FromSeconds(20)));
            var instanceB = await Poll.UntilComplete(persistence, instanceBId, TestTimeouts.ToFinish(TimeSpan.FromSeconds(20)));

            // TEMPORARY DIAGNOSTIC: dump workflow-core's own per-instance state, the entity row, the
            // transition log, workflow-core's persisted execution errors, and the captured log lines.
            // xunit prints this sink for a FAILING test, which is exactly when it is needed.
            DumpStallEvidence(
                provider, persistence, connectionString, gate, diagnosticLogs,
                ("A build.succeeded user:a", instanceA), ("B build.failed user:b", instanceB));

            // Exactly one instance actually wrote (Complete, having run ApplyTransition AND
            // EnterState); the other's ApplyTransitionStep hit the stale-seq fence
            // (ConcurrencyException) and, per Task 10's ErrorBehavior=Terminate, ended
            // Terminated -- it dropped cleanly rather than corrupting the row or retrying forever.
            var statuses = new[] { instanceA.Status, instanceB.Status };
            statuses.Should().Contain(WorkflowStatus.Complete);
            statuses.Should().Contain(WorkflowStatus.Terminated);
            statuses.Count(s => s == WorkflowStatus.Complete).Should().Be(1);
            statuses.Count(s => s == WorkflowStatus.Terminated).Should().Be(1);

            using var finalScope = provider.CreateScope();
            var finalStore = finalScope.ServiceProvider.GetRequiredService<IEntityStore>();
            var entity = finalStore.Load("f1");
            var log = finalStore.Log("f1");

            entity.Should().NotBeNull();

            // The core assertions: exactly ONE write landed (seq advanced by exactly one hop -- NEVER
            // seq==2, which two blind concurrent writes would have produced), exactly ONE log entry
            // for the winner (no lost update, no duplicate), and the persisted row's state matches
            // that single logged hop exactly (no torn/corrupt row straddling two transitions).
            entity!.Seq.Should().Be(1);
            log.Should().HaveCount(1);
            log[0].From.Should().Be("build");
            log[0].To.Should().Be(entity.State);
            entity.State.Should().BeOneOf("test", "build");

            // The winner is internally consistent with whichever event actually landed.
            if (entity.State == "test")
            {
                log[0].Event.Should().Be("build.succeeded");
                log[0].By.Should().Be("user:a");
                entity.Status.Should().Be(EntityStatus.InProgress);
            }
            else
            {
                log[0].Event.Should().Be("build.failed");
                log[0].By.Should().Be("user:b");
                entity.Status.Should().Be(EntityStatus.InProgress);
            }
        }
        finally
        {
            host.Stop();
        }
    }

    // ----------------------------------------------------------------------------------------------
    // TEMPORARY DIAGNOSTIC INSTRUMENTATION -- revert with the rest of this investigation's changes.
    // ----------------------------------------------------------------------------------------------

    /// <summary>
    /// Dumps everything needed to tell a stalled instance from a slow one: workflow-core's own
    /// per-instance state (status, next execution, and every execution pointer's activity, status,
    /// sleep-until and retry count), workflow-core's persisted execution errors, the entity row and
    /// its transition log, the race-gate trace, and the host's captured log lines.
    /// </summary>
    private void DumpStallEvidence(
        IServiceProvider provider, IPersistenceProvider persistence, string connectionString,
        RacingGate gate, DiagnosticLoggerProvider diagnosticLogs,
        params (string Label, WorkflowInstance Instance)[] instances)
    {
        Diag("=================== STALL DIAGNOSTICS (temporary instrumentation) ===================");
        Diag($"dumped at {DateTimeOffset.UtcNow:O}, processors={Environment.ProcessorCount}, "
             + $"timeout scale env='{Environment.GetEnvironmentVariable("SHOKUNIN_TEST_TIMEOUT_SCALE")}'");

        foreach (var (label, polled) in instances)
        {
            WorkflowInstance instance;
            try
            {
                instance = persistence.GetWorkflowInstance(polled.Id).GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                Diag($"--- instance {label}: re-read failed: {ex}");
                instance = polled;
            }

            Diag($"--- instance {label}");
            Diag($"    Id={instance.Id} Reference={instance.Reference ?? "<null>"} Status={instance.Status} "
                 + $"Version={instance.Version} Definition={instance.WorkflowDefinitionId}");
            Diag($"    CreateTime={instance.CreateTime:O} CompleteTime={instance.CompleteTime:O} "
                 + $"NextExecution={instance.NextExecution?.ToString() ?? "<null>"} "
                 + $"(NextExecution is a UTC ticks value; now={DateTime.UtcNow.Ticks})");
            Diag(instance.Data is StateEventInput input
                ? $"    Data: EntityId={input.EntityId} Type={input.Type} By={input.By} "
                  + $"PostWriteSeq={input.PostWriteSeq?.ToString() ?? "<null>"}"
                : $"    Data={instance.Data}");

            var pointers = instance.ExecutionPointers?.ToList() ?? new List<ExecutionPointer>();
            Diag($"    ExecutionPointers ({pointers.Count}):");
            foreach (var ptr in pointers)
            {
                Diag($"      Id={ptr.Id} StepId={ptr.StepId} StepName={ptr.StepName ?? "<null>"} "
                     + $"Active={ptr.Active} Status={ptr.Status}");
                Diag($"        SleepUntil={ptr.SleepUntil?.ToString("O") ?? "<null>"} RetryCount={ptr.RetryCount} "
                     + $"StartTime={ptr.StartTime?.ToString("O") ?? "<null>"} EndTime={ptr.EndTime?.ToString("O") ?? "<null>"}");
                Diag($"        EventName={ptr.EventName ?? "<null>"} EventKey={ptr.EventKey ?? "<null>"} "
                     + $"EventPublished={ptr.EventPublished} EventData={ptr.EventData ?? "<null>"}");
                Diag($"        PersistenceData={ptr.PersistenceData ?? "<null>"} Outcome={ptr.Outcome ?? "<null>"} "
                     + $"PredecessorId={ptr.PredecessorId ?? "<null>"} Children={ptr.Children?.Count ?? 0}");
            }
        }

        Diag("--- workflow-core persisted execution errors");
        DumpExecutionErrors(connectionString);

        Diag("--- entity row and transition log");
        try
        {
            using var scope = provider.CreateScope();
            var store = scope.ServiceProvider.GetRequiredService<IEntityStore>();
            var entity = store.Load("f1");
            Diag(entity is null
                ? "    entity f1: <not found>"
                : $"    entity f1: State={entity.State} Seq={entity.Seq} Status={entity.Status} Data={entity.Data}");
            var log = store.Log("f1");
            Diag($"    transition_log rows ({log.Count}):");
            foreach (var record in log)
            {
                Diag($"      seq={record.Seq} {record.From} --{record.Event}--> {record.To} "
                     + $"by={record.By ?? "<null>"} guard={record.Guard ?? "<null>"} at={record.At:O}");
            }
        }
        catch (Exception ex)
        {
            Diag($"    entity/log dump failed: {ex}");
        }

        Diag("--- race gate trace");
        foreach (var line in gate.Trace)
        {
            Diag("    " + line);
        }

        var lines = diagnosticLogs.Lines.ToList();
        const int Cap = 800;
        var shown = lines.Count > Cap ? lines.Skip(lines.Count - Cap).ToList() : lines;
        Diag($"--- host log lines ({lines.Count} captured, showing last {shown.Count})");
        foreach (var line in shown)
        {
            Diag("    " + line);
        }

        Diag("================= END STALL DIAGNOSTICS =================");
    }

    /// <summary>
    /// TEMPORARY DIAGNOSTIC: workflow-core exposes no read API for the errors it persists via
    /// <c>IPersistenceProvider.PersistErrors</c>, so read them straight out of whatever error table
    /// its EF/Postgres provider created in this test's isolated database.
    /// </summary>
    private void DumpExecutionErrors(string connectionString)
    {
        try
        {
            using var connection = new NpgsqlConnection(connectionString);
            connection.Open();

            var tables = new List<string>();
            using (var find = connection.CreateCommand())
            {
                find.CommandText =
                    "select table_schema, table_name from information_schema.tables "
                    + "where table_name ilike '%error%'";
                using var reader = find.ExecuteReader();
                while (reader.Read())
                {
                    tables.Add($"\"{reader.GetString(0)}\".\"{reader.GetString(1)}\"");
                }
            }

            if (tables.Count == 0)
            {
                Diag("    (no error table exists in this database)");
                return;
            }

            foreach (var table in tables)
            {
                using var select = connection.CreateCommand();
                select.CommandText = $"select * from {table}";
                using var rows = select.ExecuteReader();
                var any = false;
                while (rows.Read())
                {
                    any = true;
                    var text = new StringBuilder();
                    for (var i = 0; i < rows.FieldCount; i++)
                    {
                        text.Append(rows.GetName(i)).Append('=')
                            .Append(rows.IsDBNull(i) ? "<null>" : rows.GetValue(i)?.ToString())
                            .Append("  ");
                    }

                    Diag($"    {table}: {text}");
                }

                if (!any)
                {
                    Diag($"    {table}: (no rows)");
                }
            }
        }
        catch (Exception ex)
        {
            Diag($"    execution-error dump failed: {ex}");
        }
    }
}
