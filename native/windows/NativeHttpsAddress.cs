using System;
using System.Globalization;
using System.Linq;

namespace Viora.WinUI;

// Parse syntax only: never resolve the host or contact the endpoint.
// Reject URL credentials, query/fragment and encoded separators before Uri
// can normalize them. Errors intentionally never include the input.
internal sealed class InvalidServerAddress() : ArgumentException("Invalid HTTPS server address.") { }

internal static class NativeHttpsAddress
{
    internal const int MaxLength = 2312;

    internal static (Uri Origin, string Prefix) Parse(string input)
    {
        const string scheme = "https://";
        if (input is null || input.Length is < 9 or > MaxLength ||
            !input.StartsWith(scheme, StringComparison.OrdinalIgnoreCase)) throw new InvalidServerAddress();

        int slash = input.IndexOf('/', scheme.Length);
        string authority = slash < 0 ? input[scheme.Length..] : input[scheme.Length..slash];
        if (!authority.All(char.IsAscii)) throw new InvalidServerAddress();
        string prefix = slash < 0 ? "" : input[slash..];
        int colon = authority.IndexOf(':');
        string host = (colon < 0 ? authority : authority[..colon]).ToLowerInvariant();
        int port = 443;
        if (colon >= 0)
        {
            string value = authority[(colon + 1)..];
            if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out port) ||
                port is < 1 or > 65535 || value != port.ToString(CultureInfo.InvariantCulture))
                throw new InvalidServerAddress();
        }
        if (host.Length is < 1 or > 253 || host.Split('.').Any(part => part.Length is < 1 or > 63 ||
            part[0] == '-' || part[^1] == '-' || !part.All(c => char.IsAsciiLetterOrDigit(c) || c == '-')))
            throw new InvalidServerAddress();
        if (prefix.Length > 2048 || prefix.Contains("//", StringComparison.Ordinal))
            throw new InvalidServerAddress();
        if (prefix.EndsWith('/')) prefix = prefix[..^1];
        if (prefix.Length > 0 && prefix[1..].Split('/').Any(part => part.Length is < 1 or > 255 ||
            part is "." or ".." || !part.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '~' or '.')))
            throw new InvalidServerAddress();

        string canonicalAuthority = port == 443 ? host : FormattableString.Invariant($"{host}:{port}");
        if (!Uri.TryCreate(scheme + canonicalAuthority, UriKind.Absolute, out var origin) ||
            origin.IdnHost != host || origin.Port != port) throw new InvalidServerAddress();
        return (origin, prefix);
    }
}
