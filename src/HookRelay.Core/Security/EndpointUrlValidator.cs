using System.Net;
using System.Net.Sockets;
using HookRelay.Core.Options;

namespace HookRelay.Core.Security;

public readonly record struct UrlValidationResult(bool IsValid, Uri? ParsedUri, string? ErrorMessage)
{
    public static UrlValidationResult Success(Uri uri) => new(true, uri, null);

    public static UrlValidationResult Failure(string errorMessage) => new(false, null, errorMessage);
}

public sealed class EndpointUrlValidator
{
    public const int MaxUrlLength = 2048;

    private readonly IHostResolver _hostResolver;

    public EndpointUrlValidator(IHostResolver hostResolver)
    {
        ArgumentNullException.ThrowIfNull(hostResolver);
        _hostResolver = hostResolver;
    }

    public async Task<UrlValidationResult> ValidateAsync(
        string? url,
        DeliveryOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);

        if (string.IsNullOrWhiteSpace(url))
        {
            return UrlValidationResult.Failure("URL is required.");
        }

        if (url.Length > MaxUrlLength)
        {
            return UrlValidationResult.Failure($"URL length must not exceed {MaxUrlLength} characters.");
        }

        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return UrlValidationResult.Failure("URL must be a valid absolute URI.");
        }

        var isHttps = string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
        var isHttp = string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase);

        if (!isHttps && !(isHttp && options.AllowHttp))
        {
            return options.AllowHttp
                ? UrlValidationResult.Failure("URL scheme must be http or https.")
                : UrlValidationResult.Failure("URL scheme must be https.");
        }

        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            return UrlValidationResult.Failure("URL must not contain user info.");
        }

        if (string.IsNullOrWhiteSpace(uri.DnsSafeHost))
        {
            return UrlValidationResult.Failure("URL host is required.");
        }

        if (!options.AllowPrivateNetworks)
        {
            if (IPAddress.TryParse(uri.DnsSafeHost, out var literalAddress))
            {
                if (!IpAddressSafetyValidator.IsPublicAddress(literalAddress))
                {
                    return UrlValidationResult.Failure("URL resolves to a forbidden or private network address.");
                }

                return UrlValidationResult.Success(uri);
            }

            IReadOnlyList<IPAddress> addresses;
            try
            {
                addresses = await _hostResolver.ResolveAsync(uri.DnsSafeHost, cancellationToken);
            }
            catch (SocketException)
            {
                return UrlValidationResult.Failure("URL host could not be resolved.");
            }

            if (addresses.Count == 0)
            {
                return UrlValidationResult.Failure("URL host could not be resolved.");
            }

            foreach (var address in addresses)
            {
                if (!IpAddressSafetyValidator.IsPublicAddress(address))
                {
                    return UrlValidationResult.Failure("URL resolves to a forbidden or private network address.");
                }
            }
        }

        return UrlValidationResult.Success(uri);
    }
}
