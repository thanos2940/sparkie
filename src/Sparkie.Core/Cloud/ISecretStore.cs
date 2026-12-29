using System.Security.Cryptography;
using System.Text;

namespace Sparkie.Core.Cloud;

/// <summary>
/// Stores small user secrets (such as the optional Govee OpenAPI key) outside <c>config.json</c>.
/// Platform implementations use OS-protected user storage (Windows DPAPI CurrentUser).
/// </summary>
public interface ISecretStore
{
    public const string GoveeApiKeyName = "govee-api-key";

    string? Load(string name);

    void Save(string name, string value);

    void Delete(string name);
}

/// <summary>
/// Cross-platform file-backed secret store used on non-Windows hosts.
/// Writes secrets to a dedicated user-only (0600) file outside <c>config.json</c>.
/// </summary>
public sealed class UserFileSecretStore(string directory) : ISecretStore
{
    private readonly string _directory = directory ?? throw new ArgumentNullException(nameof(directory));
    private readonly Lock _gate = new();

    public string? Load(string name)
    {
        ValidateName(name);
        lock (_gate)
        {
            var path = GetPath(name);
            if (!File.Exists(path))
            {
                return null;
            }

            try
            {
                var raw = File.ReadAllBytes(path);
                var plain = UnprotectLocal(raw);
                return string.IsNullOrWhiteSpace(plain) ? null : plain;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
            {
                return null;
            }
        }
    }

    public void Save(string name, string value)
    {
        ValidateName(name);
        var trimmed = (value ?? string.Empty).Trim();
        if (trimmed.Length == 0)
        {
            Delete(name);
            return;
        }

        lock (_gate)
        {
            Directory.CreateDirectory(_directory);
            var path = GetPath(name);
            var temp = path + ".tmp";
            var protectedBytes = ProtectLocal(trimmed);
            File.WriteAllBytes(temp, protectedBytes);
            if (!OperatingSystem.IsWindows())
            {
                try
                {
                    File.SetUnixFileMode(temp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
                {
                }
            }

            File.Move(temp, path, overwrite: true);
        }
    }

    public void Delete(string name)
    {
        ValidateName(name);
        lock (_gate)
        {
            var path = GetPath(name);
            if (File.Exists(path))
            {
                try
                {
                    File.Delete(path);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }
        }
    }

    private string GetPath(string name) => Path.Combine(_directory, $"{name}.secret");

    private static void ValidateName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.Contains("..", StringComparison.Ordinal))
        {
            throw new ArgumentException("Invalid secret name.", nameof(name));
        }
    }

    // Machine+user scoped AES-GCM envelope so secrets are not stored as raw plaintext on disk even on non-Windows hosts.
    private static byte[] ProtectLocal(string plaintext)
    {
        var key = DeriveLocalKey();
        var nonce = RandomNumberGenerator.GetBytes(12);
        var plainBytes = Encoding.UTF8.GetBytes(plaintext);
        var cipher = new byte[plainBytes.Length];
        var tag = new byte[16];
        using var aes = new AesGcm(key, 16);
        aes.Encrypt(nonce, plainBytes, cipher, tag);

        var output = new byte[nonce.Length + tag.Length + cipher.Length];
        Buffer.BlockCopy(nonce, 0, output, 0, nonce.Length);
        Buffer.BlockCopy(tag, 0, output, nonce.Length, tag.Length);
        Buffer.BlockCopy(cipher, 0, output, nonce.Length + tag.Length, cipher.Length);
        return output;
    }

    private static string UnprotectLocal(byte[] payload)
    {
        if (payload.Length < 28)
        {
            throw new CryptographicException("Invalid secret payload.");
        }

        var key = DeriveLocalKey();
        var nonce = payload.AsSpan(0, 12);
        var tag = payload.AsSpan(12, 16);
        var cipher = payload.AsSpan(28);
        var plainBytes = new byte[cipher.Length];
        using var aes = new AesGcm(key, 16);
        aes.Decrypt(nonce, cipher, tag, plainBytes);
        return Encoding.UTF8.GetString(plainBytes);
    }

    private static byte[] DeriveLocalKey()
    {
        var seed = $"SparkieSecretV1|{Environment.UserName}|{Environment.MachineName}";
        return SHA256.HashData(Encoding.UTF8.GetBytes(seed));
    }
}

/// <summary>In-memory secret store for tests.</summary>
public sealed class InMemorySecretStore : ISecretStore
{
    private readonly Dictionary<string, string> _values = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();

    public string? Load(string name)
    {
        lock (_gate)
        {
            return _values.TryGetValue(name, out var value) ? value : null;
        }
    }

    public void Save(string name, string value)
    {
        var trimmed = (value ?? string.Empty).Trim();
        lock (_gate)
        {
            if (trimmed.Length == 0)
            {
                _values.Remove(name);
            }
            else
            {
                _values[name] = trimmed;
            }
        }
    }

    public void Delete(string name)
    {
        lock (_gate)
        {
            _values.Remove(name);
        }
    }
}
