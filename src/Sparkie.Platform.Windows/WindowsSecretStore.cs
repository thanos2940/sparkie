using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Sparkie.Core.Cloud;

namespace Sparkie.Platform.Windows;

/// <summary>
/// Stores user secrets encrypted with Windows DPAPI (<c>CryptProtectData</c>, current-user scope) in a dedicated file
/// outside <c>config.json</c>.
/// </summary>
public sealed class WindowsSecretStore(string directory) : ISecretStore
{
    private const uint CryptProtectUiForbidden = 0x1;
    private static readonly byte[] Entropy = "Sparkie.Govee.Secret.v1"u8.ToArray();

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
                var protectedBytes = File.ReadAllBytes(path);
                if (protectedBytes.Length == 0)
                {
                    return null;
                }

                var plainBytes = Unprotect(protectedBytes);
                var value = Encoding.UTF8.GetString(plainBytes).Trim();
                return value.Length == 0 ? null : value;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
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
            var protectedBytes = Protect(Encoding.UTF8.GetBytes(trimmed));
            File.WriteAllBytes(temp, protectedBytes);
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

    private string GetPath(string name) => Path.Combine(_directory, $"{name}.dpapi");

    private static void ValidateName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.Contains("..", StringComparison.Ordinal))
        {
            throw new ArgumentException("Invalid secret name.", nameof(name));
        }
    }

    private static unsafe byte[] Protect(byte[] plaintext)
    {
        fixed (byte* pPlain = plaintext)
        fixed (byte* pEntropy = Entropy)
        {
            var inBlob = new DataBlob { Size = (uint)plaintext.Length, Data = (nint)pPlain };
            var entropyBlob = new DataBlob { Size = (uint)Entropy.Length, Data = (nint)pEntropy };
            if (!CryptProtectData(ref inBlob, null, ref entropyBlob, 0, 0, CryptProtectUiForbidden, out var outBlob))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }

            try
            {
                var result = new byte[outBlob.Size];
                if (outBlob.Size > 0)
                {
                    Marshal.Copy(outBlob.Data, result, 0, result.Length);
                }

                return result;
            }
            finally
            {
                if (outBlob.Data != 0)
                {
                    _ = LocalFree(outBlob.Data);
                }
            }
        }
    }

    private static unsafe byte[] Unprotect(byte[] ciphertext)
    {
        fixed (byte* pCipher = ciphertext)
        fixed (byte* pEntropy = Entropy)
        {
            var inBlob = new DataBlob { Size = (uint)ciphertext.Length, Data = (nint)pCipher };
            var entropyBlob = new DataBlob { Size = (uint)Entropy.Length, Data = (nint)pEntropy };
            if (!CryptUnprotectData(ref inBlob, out var description, ref entropyBlob, 0, 0, CryptProtectUiForbidden, out var outBlob))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }

            try
            {
                var result = new byte[outBlob.Size];
                if (outBlob.Size > 0)
                {
                    Marshal.Copy(outBlob.Data, result, 0, result.Length);
                }

                return result;
            }
            finally
            {
                if (description != 0)
                {
                    _ = LocalFree(description);
                }

                if (outBlob.Data != 0)
                {
                    _ = LocalFree(outBlob.Data);
                }
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public uint Size;
        public nint Data;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(
        ref DataBlob pDataIn,
        string? szDataDescr,
        ref DataBlob pOptionalEntropy,
        nint pvReserved,
        nint pPromptStruct,
        uint dwFlags,
        out DataBlob pDataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(
        ref DataBlob pDataIn,
        out nint ppszDataDescr,
        ref DataBlob pOptionalEntropy,
        nint pvReserved,
        nint pPromptStruct,
        uint dwFlags,
        out DataBlob pDataOut);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern nint LocalFree(nint hMem);
}
