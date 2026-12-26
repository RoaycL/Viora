using System;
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

    public string? Get(string key)
    {
        try
        {
            var credential = _vault.Retrieve(Resource, key);
            credential.RetrievePassword();
            return credential.Password;
        }
        catch (Exception)
        {
            return null; // not saved (Retrieve throws for a missing entry)
        }
    }

    public void Put(string key, string? value)
    {
        try
        {
            try { _vault.Remove(_vault.Retrieve(Resource, key)); } catch (Exception) { }
            if (!string.IsNullOrEmpty(value)) _vault.Add(new PasswordCredential(Resource, key, value));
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
