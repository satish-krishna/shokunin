using System;
using System.Collections.Generic;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Shokunin.Hosting.AspNetCore;

namespace Shokunin.Auth.LocalToken;

/// <summary>
/// Validates that a host running in local authorization mode binds exclusively to loopback
/// addresses (<c>localhost</c>, <c>127.0.0.0/8</c>, or <c>[::1]</c>). Refuses wildcards
/// (<c>*</c>, <c>+</c>, <c>0.0.0.0</c>, <c>[::]</c>), <c>ASPNETCORE_HTTP_PORTS</c>/<c>HTTPS_PORTS</c>,
/// and any non-loopback host or IP address.
/// </summary>
public static class LoopbackAddressValidator
{
    public static bool IsLoopbackIp(IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        var normalized = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
        return IPAddress.IsLoopback(normalized);
    }

    public static bool IsLoopbackUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return false;
        }

        var trimmed = url.Trim();
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
        {
            return false;
        }

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var host = uri.DnsSafeHost;
        if (string.IsNullOrWhiteSpace(host))
        {
            return false;
        }

        if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return IPAddress.TryParse(host, out var ip) && IsLoopbackIp(ip);
    }

    public static void ValidateConfiguration(IConfiguration configuration, string? serverUrlsSetting)
    {
        if (!string.IsNullOrWhiteSpace(configuration["http_ports"])
            || !string.IsNullOrWhiteSpace(configuration["https_ports"]))
        {
            throw new InvalidOperationException(
                "Local authorization mode refuses to start with ASPNETCORE_HTTP_PORTS or ASPNETCORE_HTTPS_PORTS "
                + "configured because ASP.NET Core binds those ports to all network interfaces. "
                + "Bind explicitly to a loopback URL (for example http://127.0.0.1:<port>) instead.");
        }

        ValidateDelimitedUrls(configuration[WebHostDefaults.ServerUrlsKey]);
        ValidateDelimitedUrls(serverUrlsSetting);

        foreach (var endpoint in configuration.GetSection("Kestrel:Endpoints").GetChildren())
        {
            var endpointUrl = endpoint["Url"];
            if (!string.IsNullOrWhiteSpace(endpointUrl))
            {
                ValidateUrl(endpointUrl);
            }
        }
    }

    public static void ValidateUrls(IEnumerable<string> urls)
    {
        foreach (var url in urls)
        {
            ValidateUrl(url);
        }
    }

    private static void ValidateDelimitedUrls(string? delimited)
    {
        if (string.IsNullOrWhiteSpace(delimited))
        {
            return;
        }

        foreach (var segment in delimited.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            ValidateUrl(segment);
        }
    }

    private static void ValidateUrl(string url)
    {
        if (!IsLoopbackUrl(url))
        {
            throw new InvalidOperationException(
                $"Local authorization mode refuses to start on non-loopback address '{url}'. "
                + "Only loopback addresses (localhost, 127.0.0.1, [::1]) are permitted.");
        }
    }
}

/// <summary>
/// Post-bind safety backstop registered when local authorization mode is active: inspects the actual
/// addresses bound by the server (catching programmatic <c>ListenAnyIP</c> calls) and aborts startup
/// if any bound address is non-loopback.
/// </summary>
public sealed class LoopbackBindingGuardService(IServer server) : IHostedLifecycleService
{
    public Task StartingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StartedAsync(CancellationToken cancellationToken)
    {
        var addresses = server.Features.Get<IServerAddressesFeature>()?.Addresses;
        if (addresses is { Count: > 0 })
        {
            LoopbackAddressValidator.ValidateUrls(addresses);
        }

        return Task.CompletedTask;
    }

    public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

internal sealed class LocalLoopbackPipelineValidator : IShokuninPipelineValidator
{
    public void Validate(WebApplication app) => LoopbackAddressValidator.ValidateUrls(app.Urls);
}
