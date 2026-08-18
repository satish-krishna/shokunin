using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Switchyard.SharedKernel;

/// <summary>A module registers its own internals. The host discovers modules by reflection and
/// calls Register on each, so it never learns what is inside them. Configuration is passed in
/// because a module (Workflows) needs connection settings at registration time for an eager
/// third-party registration API (workflow-core's UseMongoDB), which has no lazy overload.</summary>
public interface IModule
{
    void Register(IServiceCollection services, IConfiguration configuration);
}
