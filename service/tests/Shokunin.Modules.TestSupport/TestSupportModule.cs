using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Shokunin.SharedKernel;

namespace Shokunin.Modules.TestSupport;

/// <summary>Registers nothing. It exists so ModuleDiscovery treats this assembly as a module and
/// hands it to FastEndpoints, which is the whole reason the endpoints here are reachable.</summary>
internal sealed class TestSupportModule : IModule
{
    public void Register(IServiceCollection services, IConfiguration configuration)
    {
    }
}
