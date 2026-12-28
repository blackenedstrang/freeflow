using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;

namespace FreeFlow.Core.Updates;

/// <summary>An update could not be checked, verified or installed. Messages are safe to show to the user.</summary>
public sealed class UpdateException : Exception
{
    public UpdateException(string message) : base(message) { }
    public UpdateException(string message, Exception inner) : base(message, inner) { }
}

public sealed record UpdateFile(string Name, long Size, string Sha256);

/// <summary>
/// The signed description of one release. Everything the installer relies on (version, sizes,
/// hashes) comes from here, never from unsigned release metadata.
/// </summary>
public sealed record UpdateManifest(string Version, IReadOnlyList<UpdateFile> Files)
{
    public const string FileName = "windows-update.json";
    public const string SignatureFileName = "windows-update.json.sig";
    public const int MaxManifestBytes = 64 * 1024;
    public const long MaxFileBytes = 400L * 1024 * 1024;

    private static readonly JsonSerializerOptions Options = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    /// <summary>
    /// Checks the signature first and parses only authentic bytes. The key is a base64 SubjectPublicKeyInfo
    /// (ECDSA P-256); the signature is DER over SHA-256, as produced by "openssl dgst -sha256 -sign".
    /// </summary>
    public static UpdateManifest VerifyAndParse(byte[] manifest, byte[] signature, string publicKeyBase64)
    {
        if (publicKeyBase64.Trim().Length == 0) throw new UpdateException("This build cannot verify updates.");
        if (manifest.Length is 0 or > MaxManifestBytes) throw new UpdateException("The update description is invalid.");
        bool valid;
        try
        {
            using var key = ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(Convert.FromBase64String(publicKeyBase64.Trim()), out _);
            valid = key.VerifyData(manifest, signature, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            throw new UpdateException("The update's signature could not be checked.", ex);
        }

        if (!valid) throw new UpdateException("The update's signature is not valid. It was not installed.");
        UpdateManifest? parsed;
        try
        {
            parsed = JsonSerializer.Deserialize<UpdateManifest>(manifest, Options);
        }
        catch (JsonException ex)
        {
            throw new UpdateException("The update description is invalid.", ex);
        }

        if (parsed is null || !UpdateVersion.TryParse(parsed.Version, out _) || parsed.Files is null || parsed.Files.Any(f => f is null || !IsValid(f)))
        {
            throw new UpdateException("The update description is invalid.");
        }

        return parsed;
    }

    private static bool IsValid(UpdateFile file) =>
        file.Name is { Length: > 0 } && file.Size is > 0 and <= MaxFileBytes
        && file.Sha256 is { Length: 64 } && file.Sha256.All(char.IsAsciiHexDigit);

    /// <summary>Throws unless the file's size and SHA-256 match the signed manifest.</summary>
    public static void VerifyFile(string path, UpdateFile expected)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length != expected.Size || !Convert.ToHexString(SHA256.HashData(stream)).Equals(expected.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new UpdateException("The downloaded update is damaged or was changed. It was not installed.");
        }
    }
}

/// <summary>Three-part versions (major.minor.build) and the release tags that carry them.</summary>
public static class UpdateVersion
{
    public const string TagPrefix = "windows-v";

    public static bool TryParse(string? text, out Version version)
    {
        version = new Version(0, 0, 0);
        var parts = text?.Split('.');
        if (parts is not { Length: 3 }) return false;
        var numbers = new int[3];
        for (var i = 0; i < 3; i++)
        {
            if (!int.TryParse(parts[i], NumberStyles.None, CultureInfo.InvariantCulture, out numbers[i])) return false;
        }

        version = new Version(numbers[0], numbers[1], numbers[2]);
        return true;
    }

    public static bool TryParseTag(string? tag, out Version version)
    {
        version = new Version(0, 0, 0);
        return tag is not null && tag.StartsWith(TagPrefix, StringComparison.Ordinal) && TryParse(tag[TagPrefix.Length..], out version);
    }
}
