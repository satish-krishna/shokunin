using System;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Shokunin.Hosting;
using Shokunin.Hosting.AspNetCore;
using Shokunin.SharedKernel;

namespace Shokunin.Auth.LocalToken;

/// <summary>
/// Extension methods wiring loopback-only local bearer-token authentication onto
/// <see cref="IShokuninWebBuilder"/>.
/// </summary>
public static class ShokuninLocalTokenAuthExtensions
{
    /// <summary>
    /// Configures loopback-only local bearer-token authentication with an explicit per-launch token.
    /// Refuses to start if configured or bound addresses include any non-loopback interface.
    /// </summary>
    public static IShokuninWebBuilder UseLocalTokenAuth(
        this IShokuninWebBuilder builder,
        string token,
        string? actor = null,
        Action<LocalTokenAuthenticationOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        if (string.IsNullOrWhiteSpace(token))
        {
            throw new InvalidOperationException("Security:LocalToken is not configured.");
        }

        var resolvedActor = string.IsNullOrWhiteSpace(actor)
            ? LocalTokenDefaults.DefaultActor
            : actor;

        LoopbackAddressValidator.ValidateConfiguration(
            builder.Configuration,
            builder.WebHost.GetSetting(WebHostDefaults.ServerUrlsKey));

        builder.RegisterAuthProvider(ShokuninAuthKind.HttpLocalToken, "LocalToken");

        builder.Services
            .AddAuthentication(LocalTokenDefaults.AuthenticationScheme)
            .AddScheme<LocalTokenAuthenticationOptions, LocalTokenAuthenticationHandler>(
                LocalTokenDefaults.AuthenticationScheme,
                options =>
                {
                    options.ExpectedToken = token;
                    options.Actor = resolvedActor;
                    configure?.Invoke(options);
                });

        builder.Services.AddScoped<ICurrentUser, LocalCurrentUser>();
        builder.Services.AddHostedService<LoopbackBindingGuardService>();
        builder.Services.AddSingleton<IShokuninPipelineValidator, LocalLoopbackPipelineValidator>();

        return builder;
    }

    /// <summary>
    /// Configures loopback-only local bearer-token authentication bound from a configuration section
    /// (such as <c>builder.Configuration.GetSection("Security")</c>), reading <c>LocalToken</c> and
    /// optional <c>LocalActor</c>.
    /// </summary>
    public static IShokuninWebBuilder UseLocalTokenAuth(
        this IShokuninWebBuilder builder,
        IConfigurationSection securitySection,
        Action<LocalTokenAuthenticationOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(securitySection);

        return builder.UseLocalTokenAuth(
            securitySection["LocalToken"] ?? string.Empty,
            securitySection["LocalActor"],
            configure);
    }
}
