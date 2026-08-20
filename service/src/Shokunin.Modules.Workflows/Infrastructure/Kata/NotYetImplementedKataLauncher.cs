using System;

namespace Shokunin.Modules.Workflows.Infrastructure.Kata;

/// <summary>Stopgap <see cref="IKataLauncher"/> registration: exists ONLY so the host satisfies
/// DI's <c>ValidateOnBuild</c> for <see cref="KataLaunchStep"/>'s constructor dependency now that
/// the step type is registered in <c>WorkflowsModule</c> (Task 8). No workflow definition loaded
/// by this module yet routes through a <c>"kata-launch"</c> step at runtime (that lands in Task 9),
/// and any test exercising one overrides <see cref="IKataLauncher"/> via
/// <c>ConfigureTestServices</c> (e.g. the recording/publishing fakes), so <see cref="Launch"/>
/// should never actually be called against this stub in practice. Task 10 replaces this
/// registration with the real kata runner and this type should be deleted then.</summary>
internal sealed class NotYetImplementedKataLauncher : IKataLauncher
{
    public void Launch(KataRunSpec spec, string correlationKey)
        => throw new NotImplementedException(
            "IKataLauncher has no real implementation yet (Task 10). This stub only satisfies " +
            "DI's ValidateOnBuild for KataLaunchStep's constructor dependency -- it was never " +
            "meant to be invoked.");
}
