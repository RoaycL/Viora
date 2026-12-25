using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace Viora.WinUI.EngineTrial;

/// <summary>
/// What the stable (Flutter) app keeps in its credential store: flutter_secure_storage writes one
/// JSON object of strings, sealed with DPAPI for the Windows user, so the same user can open it.
/// Read only: the stable app goes on using the file.
/// </summary>
internal static class StableVault
{
    /// <summary>Beside the settings file.</summary>
    internal const string FileName = "flutter_secure_storage.dat";

    /// <summary>The entries; empty when there is no file or it is not this user's.</summary>
    internal static Dictionary<string, string> Read(string path)
    {
        var found = new Dictionary<string, string>();
        if (!OperatingSystem.IsWindows() || !File.Exists(path)) return found;
        try
        {
            if (Open(File.ReadAllBytes(path)) is not { } plain) return found;
            using var json = JsonDocument.Parse(plain);
            foreach (var entry in json.RootElement.EnumerateObject())
                if (entry.Value.ValueKind == JsonValueKind.String) found[entry.Name] = entry.Value.GetString()!;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            // Those servers ask for the password again.
        }
        return found;
    }

    private static byte[]? Open(byte[] secret) => Run(secret, CryptUnprotectData);

    /// <summary>For the test: seals as the stable app does.</summary>
    internal static byte[]? Seal(byte[] plain) => Run(plain, CryptProtectData);

    private delegate bool Crypt(ref Blob input, IntPtr description, IntPtr entropy, IntPtr reserved, IntPtr prompt, uint flags, out Blob output);

    private static byte[]? Run(byte[] data, Crypt crypt)
    {
        var pinned = GCHandle.Alloc(data, GCHandleType.Pinned);
        try
        {
            var input = new Blob { Size = data.Length, Data = pinned.AddrOfPinnedObject() };
            if (!crypt(ref input, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, NoPrompt, out var output)) return null;
            try
            {
                var result = new byte[output.Size];
                Marshal.Copy(output.Data, result, 0, output.Size);
                return result;
            }
            finally { LocalFree(output.Data); }
        }
        finally { pinned.Free(); }
    }

    private const uint NoPrompt = 1; // CRYPTPROTECT_UI_FORBIDDEN

    [StructLayout(LayoutKind.Sequential)]
    private struct Blob
    {
        internal int Size;
        internal IntPtr Data;
    }

    [DllImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(ref Blob input, IntPtr description, IntPtr entropy, IntPtr reserved, IntPtr prompt, uint flags, out Blob output);

    [DllImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(ref Blob input, IntPtr description, IntPtr entropy, IntPtr reserved, IntPtr prompt, uint flags, out Blob output);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);
}
