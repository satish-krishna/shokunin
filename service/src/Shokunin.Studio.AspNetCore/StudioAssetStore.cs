using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.StaticFiles;

namespace Shokunin.Studio.AspNetCore;

internal sealed record StudioRuntimeBootConfig(
    string ApiBaseUrl,
    string HostLabel,
    string Mode,
    string BasePath);

internal sealed partial class StudioAssetStore
{
    private const string ResourcePrefix = "ShokuninStudio/";

    private const string PlaceholderIndexHtml = """
        <!doctype html>
        <html lang="en">
        <head>
          <meta charset="utf-8">
          <title>Shokunin Studio (Assets Not Built)</title>
          <base href="/">
        </head>
        <body>
          <main style="font-family: system-ui, sans-serif; max-width: 640px; margin: 4rem auto; padding: 1.5rem;">
            <h1>Shokunin Studio UI bundle not embedded</h1>
            <p>Build the Angular UI (<code>npm run build</code> in <code>ui/</code>) before building or packing <code>Shokunin.Studio.AspNetCore</code>, or configure <code>ShokuninStudioOptions.PhysicalAssetsPath</code>.</p>
          </main>
        </body>
        </html>
        """;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly Assembly _assembly;
    private readonly string? _physicalRoot;
    private readonly Dictionary<string, string> _embeddedResources;
    private readonly FileExtensionContentTypeProvider _contentTypes;

    public StudioAssetStore(Assembly assembly, string? physicalAssetsPath)
    {
        _assembly = assembly;
        _physicalRoot = string.IsNullOrWhiteSpace(physicalAssetsPath)
            ? null
            : Path.GetFullPath(physicalAssetsPath);

        _embeddedResources = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rawName in assembly.GetManifestResourceNames())
        {
            var normalized = rawName.Replace('\\', '/');
            if (!normalized.StartsWith(ResourcePrefix, StringComparison.Ordinal))
            {
                continue;
            }

            var relative = normalized[ResourcePrefix.Length..].TrimStart('/');
            if (relative.Length > 0)
            {
                _embeddedResources[relative] = rawName;
            }
        }

        _contentTypes = new FileExtensionContentTypeProvider();
        _contentTypes.Mappings[".mjs"] = "text/javascript";
        _contentTypes.Mappings[".js"] = "text/javascript";
        _contentTypes.Mappings[".wasm"] = "application/wasm";
        _contentTypes.Mappings[".woff2"] = "font/woff2";
        _contentTypes.Mappings[".ttf"] = "font/ttf";
        _contentTypes.Mappings[".json"] = "application/json";
    }

    public bool HasBundledUi =>
        (_physicalRoot is not null && File.Exists(Path.Combine(_physicalRoot, "index.html")))
        || _embeddedResources.ContainsKey("index.html");

    public bool TryGetAsset(
        string relativePath,
        out Func<Stream> openStream,
        out string contentType,
        out bool isImmutable)
    {
        var clean = relativePath.Replace('\\', '/').TrimStart('/');
        if (clean.Length == 0 || clean.Contains("..", StringComparison.Ordinal))
        {
            openStream = null!;
            contentType = string.Empty;
            isImmutable = false;
            return false;
        }

        if (_physicalRoot is not null)
        {
            var fullPath = Path.GetFullPath(Path.Combine(_physicalRoot, clean));
            var rootWithSep = _physicalRoot.EndsWith(Path.DirectorySeparatorChar)
                ? _physicalRoot
                : _physicalRoot + Path.DirectorySeparatorChar;

            if (fullPath.StartsWith(rootWithSep, StringComparison.Ordinal) && File.Exists(fullPath))
            {
                openStream = () => File.OpenRead(fullPath);
                contentType = ResolveContentType(clean);
                isImmutable = IsImmutableAsset(clean);
                return true;
            }
        }

        if (_embeddedResources.TryGetValue(clean, out var resourceName))
        {
            openStream = () => _assembly.GetManifestResourceStream(resourceName)
                ?? throw new FileNotFoundException($"Embedded resource '{resourceName}' could not be opened.");
            contentType = ResolveContentType(clean);
            isImmutable = IsImmutableAsset(clean);
            return true;
        }

        openStream = null!;
        contentType = string.Empty;
        isImmutable = false;
        return false;
    }

    public string RenderIndexHtml(string normalizedBasePath, StudioRuntimeBootConfig bootConfig)
    {
        var rawHtml = ReadRawIndexHtml();
        var baseHref = normalizedBasePath == "/" ? "/" : normalizedBasePath + "/";

        var html = BaseHrefRegex().Replace(rawHtml, $"<base href=\"{baseHref}\">", 1);

        // Escape "</" so injected JSON cannot prematurely close the <script> tag.
        var json = JsonSerializer.Serialize(bootConfig, JsonOptions)
            .Replace("</", "<\\/", StringComparison.Ordinal);
        var scriptTag = $"<script>window.__SHOKUNIN_STUDIO_CONFIG__={json};</script>";

        var headCloseIndex = html.IndexOf("</head>", StringComparison.OrdinalIgnoreCase);
        return headCloseIndex >= 0
            ? html.Insert(headCloseIndex, "  " + scriptTag + "\n")
            : scriptTag + html;
    }

    private string ReadRawIndexHtml()
    {
        if (TryGetAsset("index.html", out var openStream, out _, out _))
        {
            using var stream = openStream();
            using var reader = new StreamReader(stream, Encoding.UTF8);
            return reader.ReadToEnd();
        }

        return PlaceholderIndexHtml;
    }

    private string ResolveContentType(string path) =>
        _contentTypes.TryGetContentType(path, out var contentType)
            ? contentType
            : "application/octet-stream";

    private static bool IsImmutableAsset(string path) =>
        !path.Equals("index.html", StringComparison.OrdinalIgnoreCase)
        && !path.Equals("favicon.ico", StringComparison.OrdinalIgnoreCase)
        && HashedAssetRegex().IsMatch(path);

    [GeneratedRegex("<base\\s+href=\"[^\"]*\"\\s*/?>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BaseHrefRegex();

    [GeneratedRegex("-[A-Za-z0-9_]{8}\\.(js|mjs|css|ttf|woff2)$", RegexOptions.CultureInvariant)]
    private static partial Regex HashedAssetRegex();
}
