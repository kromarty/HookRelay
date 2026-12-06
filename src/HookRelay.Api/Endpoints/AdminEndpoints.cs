using HookRelay.Api.Auth;
using HookRelay.Api.Contracts;
using HookRelay.Infrastructure.Services;

namespace HookRelay.Api.Endpoints;

internal static class AdminEndpoints
{
    public static IEndpointRouteBuilder MapAdminEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/admin")
            .AddEndpointFilter<AdminKeyEndpointFilter>()
            .WithTags("Admin");

        group.MapPost("/tenants", CreateTenantAsync)
            .Produces<CreateTenantResponse>(StatusCodes.Status201Created)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesValidationProblem(StatusCodes.Status422UnprocessableEntity);

        return app;
    }

    private static async Task<IResult> CreateTenantAsync(
        CreateTenantRequest? request,
        TenantService tenantService,
        CancellationToken cancellationToken)
    {
        if (request is null)
        {
            return ProblemResults.BadRequest("Request body is required.");
        }

        var (result, validation) = await tenantService.CreateTenantAsync(request.Name, cancellationToken);
        if (validation is not null)
        {
            return ProblemResults.ValidationError(validation.Errors);
        }

        var response = new CreateTenantResponse(
            result!.Tenant.Id,
            result.Tenant.Name,
            new CreatedTenantApiKeyDto(
                result.ApiKey.Id,
                result.ApiKey.KeyPrefix,
                result.ApiKeySecret));

        return Results.Created($"/admin/tenants/{result.Tenant.Id}", response);
    }
}

