// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace Content.Server.Roleplay;

/// <summary>
/// Keeps the API key in the server data folder. On Windows it is encrypted for the current account with DPAPI,
/// elsewhere the file is readable by its owner only. The value is never logged and never sent to clients.
/// </summary>
internal sealed class SecretStore(string? path)
{
    public const string EnvironmentVariable = "WEGA_RP_KEY";
    private string? _memory;

    public string? Load()
    {
        if (Environment.GetEnvironmentVariable(EnvironmentVariable) is { Length: > 0 } env)
            return env.Trim();
        if (_memory != null || path == null || !File.Exists(path))
            return _memory;
        try
        {
            var data = File.ReadAllBytes(path);
            return _memory = Encoding.UTF8.GetString(OperatingSystem.IsWindows() ? Crypt(data, false) : data).Trim();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or Win32Exception)
        {
            return null; // Copied from another account or damaged: the user enters the key again.
        }
    }

    public void Save(string key)
    {
        key = key.Trim();
        if (key.Length is < 8 or > 400 || key.AsSpan().ContainsAnyExceptInRange('!', '~'))
            throw new InvalidDataException("Это не похоже на ключ API.");
        _memory = key;
        if (path == null)
            return;
        var data = Encoding.UTF8.GetBytes(key);
        if (OperatingSystem.IsWindows())
        {
            File.WriteAllBytes(path, Crypt(data, true));
            return;
        }

        using var file = new FileStream(path, new FileStreamOptions
        {
            Mode = FileMode.Create, Access = FileAccess.Write, UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
        });
        file.Write(data);
    }

    public void Delete()
    {
        _memory = null;
        if (path != null)
            File.Delete(path);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Blob
    {
        public int Size;
        public IntPtr Data;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptProtectData(ref Blob input, string? description, IntPtr entropy, IntPtr reserved, IntPtr prompt, int flags, out Blob output);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptUnprotectData(ref Blob input, IntPtr description, IntPtr entropy, IntPtr reserved, IntPtr prompt, int flags, out Blob output);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);

    private static byte[] Crypt(byte[] data, bool protect)
    {
        const int noUi = 1;
        var input = new Blob { Size = data.Length, Data = Marshal.AllocHGlobal(Math.Max(1, data.Length)) };
        try
        {
            Marshal.Copy(data, 0, input.Data, data.Length);
            var ok = protect
                ? CryptProtectData(ref input, "ss14-companion", IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, noUi, out var output)
                : CryptUnprotectData(ref input, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, noUi, out output);
            if (!ok)
                throw new Win32Exception(Marshal.GetLastWin32Error());
            try
            {
                var result = new byte[output.Size];
                Marshal.Copy(output.Data, result, 0, output.Size);
                return result;
            }
            finally
            {
                LocalFree(output.Data);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(input.Data);
        }
    }
}
