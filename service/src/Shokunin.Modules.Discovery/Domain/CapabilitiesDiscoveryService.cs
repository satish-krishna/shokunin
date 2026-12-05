using System;
using System.Linq;
using Shokunin.Statecharts.Durable;
using Shokunin.Workflows.Binding;

namespace Shokunin.Modules.Discovery.Domain;

/// <summary>
/// Headless, in-process discovery port for host expression languages and statechart engine
/// conventions. Registered as a singleton by <see cref="DiscoveryModule"/>.
/// </summary>
public interface ICapabilitiesDiscovery
{
    CapabilitiesDescriptor GetCapabilities();
}

public sealed class CapabilitiesDiscoveryService : ICapabilitiesDiscovery
{
    private readonly Lazy<CapabilitiesDescriptor> _cached;

    public CapabilitiesDiscoveryService(IBinderRegistry binderRegistry)
    {
        ArgumentNullException.ThrowIfNull(binderRegistry);

        _cached = new Lazy<CapabilitiesDescriptor>(() => new CapabilitiesDescriptor(
            ExpressionLanguages: new ExpressionLanguagesDescriptor(
                Default: binderRegistry.DefaultLanguage,
                Supported: binderRegistry.GetRegisteredLanguages().ToArray()),
            Statechart: new StatechartConventionsDescriptor(
                GuardLanguage: "jmespath",
                ReservedEventPrefix: ActivityConventions.ReservedEventPrefix,
                SystemEvents:
                [
                    new SystemEventDescriptor(
                        ActivityConventions.FailedEvent,
                        "Emitted when a state activity workflow faults or terminates unexpectedly."),
                    new SystemEventDescriptor(
                        ActivityConventions.SettledEvent,
                        "Emitted when a state activity workflow completes without an explicit event in its terminal data."),
                    new SystemEventDescriptor(
                        ChildConventions.ChangedEvent,
                        "Emitted to a parent entity when a direct child is created or commits a state/status change."),
                ])));
    }

    public CapabilitiesDescriptor GetCapabilities() => _cached.Value;
}
