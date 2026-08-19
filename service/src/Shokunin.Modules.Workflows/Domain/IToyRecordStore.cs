using System.Threading;
using System.Threading.Tasks;

namespace Shokunin.Modules.Workflows.Domain;

public interface IToyRecordStore
{
    Task Save(ToyRecord record, CancellationToken ct);
    Task<ToyRecord?> Get(string id, CancellationToken ct);
}
