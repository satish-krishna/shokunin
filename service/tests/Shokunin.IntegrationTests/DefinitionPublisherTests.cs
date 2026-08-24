using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Shokunin.IntegrationTests.Fakes;
using Shokunin.Modules.Definitions.Domain;
using Shokunin.SharedKernel;
using Shokunin.Statecharts.Definition;
using Shokunin.Workflows.Binding;
using Shokunin.Workflows.ErrorHandling;
using Shokunin.Workflows.Loading;
using Shokunin.Workflows.Schemas;
using Xunit;

namespace Shokunin.IntegrationTests;

/// <summary>DefinitionPublisher validates through the REAL loaders, so a definition that cannot load
/// never enters the store and a successful GET always returns something loadable. These facts prove
/// the rejection path, the idempotent path, and the increment path without a database.</summary>
public class DefinitionPublisherTests
{
    private const string ValidStatechart = """
        {
          "entityType": "ticket",
          "version": 1,
          "initial": "open",
          "states": { "open": { "on": {} } }
        }
        """;

    private static DefinitionPublisher NewPublisher(FakeDefinitionStore store)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IBinderRegistry>(new BinderRegistry());
        services.AddSingleton<IStepSchemaProvider>(new StepSchemaProvider());
        services.AddSingleton<IStepErrorPolicyStore>(new StepErrorPolicyStore());
        services.AddSingleton<IStepTypeRegistry>(new StepTypeRegistry(new Dictionary<string, Type>()));
        services.AddSingleton<ShokuninDefinitionLoader>();
        var provider = services.BuildServiceProvider();

        return new DefinitionPublisher(
            store,
            provider.GetRequiredService<ShokuninDefinitionLoader>(),
            new StatechartLoader());
    }

    [Fact]
    public async Task Unloadable_statechart_is_rejected_as_a_validation_error_and_never_stored()
    {
        var store = new FakeDefinitionStore();
        var publisher = NewPublisher(store);

        var result = await publisher.Publish(
            new DefinitionDraft("broken", DefinitionKind.Statechart, "{ not json", "user:pm"),
            CancellationToken.None);

        result.IsSuccess.Should().BeFalse();
        result.Error!.Kind.Should().Be(ErrorKind.Validation);
        store.PublishCallCount.Should().Be(0, "an unloadable definition must never reach the store");
    }

    [Fact]
    public async Task Statechart_targeting_an_undeclared_state_is_rejected_with_the_loader_message()
    {
        const string danglingTarget = """
            {
              "entityType": "ticket",
              "version": 1,
              "initial": "open",
              "states": { "open": { "on": { "close": [ { "to": "closed" } ] } } }
            }
            """;

        var store = new FakeDefinitionStore();
        var publisher = NewPublisher(store);

        var result = await publisher.Publish(
            new DefinitionDraft("dangling", DefinitionKind.Statechart, danglingTarget, null),
            CancellationToken.None);

        result.IsSuccess.Should().BeFalse();
        result.Error!.Kind.Should().Be(ErrorKind.Validation);
        result.Error.Message.Should().Contain("closed", "the loader's own message is what tells the caller what is wrong");
    }

    [Fact]
    public async Task First_publish_of_a_loadable_definition_gets_version_1()
    {
        var store = new FakeDefinitionStore();
        var publisher = NewPublisher(store);

        var result = await publisher.Publish(
            new DefinitionDraft("ticket", DefinitionKind.Statechart, ValidStatechart, "user:pm"),
            CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        result.Value!.Created.Should().BeTrue();
        result.Value.Record.Version.Should().Be(1);
        result.Value.Record.Status.Should().Be(DefinitionStatus.Active);
        result.Value.Record.CreatedBy.Should().Be("user:pm");
    }

    [Fact]
    public async Task Republishing_identical_content_returns_the_existing_version()
    {
        var store = new FakeDefinitionStore();
        var publisher = NewPublisher(store);
        var draft = new DefinitionDraft("ticket", DefinitionKind.Statechart, ValidStatechart, "user:pm");

        await publisher.Publish(draft, CancellationToken.None);
        var second = await publisher.Publish(draft, CancellationToken.None);

        second.IsSuccess.Should().BeTrue();
        second.Value!.Created.Should().BeFalse("identical content creates nothing");
        second.Value.Record.Version.Should().Be(1, "identical content must not mint a version on every boot");
    }

    [Fact]
    public async Task Publishing_changed_content_increments_the_version()
    {
        const string changed = """
            {
              "entityType": "ticket",
              "version": 1,
              "initial": "open",
              "states": { "open": { "on": {} }, "closed": { "on": {} } }
            }
            """;

        var store = new FakeDefinitionStore();
        var publisher = NewPublisher(store);

        await publisher.Publish(
            new DefinitionDraft("ticket", DefinitionKind.Statechart, ValidStatechart, null),
            CancellationToken.None);
        var second = await publisher.Publish(
            new DefinitionDraft("ticket", DefinitionKind.Statechart, changed, null),
            CancellationToken.None);

        second.Value!.Created.Should().BeTrue();
        second.Value.Record.Version.Should().Be(2);
    }

    [Fact]
    public async Task An_empty_id_is_rejected_before_the_loader_runs()
    {
        var store = new FakeDefinitionStore();
        var publisher = NewPublisher(store);

        var result = await publisher.Publish(
            new DefinitionDraft("", DefinitionKind.Statechart, ValidStatechart, null),
            CancellationToken.None);

        result.IsSuccess.Should().BeFalse();
        result.Error!.Kind.Should().Be(ErrorKind.Validation);
    }
}
