using System.Net;
using HookRelay.Core.Security;

namespace HookRelay.Infrastructure.Security;

public sealed class DnsHostResolver : IHostResolver
{
    public async Task<IReadOnlyList<IPAddress>> ResolveAsync(
        string host,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(host);

        var addresses = await Dns.GetHostAddressesAsync(host, cancellationToken);
        return addresses;
    }
}

