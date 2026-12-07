using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FreeFlow.Core.Settings;

/// <summary>Encrypts data at rest for the current user (DPAPI on Windows).</summary>
public interface ISecretProtector
{
    byte[] Protect(byte[] plaintext);
    byte[] Unprotect(byte[] ciphertext);
}

/// <summary>Identity protector for tests only.</summary>
public sealed class PlaintextProtectorForTests : ISecretProtector
{
    public byte[] Protect(byte[] plaintext) => plaintext;
    public byte[] Unprotect(byte[] ciphertext) => ciphertext;
}

public static class SecretKeys
{
    public const string ApiKey = "groq_api_key";
    public const string TranscriptionApiKey = "transcription_api_key";

    /// <summary>Secret name for a backup provider's API key.</summary>
    public static string BackupProviderKey(Guid id) => "backup_provider_key_" + id.ToString("N");
}

/// <summary>
/// Persists settings (JSON), secrets (encrypted JSON) and small app state under one directory.
/// Writes are atomic (temp file + replace) so a crash cannot leave a half-written file.
/// </summary>
public sealed class SettingsStore : IKeyValueStore
{
    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly string _directory;
    private readonly ISecretProtector _protector;
    private readonly Lock _lock = new();
    private Dictionary<string, string>? _secrets;
    private Dictionary<string, string>? _state;

    public SettingsStore(string directory, ISecretProtector protector)
    {
        _directory = directory;
        _protector = protector;
        Directory.CreateDirectory(directory);
    }

    public string DirectoryPath => _directory;

    private string SettingsPath => Path.Combine(_directory, "settings.json");
    private string SecretsPath => Path.Combine(_directory, "secrets.dat");
    private string StatePath => Path.Combine(_directory, "state.json");

    public AppSettings LoadSettings()
    {
        lock (_lock)
        {
            AppSettings settings;
            try
            {
                settings = File.Exists(SettingsPath)
                    ? JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(SettingsPath, Encoding.UTF8), JsonOptions) ?? new AppSettings()
                    : new AppSettings();
            }
            catch (Exception ex) when (ex is JsonException or IOException or NotSupportedException or InvalidOperationException)
            {
                QuarantineCorruptFile(SettingsPath);
                settings = new AppSettings();
            }

            settings.Normalize();
            return settings;
        }
    }

    public void SaveSettings(AppSettings settings)
    {
        lock (_lock)
        {
            AtomicFile.WriteAllBytes(SettingsPath, JsonSerializer.SerializeToUtf8Bytes(settings, JsonOptions));
        }
    }

    public string GetSecret(string name)
    {
        lock (_lock)
        {
            return LoadSecretsLocked().TryGetValue(name, out var value) ? value : "";
        }
    }

    public void SetSecret(string name, string value)
    {
        lock (_lock)
        {
            var secrets = LoadSecretsLocked();
            if (string.IsNullOrEmpty(value)) secrets.Remove(name);
            else secrets[name] = value;
            var plaintext = JsonSerializer.SerializeToUtf8Bytes(secrets);
            try
            {
                AtomicFile.WriteAllBytes(SecretsPath, _protector.Protect(plaintext));
            }
            finally
            {
                Array.Clear(plaintext);
            }
        }
    }

    private Dictionary<string, string> LoadSecretsLocked()
    {
        if (_secrets is not null) return _secrets;
        _secrets = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!File.Exists(SecretsPath)) return _secrets;
        try
        {
            var plaintext = _protector.Unprotect(File.ReadAllBytes(SecretsPath));
            try
            {
                _secrets = JsonSerializer.Deserialize<Dictionary<string, string>>(plaintext) ?? _secrets;
            }
            finally
            {
                Array.Clear(plaintext);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Unreadable (corrupt, or encrypted for another Windows user): start empty, keep a copy.
            QuarantineCorruptFile(SecretsPath);
        }

        return _secrets;
    }

    public string? GetString(string key)
    {
        lock (_lock) return LoadStateLocked().TryGetValue(key, out var value) ? value : null;
    }

    public void SetString(string key, string? value)
    {
        lock (_lock)
        {
            var state = LoadStateLocked();
            if (value is null) state.Remove(key);
            else state[key] = value;
            try
            {
                AtomicFile.WriteAllBytes(StatePath, JsonSerializer.SerializeToUtf8Bytes(state));
            }
            catch (IOException)
            {
                // Non-critical cache data; keep the in-memory value.
            }
        }
    }

    private Dictionary<string, string> LoadStateLocked()
    {
        if (_state is not null) return _state;
        try
        {
            _state = File.Exists(StatePath)
                ? JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllBytes(StatePath)) ?? new(StringComparer.Ordinal)
                : new(StringComparer.Ordinal);
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            _state = new(StringComparer.Ordinal);
        }

        return _state;
    }

    private static void QuarantineCorruptFile(string path)
    {
        try
        {
            if (File.Exists(path)) File.Move(path, path + ".corrupt", overwrite: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}

public static class AtomicFile
{
    public static void WriteAllBytes(string path, byte[] data)
    {
        var directory = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(directory);
        var temp = Path.Combine(directory, "." + Path.GetFileName(path) + "." + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                stream.Write(data, 0, data.Length);
                stream.Flush(true);
            }

            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }
}
