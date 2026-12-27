using System.Security.Cryptography;
using System.Text.Json;
using StructaDoc.Adapters.Storage;
using StructaDoc.Application.Authentication;
using StructaDoc.Application.Storage;

namespace StructaDoc.Adapters.Resources;

public static class LifecycleIdentity
{
    public static string Hash(params string?[] parts) =>
        Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(parts)));

    public static string? Caller(ResourceAccessContext access) =>
        access.HasPrincipalIdentity ? Hash(access.Issuer, access.Subject) : null;

    public static string Upload(string caller, Guid key) => "u" + Hash(caller, key.ToString("N"));

    public static string? Store(IFileStorage storage) => storage switch
    {
        S3FileStorage s3 => s3.Identity,
        LocalFileStorage local => local.Identity,
        _ => null
    };
}
