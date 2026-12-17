#if DEBUG
using System;
using System.Globalization;
using System.Security.Cryptography.X509Certificates;

namespace Viora.WinUI;

// This is an isolated test entry, not a URL parser or app configuration.
internal sealed class HttpsFixtureLaunch(int provider, int port, string publicCa, bool smoke)
{
    internal const string Flag = "--viora-https-fixture-window";
    internal int Provider { get; } = provider;
    internal int Port { get; } = port;
    internal bool Smoke { get; } = smoke;
    internal string Base => FormattableString.Invariant($"https://127.0.0.1:{Port}/fixture");

    internal static bool Requested(string[] args) => args is [_, Flag, ..];

    internal static HttpsFixtureLaunch Parse(string[] args)
    {
        if (args is not [_, Flag, "emby" or "jellyfin", var port, var ca, "browse" or "smoke"] ||
            !int.TryParse(port, NumberStyles.None, CultureInfo.InvariantCulture, out int value) ||
            value is < 1024 or > 65535 || port != value.ToString(CultureInfo.InvariantCulture) ||
            ca.Length is < 100 or > 4096)
            throw new InvalidOperationException("Expected an isolated HTTPS fixture launch.");
        return new HttpsFixtureLaunch(args[2] == "emby" ? 1 : 2, value, ca, args[5] == "smoke");
    }

    // The public ephemeral root is passed in process args, never read from a
    // path, installed in a trust store, or interpreted as a URL/credential.
    internal X509Certificate2 LoadRoot()
    {
        byte[] der = Convert.FromBase64String(publicCa);
        var root = X509CertificateLoader.LoadCertificate(der);
        if (root.RawData.AsSpan().SequenceEqual(der) && !root.HasPrivateKey &&
            root.SubjectName.RawData.AsSpan().SequenceEqual(root.IssuerName.RawData) &&
            root.Subject.StartsWith("CN=Viora-", StringComparison.Ordinal) &&
            Guid.TryParseExact(root.Subject["CN=Viora-".Length..], "N", out _) &&
            root.Extensions["2.5.29.19"] is X509BasicConstraintsExtension { CertificateAuthority: true })
            return root;
        root.Dispose();
        throw new InvalidOperationException("Expected a public synthetic fixture root.");
    }
}
#endif
