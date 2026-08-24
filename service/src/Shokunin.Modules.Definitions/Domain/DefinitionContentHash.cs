using System;
using System.Security.Cryptography;
using System.Text;

namespace Shokunin.Modules.Definitions.Domain;

/// <summary>SHA-256 of the definition text, lowercase hex. Publish compares this against the current
/// latest version and returns that version unchanged on a match, which is what stops the boot seeder
/// minting an identical new version on every single process start.</summary>
public static class DefinitionContentHash
{
    public static string Of(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
    }
}
