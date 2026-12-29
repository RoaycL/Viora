using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using uniffi.viora_engine;
using Windows.Security.Credentials;

namespace Viora.WinUI.EngineTrial;

/// <summary>Windows Credential Manager (per user, encrypted by Windows).</summary>
internal sealed class CredentialVault : ISecretVault
{
    private const string Resource = "Viora engine trial";
    private readonly PasswordVault _vault = new();
    // Cache both present secrets and missing keys (null) so UI-thread reads do not
    // issue repeated synchronous WinRT RPCs or throw 0x80070490 on every navigation.
    private readonly ConcurrentDictionary<string, string?> _cache = new(StringComparer.Ordinal);

    public string? Get(string key)
    {
        if (_cache.TryGetValue(key, out var cached)) return cached;
        string? value;
        try
        {
            var credential = _vault.Retrieve(Resource, key);
            credential.RetrievePassword();
            value = credential.Password;
        }
        catch (Exception)
        {
            value = null; // not saved (Retrieve throws for a missing entry)
        }
        _cache[key] = value;
        return value;
    }

    public void Put(string key, string? value)
    {
        var normalized = string.IsNullOrEmpty(value) ? null : value;
        if (normalized is null && _cache.TryGetValue(key, out var existing) && existing is null)
            return;
        try
        {
            if (!_cache.TryGetValue(key, out var prior) || prior is not null)
            {
                try { _vault.Remove(_vault.Retrieve(Resource, key)); } catch (Exception) { }
            }
            if (normalized is not null) _vault.Add(new PasswordCredential(Resource, key, normalized));
            _cache[key] = normalized;
        }
        catch (Exception e)
        {
            // Only costs the convenience: sign in again next time. Never log the value.
            System.Diagnostics.Debug.WriteLine($"engine trial vault: could not save {key} (0x{e.HResult:X8})");
        }
    }

    public IReadOnlyCollection<string> Keys()
    {
        try
        {
            return _vault.FindAllByResource(Resource).Select(c => c.UserName).ToArray();
        }
        catch (Exception)
        {
            return []; // FindAllByResource throws when nothing is saved
        }
    }
}
