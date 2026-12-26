#if DEBUG
using System;
using System.Globalization;
using System.Security.Cryptography.X509Certificates;

namespace Viora.WinUI;

// This is an isolated test entry, not a URL parser or app configuration.
internal sealed class HttpsFixtureLaunch(int provider, int port, string publicCa, string mode)
{
    internal const string Flag = "--viora-https-fixture-window";
    internal int Provider { get; } = provider;
    internal int Port { get; } = port;
    internal bool Smoke => mode != "browse";
    internal bool InShell => mode == "shell-smoke" || HomeSmoke;
    internal bool HomeSmoke => mode == "shell-home-smoke" || HomePlaySmoke;
    internal bool HomePlaySmoke => mode is "shell-home-play-keyboard-smoke" or "shell-home-play-mouse-smoke" ||
        HomePlayLifecycleSmoke;
    internal bool HomePlayLifecycleSmoke => mode == "shell-home-play-lifecycle-smoke";
    internal bool HomePlayByMouse => mode == "shell-home-play-mouse-smoke";
    internal string? ResumeCase => mode switch
    {
        "resume-continue" or "resume-start" or "resume-zero" or "resume-unavailable" or "resume-out-of-range" or "resume-denied" => mode,
        _ => null,
    };
    internal string Base => FormattableString.Invariant($"https://127.0.0.1:{Port}/fixture");

    internal static bool Requested(string[] args) => args is [_, Flag, ..];

    internal static HttpsFixtureLaunch Parse(string[] args)
    {
        if (args is not [_, Flag, "emby" or "jellyfin", var port, var ca, "browse" or "smoke" or "shell-smoke" or "shell-home-smoke" or "shell-home-play-keyboard-smoke" or "shell-home-play-mouse-smoke" or "shell-home-play-lifecycle-smoke" or "resume-continue" or "resume-start" or "resume-zero" or
                "resume-unavailable" or "resume-out-of-range" or "resume-denied"] ||
            !int.TryParse(port, NumberStyles.None, CultureInfo.InvariantCulture, out int value) ||
            value is < 1024 or > 65535 || port != value.ToString(CultureInfo.InvariantCulture) ||
            ca.Length is < 100 or > 4096)
            throw new InvalidOperationException("Expected an isolated HTTPS fixture launch.");
        return new HttpsFixtureLaunch(args[2] == "emby" ? 1 : 2, value, ca, args[5]);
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
