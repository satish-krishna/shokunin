using System;
using System.Threading;
using System.Threading.Tasks;
using Switchyard.Modules.Workflows.Domain;
using Switchyard.Workflows.Steps;
using WorkflowCore.Interface;

namespace Switchyard.Modules.Workflows.Infrastructure;

/// <summary>The input DTO WriteRecordStep binds from the workflow document at its inputPath.</summary>
public sealed class WriteRecordIn
{
    public string Payload { get; set; } = "";
}

/// <summary>DI-constructed: injects the durable store and writes a ToyRecord. Output is Unit — a
/// side-effect-only leaf, no write-back to Data.</summary>
public sealed class WriteRecordStep : SchemaStep<WriteRecordIn, Unit>
{
    private readonly IToyRecordStore _store;

    public WriteRecordStep(IToyRecordStore store)
    {
        _store = store;
    }

    protected override async Task<Unit> Execute(WriteRecordIn input, IStepExecutionContext ctx)
    {
        await _store.Save(
            new ToyRecord { Id = Guid.NewGuid().ToString(), Payload = input.Payload, CreatedUtc = DateTime.UtcNow },
            CancellationToken.None);
        return Unit.Value;
    }
}
