using System.Net.Http.Headers;
using System.Net.Http.Json;
using HookRelay.Api.Auth;
using HookRelay.Api.Contracts;
using Shouldly;

namespace HookRelay.IntegrationTests;

internal static class TestApiHelpers
{
    public static async Task<CreateTenantResponse> CreateTenantAsync(
        HttpClient client,
        string name = "Acme Inc.")
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/admin/tenants")
        {
            Content = JsonContent.Create(new CreateTenantRequest(name))
        };
        request.Headers.Add(AdminKeyEndpointFilter.HeaderName, DatabaseApiFactory.AdminKey);

        using var response = await client.SendAsync(request);
        response.EnsureSuccessStatusCode();

        var created = await response.Content.ReadFromJsonAsync<CreateTenantResponse>();
        created.ShouldNotBeNull();
        return created;
    }

    public static void AuthorizeWithBearer(this HttpClient client, string apiKeySecret)
    {
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", apiKeySecret);
    }
}

