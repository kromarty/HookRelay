using System.Net;
using System.Net.Http.Json;
using System.Text;
using HookRelay.Api.Auth;
using HookRelay.Api.Contracts;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Shouldly;

namespace HookRelay.IntegrationTests;

[Collection(PostgresDatabaseSuite.Name)]
public sealed class AdminTenantEndpointsTests : IAsyncLifetime
{
    private readonly PostgresContainerFixture _fixture;

    public AdminTenantEndpointsTests(PostgresContainerFixture fixture)
    {
        _fixture = fixture;
    }

    public Task InitializeAsync() => _fixture.Factory.ResetDatabaseAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task CreateTenant_ValidAdminKey_ReturnsCreatedWithOneTimeApiKeySecret()
    {
        using var client = _fixture.Factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/admin/tenants")
        {
            Content = JsonContent.Create(new CreateTenantRequest("Acme Corp"))
        };
        request.Headers.Add(AdminKeyEndpointFilter.HeaderName, DatabaseApiFactory.AdminKey);

        using var response = await client.SendAsync(request);

        response.StatusCode.ShouldBe(HttpStatusCode.Created);
        var body = await response.Content.ReadFromJsonAsync<CreateTenantResponse>();
        body.ShouldNotBeNull();
        body.Id.Version.ShouldBe(7);
        body.Name.ShouldBe("Acme Corp");
        body.ApiKey.Id.Version.ShouldBe(7);
        body.ApiKey.Prefix.Length.ShouldBe(16);
        body.ApiKey.Secret.ShouldStartWith("hr_live_");
        body.ApiKey.Secret.ShouldStartWith(body.ApiKey.Prefix);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("wrong-admin-key")]
    public async Task CreateTenant_MissingOrInvalidAdminKey_ReturnsUnauthorizedProblemDetails(string? headerValue)
    {
        using var client = _fixture.Factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/admin/tenants")
        {
            Content = JsonContent.Create(new CreateTenantRequest("Acme Corp"))
        };

        if (headerValue is not null)
        {
            request.Headers.Add(AdminKeyEndpointFilter.HeaderName, headerValue);
        }

        using var response = await client.SendAsync(request);

        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        response.Content.Headers.ContentType?.MediaType.ShouldBe("application/problem+json");
        var problem = await response.Content.ReadFromJsonAsync<ProblemDetails>();
        problem.ShouldNotBeNull();
        problem.Status.ShouldBe(401);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task CreateTenant_BlankName_ReturnsUnprocessableEntityValidationProblem(string? name)
    {
        using var client = _fixture.Factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/admin/tenants")
        {
            Content = JsonContent.Create(new CreateTenantRequest(name))
        };
        request.Headers.Add(AdminKeyEndpointFilter.HeaderName, DatabaseApiFactory.AdminKey);

        using var response = await client.SendAsync(request);

        response.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
        response.Content.Headers.ContentType?.MediaType.ShouldBe("application/problem+json");
        var problem = await response.Content.ReadFromJsonAsync<HttpValidationProblemDetails>();
        problem.ShouldNotBeNull();
        problem.Errors.ShouldContainKey("name");
    }

    [Fact]
    public async Task CreateTenant_MalformedJsonBody_ReturnsBadRequestProblemDetails()
    {
        using var client = _fixture.Factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/admin/tenants")
        {
            Content = new StringContent("{ invalid json", Encoding.UTF8, "application/json")
        };
        request.Headers.Add(AdminKeyEndpointFilter.HeaderName, DatabaseApiFactory.AdminKey);

        using var response = await client.SendAsync(request);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        response.Content.Headers.ContentType?.MediaType.ShouldBe("application/problem+json");
    }
}
