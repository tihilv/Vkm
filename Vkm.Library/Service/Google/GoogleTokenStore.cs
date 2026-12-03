using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace Vkm.Library.Service.Google;

public interface IGoogleTokenStore
{
    Task<byte[]> ReadAsync();
    Task WriteAsync(byte[] data);
    Task DeleteAsync();
}

/// <summary>Persists one opaque token document, protected for the current Windows user.</summary>
public sealed class GoogleTokenStore : IGoogleTokenStore
{
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private readonly string _path;

    public GoogleTokenStore(string path = null)
    {
        _path = path ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Vkm", "Google", "tokens.dat");
    }

    public async Task<byte[]> ReadAsync()
    {
        await Gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!File.Exists(_path)) return null;
            return Transform(await File.ReadAllBytesAsync(_path).ConfigureAwait(false), false);
        }
        finally { Gate.Release(); }
    }

    public async Task WriteAsync(byte[] data)
    {
        if (data == null) throw new ArgumentNullException(nameof(data));
        await Gate.WaitAsync().ConfigureAwait(false);
        string temporary = null;
        try
        {
            byte[] encrypted = Transform(data, true);
            string directory = Path.GetDirectoryName(Path.GetFullPath(_path));
            Directory.CreateDirectory(directory);
            temporary = Path.Combine(directory, "." + Guid.NewGuid().ToString("N") + ".tmp");
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                await stream.WriteAsync(encrypted).ConfigureAwait(false);
                stream.Flush(true);
            }
            File.Move(temporary, _path, true);
            temporary = null;
        }
        finally
        {
            try { if (temporary != null && File.Exists(temporary)) File.Delete(temporary); }
            finally { Gate.Release(); }
        }
    }

    public async Task DeleteAsync()
    {
        await Gate.WaitAsync().ConfigureAwait(false);
        try { File.Delete(_path); }
        finally { Gate.Release(); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Blob { public int Length; public IntPtr Data; }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptProtectData(ref Blob input, string description, IntPtr entropy, IntPtr reserved,
        IntPtr prompt, int flags, out Blob output);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptUnprotectData(ref Blob input, IntPtr description, IntPtr entropy, IntPtr reserved,
        IntPtr prompt, int flags, out Blob output);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);

    private static byte[] Transform(byte[] data, bool protect)
    {
        var input = new Blob { Length = data.Length, Data = Marshal.AllocHGlobal(Math.Max(1, data.Length)) };
        Blob output = default;
        try
        {
            Marshal.Copy(data, 0, input.Data, data.Length);
            bool success = protect
                ? CryptProtectData(ref input, null, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 1, out output)
                : CryptUnprotectData(ref input, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 1, out output);
            if (!success) throw new CryptographicException(Marshal.GetLastWin32Error());
            var result = new byte[output.Length];
            Marshal.Copy(output.Data, result, 0, result.Length);
            return result;
        }
        finally
        {
            Marshal.FreeHGlobal(input.Data);
            if (output.Data != IntPtr.Zero) LocalFree(output.Data);
        }
    }
}