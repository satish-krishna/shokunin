using System;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shokunin.Hosting;
using Shokunin.Hosting.AspNetCore;
using Shokunin.SharedKernel;

namespace Shokunin.Auth.Jwt;

/// <summary>
/// Extension methods wiring JWT / OIDC bearer authentication onto <see cref="IShokuninWebBuilder"/>.
/// </summary>
public static class ShokuninJwtAuthExtensions
{
    public const string DefaultModeValue = "Jwt";

    /// <summary>
    /// Configures JWT bearer authentication using explicit <see cref="JwtAuthOptions"/>. Throws
    /// immediately if <see cref="JwtAuthOptions.Authority"/> or <see cref="JwtAuthOptions.Audience"/>
    /// is missing or whitespace.
    /// </summary>
    public static IShokuninWebBuilder UseJwtAuth(
        this IShokuninWebBuilder builder,
        Action<JwtAuthOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(configure);

        var options = new JwtAuthOptions();
        configure(options);
        return RegisterJwtAuth(builder, options);
    }

    /// <summary>
    /// Configures JWT bearer authentication bound from a configuration section (such as
    /// <c>builder.Configuration.GetSection("Security")</c>), reading <c>Authority</c> and
    /// <c>Audience</c>.
    /// </summary>
    public static IShokuninWebBuilder UseJwtAuth(
        this IShokuninWebBuilder builder,
        IConfigurationSection securitySection,
        Action<JwtAuthOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(securitySection);

        var options = new JwtAuthOptions
        {
            Authority = securitySection["Authority"] ?? string.Empty,
            Audience = securitySection["Audience"] ?? string.Empty,
        };

        configure?.Invoke(options);
        return RegisterJwtAuth(builder, options);
    }

    private static IShokuninWebBuilder RegisterJwtAuth(IShokuninWebBuilder builder, JwtAuthOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.Authority))
        {
            throw new InvalidOperationException("Security:Authority is not configured.");
        }

        if (string.IsNullOrWhiteSpace(options.Audience))
        {
            throw new InvalidOperationException("Security:Audience is not configured.");
        }

        builder.RegisterAuthProvider(ShokuninAuthKind.HttpJwt, "Jwt");
        builder.Services.AddSingleton(options);

        var requireHttps = options.RequireHttpsMetadata ?? !builder.Environment.IsDevelopment();

        builder.Services
            .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
            .AddJwtBearer(jwt =>
            {
                jwt.Authority = options.Authority;
                jwt.Audience = options.Audience;
                jwt.RequireHttpsMetadata = requireHttps;
                options.ConfigureJwtBearer?.Invoke(jwt);
            });

        builder.Services.AddScoped<ICurrentUser, JwtCurrentUser>();
        return builder;
    }
}
