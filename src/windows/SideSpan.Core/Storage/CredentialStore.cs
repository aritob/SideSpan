using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SideSpan.Core.Storage;

public sealed record SunshineAdminCredentials(string Username, string Password);

/// <summary>
/// Persists private Sunshine admin credentials encrypted with Windows DPAPI (CurrentUser scope).
/// Plaintext passwords are never written to disk or logs.
/// </summary>
public sealed class CredentialStore
{
    private const string DefaultUsername = "sidespan-admin";
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("SideSpan.CredentialStore.v1");
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    private sealed record EncryptedEnvelope(
        int Version,
        string Username,
        string ProtectedPasswordBase64,
        DateTimeOffset UpdatedAtUtc);

    private readonly string _filePath;

    public CredentialStore(AppPaths paths) : this(paths.CredentialsFilePath) { }

    public CredentialStore(string filePath)
    {
        _filePath = Path.GetFullPath(filePath);
    }

    public string FilePath => _filePath;

    public static string GenerateStrongPassword(int length = 32)
    {
        if (length < 16)
            throw new ArgumentOutOfRangeException(nameof(length), "Password length must be at least 16.");

        // URL-safe base64 avoids quoting/JSON escaping edge cases in HTTP API payloads
        byte[] bytes = RandomNumberGenerator.GetBytes(length);
        string raw = Convert.ToBase64String(bytes)
            .Replace('+', 'A')
            .Replace('/', 'B')
            .TrimEnd('=');
        return raw.Length >= length ? raw[..length] : raw;
    }

    public void Save(SunshineAdminCredentials credentials)
    {
        ArgumentNullException.ThrowIfNull(credentials);
        if (string.IsNullOrWhiteSpace(credentials.Username))
            throw new ArgumentException("Username cannot be empty.", nameof(credentials));
        if (string.IsNullOrWhiteSpace(credentials.Password))
            throw new ArgumentException("Password cannot be empty.", nameof(credentials));

        string? dir = Path.GetDirectoryName(_filePath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        byte[] plainBytes = Encoding.UTF8.GetBytes(credentials.Password);
        byte[] protectedBytes = ProtectedData.Protect(plainBytes, Entropy, DataProtectionScope.CurrentUser);
        Array.Clear(plainBytes);

        var env = new EncryptedEnvelope(
            Version: 1,
            Username: credentials.Username,
            ProtectedPasswordBase64: Convert.ToBase64String(protectedBytes),
            UpdatedAtUtc: DateTimeOffset.UtcNow);

        string tmpPath = _filePath + ".tmp";
        File.WriteAllText(tmpPath, JsonSerializer.Serialize(env, JsonOpts), new UTF8Encoding(false));
        File.Move(tmpPath, _filePath, overwrite: true);
    }

    public SunshineAdminCredentials? TryLoad()
    {
        if (!File.Exists(_filePath))
            return null;

        EncryptedEnvelope? env;
        try
        {
            string json = File.ReadAllText(_filePath, Encoding.UTF8);
            env = JsonSerializer.Deserialize<EncryptedEnvelope>(json);
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            throw new InvalidDataException($"Corrupted credential store file: {_filePath}", ex);
        }

        if (env == null ||
            env.Version != 1 ||
            string.IsNullOrWhiteSpace(env.Username) ||
            string.IsNullOrWhiteSpace(env.ProtectedPasswordBase64))
        {
            throw new InvalidDataException($"Invalid credential store schema: {_filePath}");
        }

        byte[] protectedBytes;
        try
        {
            protectedBytes = Convert.FromBase64String(env.ProtectedPasswordBase64);
        }
        catch (FormatException ex)
        {
            throw new InvalidDataException($"Invalid base64 ciphertext in credential store: {_filePath}", ex);
        }

        byte[] plainBytes;
        try
        {
            plainBytes = ProtectedData.Unprotect(protectedBytes, Entropy, DataProtectionScope.CurrentUser);
        }
        catch (CryptographicException ex)
        {
            throw new InvalidDataException($"Failed to decrypt credential store (DPAPI): {_filePath}", ex);
        }

        try
        {
            string password = Encoding.UTF8.GetString(plainBytes);
            return new SunshineAdminCredentials(env.Username, password);
        }
        finally
        {
            Array.Clear(plainBytes);
        }
    }

    public SunshineAdminCredentials GetOrCreate(string username = DefaultUsername)
    {
        var existing = TryLoad();
        if (existing != null)
            return existing;

        var created = new SunshineAdminCredentials(username, GenerateStrongPassword(32));
        Save(created);
        return created;
    }
}
