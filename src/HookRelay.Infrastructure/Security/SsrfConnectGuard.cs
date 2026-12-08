using System.Net;
using System.Net.Sockets;
using System.Runtime.ExceptionServices;
using HookRelay.Core.Options;
using HookRelay.Core.Security;
using Microsoft.Extensions.Options;

namespace HookRelay.Infrastructure.Security;

public sealed class SsrfConnectGuard
{
    private readonly IHostResolver _hostResolver;
    private readonly IOptions<DeliveryOptions> _deliveryOptions;

    public SsrfConnectGuard(
        IHostResolver hostResolver,
        IOptions<DeliveryOptions> deliveryOptions)
    {
        ArgumentNullException.ThrowIfNull(hostResolver);
        ArgumentNullException.ThrowIfNull(deliveryOptions);

        _hostResolver = hostResolver;
        _deliveryOptions = deliveryOptions;
    }

    public async ValueTask<Stream> ConnectAsync(
        SocketsHttpConnectionContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        var host = context.DnsEndPoint.Host;
        var port = context.DnsEndPoint.Port;

        IReadOnlyList<IPAddress> addresses = IPAddress.TryParse(host, out var literalAddress)
            ? [literalAddress]
            : await _hostResolver.ResolveAsync(host, cancellationToken);

        if (addresses.Count == 0)
        {
            throw new HttpRequestException($"Host '{host}' resolved to no IP addresses.");
        }

        if (!_deliveryOptions.Value.AllowPrivateNetworks)
        {
            foreach (var address in addresses)
            {
                if (!IpAddressSafetyValidator.IsPublicAddress(address))
                {
                    throw new SsrfBlockedException(
                        "Connection blocked by SSRF policy: target resolves to a forbidden or private network address.");
                }
            }
        }

        Exception? lastException = null;

        foreach (var address in addresses)
        {
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp)
            {
                NoDelay = true
            };

            try
            {
                await socket.ConnectAsync(address, port, cancellationToken);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (OperationCanceledException)
            {
                socket.Dispose();
                throw;
            }
            catch (Exception ex)
            {
                socket.Dispose();
                lastException = ex;
            }
        }

        if (lastException is not null)
        {
            ExceptionDispatchInfo.Capture(lastException).Throw();
        }

        throw new HttpRequestException($"Unable to connect to '{host}:{port}'.");
    }
}

