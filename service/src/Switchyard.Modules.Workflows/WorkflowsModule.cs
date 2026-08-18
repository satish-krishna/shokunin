using System;
using System.Collections.Generic;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;
using Switchyard.Modules.Workflows.Domain;
using Switchyard.Modules.Workflows.Infrastructure;
using Switchyard.SharedKernel;
using Switchyard.Workflows.Binding;
using Switchyard.Workflows.ErrorHandling;
using Switchyard.Workflows.Loading;
using Switchyard.Workflows.Schemas;
using WorkflowCore.Interface;   // AddWorkflow / UseMongoDB / UsePollInterval extension methods
using WorkflowCore.Models;

namespace Switchyard.Modules.Workflows;

internal sealed class WorkflowsModule : IModule
{
    public void Register(IServiceCollection services, IConfiguration configuration)
    {
        var connectionString = configuration["Workflows:ConnectionString"]
            ?? throw new InvalidOperationException("Workflows:ConnectionString is not configured.");
        var databaseName = configuration["Workflows:DatabaseName"] ?? "switchyard";

        services.AddOptions<WorkflowsOptions>().BindConfiguration("Workflows");

        services.AddWorkflow(options =>
        {
            options.UseMongoDB(connectionString, databaseName);
            options.UsePollInterval(TimeSpan.FromMilliseconds(250));
        });

        // The library's host-integration contract (NOTES.md), transcribed into the module.
        services.AddSingleton<IBinderRegistry>(new BinderRegistry());
        services.AddSingleton<IStepSchemaProvider>(new StepSchemaProvider());
        services.AddSingleton<IStepErrorPolicyStore>(new StepErrorPolicyStore());
        services.AddSingleton<IStepTypeRegistry>(new StepTypeRegistry(new Dictionary<string, Type>
        {
            ["call-api"] = typeof(CallApiStep),
            ["write-record"] = typeof(WriteRecordStep),
        }));
        services.AddSingleton<SwitchyardDefinitionLoader>();       // DI-resolved: writes/reads share one store instance
        services.AddSingleton<StepErrorPolicyEnforcer>();

        // The toy record store shares the same Mongo instance workflow-core persists to. The client
        // is a thread-safe, long-lived handle (the driver's guidance), so it is a singleton.
        services.AddSingleton<IMongoClient>(new MongoClient(connectionString));
        services.AddSingleton<IToyRecordStore, MongoToyRecordStore>();

        services.AddHttpClient("toy-api");

        // Steps are DI-constructed transients -- the library's primary construction path.
        services.AddTransient<CallApiStep>();
        services.AddTransient<WriteRecordStep>();

        services.AddHostedService<WorkflowsInitializer>();
    }
}
