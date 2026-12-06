using System.Security.Claims;
using System.Text.Encodings.Web;
using HookRelay.Infrastructure.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace HookRelay.Api.Auth;

public sealed class ApiKeyAuthenticationHandler : AuthenticationHandler<AuthenticationSchemeOptions>
{
    public const string SchemeName = "ApiKey";
    private const string BearerPrefix = "Bearer ";

    private readonly ApiKeyService _apiKeyService;
    private readonly IProblemDetailsService _problemDetailsService;

    public ApiKeyAuthenticationHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder,
        ApiKeyService apiKeyService,
        IProblemDetailsService problemDetailsService)
        : base(options, logger, encoder)
    {
        ArgumentNullException.ThrowIfNull(apiKeyService);
        ArgumentNullException.ThrowIfNull(problemDetailsService);

        _apiKeyService = apiKeyService;
        _problemDetailsService = problemDetailsService;
    }

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!Request.Headers.TryGetValue("Authorization", out var headerValues) || headerValues.Count != 1)
        {
            return AuthenticateResult.NoResult();
        }

        var header = headerValues[0];
        if (string.IsNullOrWhiteSpace(header) ||
            !header.StartsWith(BearerPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return AuthenticateResult.Fail("Invalid Authorization scheme.");
        }

        var rawToken = header[BearerPrefix.Length..].Trim();
        if (string.IsNullOrEmpty(rawToken))
        {
            return AuthenticateResult.Fail("Missing API key token.");
        }

        var authenticated = await _apiKeyService.AuthenticateAsync(rawToken, Context.RequestAborted);
        if (authenticated is null)
        {
            return AuthenticateResult.Fail("Invalid or revoked API key.");
        }

        var claims = new[]
        {
            new Claim(HookRelayClaimTypes.TenantId, authenticated.TenantId.ToString("D")),
            new Claim(HookRelayClaimTypes.ApiKeyId, authenticated.ApiKeyId.ToString("D")),
            new Claim(HookRelayClaimTypes.KeyPrefix, authenticated.KeyPrefix)
        };

        var identity = new ClaimsIdentity(claims, Scheme.Name);
        var principal = new ClaimsPrincipal(identity);
        var ticket = new AuthenticationTicket(principal, Scheme.Name);

        return AuthenticateResult.Success(ticket);
    }

    protected override async Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        Response.StatusCode = StatusCodes.Status401Unauthorized;
        Response.Headers.WWWAuthenticate = "Bearer";

        await _problemDetailsService.WriteAsync(new ProblemDetailsContext
        {
            HttpContext = Context,
            ProblemDetails = new ProblemDetails
            {
                Type = "https://tools.ietf.org/html/rfc9110#section-15.5.2",
                Title = "Unauthorized",
                Status = StatusCodes.Status401Unauthorized,
                Detail = "A valid API key in the Authorization Bearer header is required."
            }
        });
    }
}

