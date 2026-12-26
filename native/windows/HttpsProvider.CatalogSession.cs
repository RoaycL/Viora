#if DEBUG
namespace Viora.WinUI;

internal static partial class ProviderDiscovery
{
    internal sealed partial class HttpsProvider
    {
        // A failed optional resource is not necessarily a retired session.
        // The fixture UI must confirm the provider's exact account identity.
        internal bool HasActiveAccount(Account account)
        {
            lock (_gate) return !_closed && ReferenceEquals(_current, account) && _token is not null;
        }
    }
}
#endif
