using System;
using System.Threading.Tasks;

namespace Shokunin.Statecharts.Locking;

/// <summary>
/// A held per-entity lock. Disposing releases it. Release is a compare-and-delete: it only frees the
/// lease if this handle still owns it, so a handle whose TTL already expired and was re-taken by
/// another holder is a harmless no-op on dispose (never frees someone else's lease).
/// </summary>
public interface IEntityLockHandle : IAsyncDisposable
{
}
