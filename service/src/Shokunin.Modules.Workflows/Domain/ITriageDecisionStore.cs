using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Shokunin.Modules.Workflows.Domain;

public interface ITriageDecisionStore
{
    Task Save(TriageDecision record, CancellationToken ct);
    Task<IReadOnlyList<TriageDecision>> All(CancellationToken ct);
}
