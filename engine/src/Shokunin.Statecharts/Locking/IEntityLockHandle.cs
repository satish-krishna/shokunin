using System;
using System.Threading.Tasks;

namespace Shokunin.Statecharts.Locking;

/// <summary>
/// A held per-entity lock. Disposing releases the lock; releasing a lease this handle no longer owns
/// is a harmless no-op (the provider guarantees a handle only releases its own lease).
/// </summary>
public interface IEntityLockHandle : IAsyncDisposable
{
}
