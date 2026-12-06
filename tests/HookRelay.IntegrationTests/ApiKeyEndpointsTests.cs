using System.Net;
using System.Net.Http.Json;
using HookRelay.Api.Contracts;
using HookRelay.Infrastructure.Security;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using Shouldly;

namespace HookRelay.IntegrationTests;

[Collection(PostgresDatabaseSuite.Name)]
public sealed class ApiKeyEndpointsTests : IAsyncLifetime
{
    private readonly PostgresContainerFixture _fixture;

    public ApiKeyEndpointsTests(PostgresContainerFixture fixture)
    {
        _fixture = fixture;
    }

    public Task InitializeAsync() => _fixture.Factory.ResetDatabaseAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task ListApiKeys_WithoutBearerHeader_ReturnsUnauthorizedProblemDetails()
    {
        using var client = _fixture.Factory.CreateClient();

        using var response = await client.GetAsync(new Uri("/v1/api-keys", UriKind.Relative));

        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        response.Content.Headers.ContentType?.MediaType.ShouldBe("application/problem+json");
    }

    [Fact]
    public async Task CreateAndListApiKeys_ValidTenant_StoresHashOnlyAndListsActiveWithoutSecrets()
    {
        using var client = _fixture.Factory.CreateClient();
        var tenant = await TestApiHelpers.CreateTenantAsync(client);
        client.AuthorizeWithBearer(tenant.ApiKey.Secret);

        using var createResponse = await client.PostAsJsonAsync("/v1/api-keys", new CreateApiKeyRequest("ci-runner"));

        createResponse.StatusCode.ShouldBe(HttpStatusCode.Created);
        var createdKey = await createResponse.Content.ReadFromJsonAsync<CreateApiKeyResponse>();
        createdKey.ShouldNotBeNull();
        createdKey.Secret.ShouldStartWith("hr_live_");
        createdKey.Prefix.Length.ShouldBe(16);

        using var listResponse = await client.GetAsync(new Uri("/v1/api-keys?limit=10", UriKind.Relative));
        listResponse.StatusCode.ShouldBe(HttpStatusCode.OK);
        var rawJson = await listResponse.Content.ReadAsStringAsync();
        rawJson.ShouldNotContain(createdKey.Secret);
        rawJson.ShouldNotContain(tenant.ApiKey.Secret);

        var page = await listResponse.Content.ReadFromJsonAsync<PagedResponse<ApiKeyItemResponse>>();
        page.ShouldNotBeNull();
        page.Items.Count.ShouldBe(2);
        page.Items[0].Id.ShouldBe(createdKey.Id);
        page.Items[1].Id.ShouldBe(tenant.ApiKey.Id);

        await using var connection = new NpgsqlConnection(_fixture.ConnectionString);
        await connection.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            "SELECT key_prefix, key_hash FROM api_keys WHERE id = @id;",
            connection);
        cmd.Parameters.AddWithValue("id", createdKey.Id);

        await using var reader = await cmd.ExecuteReaderAsync();
        (await reader.ReadAsync()).ShouldBeTrue();
        var storedPrefix = reader.GetString(0);
        var storedHash = reader.GetString(1);

        storedPrefix.ShouldBe(createdKey.Prefix);
        storedHash.ShouldNotBe(createdKey.Secret);
        storedHash.ShouldBe(ApiKeyGenerator.ComputeSha256Hex(createdKey.Secret));
    }

    [Fact]
    public async Task RevokeApiKey_SecondaryKey_RevokesKeyRejectsAuthAndHidesFromActiveList()
    {
        using var client = _fixture.Factory.CreateClient();
        var tenant = await TestApiHelpers.CreateTenantAsync(client);
        client.AuthorizeWithBearer(tenant.ApiKey.Secret);

        using var createResp = await client.PostAsJsonAsync("/v1/api-keys", new CreateApiKeyRequest("temp-key"));
        var secondary = await createResp.Content.ReadFromJsonAsync<CreateApiKeyResponse>();
        secondary.ShouldNotBeNull();

        using var deleteResp = await client.DeleteAsync(new Uri($"/v1/api-keys/{secondary.Id}", UriKind.Relative));
        deleteResp.StatusCode.ShouldBe(HttpStatusCode.NoContent);

        using var listResp = await client.GetAsync(new Uri("/v1/api-keys", UriKind.Relative));
        var page = await listResp.Content.ReadFromJsonAsync<PagedResponse<ApiKeyItemResponse>>();
        page.ShouldNotBeNull();
        page.Items.ShouldNotContain(k => k.Id == secondary.Id);

        using var revokedClient = _fixture.Factory.CreateClient();
        revokedClient.AuthorizeWithBearer(secondary.Secret);
        using var authAttempt = await revokedClient.GetAsync(new Uri("/v1/api-keys", UriKind.Relative));
        authAttempt.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task RevokeApiKey_CurrentKeyWhenLastActive_ReturnsConflictProblemDetails()
    {
        using var client = _fixture.Factory.CreateClient();
        var tenant = await TestApiHelpers.CreateTenantAsync(client);
        client.AuthorizeWithBearer(tenant.ApiKey.Secret);

        using var response = await client.DeleteAsync(new Uri($"/v1/api-keys/{tenant.ApiKey.Id}", UriKind.Relative));

        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        response.Content.Headers.ContentType?.MediaType.ShouldBe("application/problem+json");
        var problem = await response.Content.ReadFromJsonAsync<ProblemDetails>();
        problem.ShouldNotBeNull();
        problem.Status.ShouldBe(409);
    }

    [Fact]
    public async Task Authenticate_MultipleRequestsWithinMinute_UpdatesLastUsedAtAtMostOncePerMinute()
    {
        var fakeTime = new FakeTimeProvider(new DateTimeOffset(2026, 12, 5, 12, 0, 0, TimeSpan.Zero));
        using var customFactory = _fixture.Factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Database:AutoMigrate", "false");
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(fakeTime);
            });
        });

        using var client = customFactory.CreateClient();
        var tenant = await TestApiHelpers.CreateTenantAsync(client);
        client.AuthorizeWithBearer(tenant.ApiKey.Secret);

        var t0 = fakeTime.GetUtcNow();
        using var firstResp = await client.GetAsync(new Uri("/v1/api-keys", UriKind.Relative));
        firstResp.StatusCode.ShouldBe(HttpStatusCode.OK);
        var firstPage = await firstResp.Content.ReadFromJsonAsync<PagedResponse<ApiKeyItemResponse>>();
        firstPage!.Items[0].LastUsedAt.ShouldBe(t0);

        fakeTime.Advance(TimeSpan.FromSeconds(30));
        using var secondResp = await client.GetAsync(new Uri("/v1/api-keys", UriKind.Relative));
        var secondPage = await secondResp.Content.ReadFromJsonAsync<PagedResponse<ApiKeyItemResponse>>();
        secondPage!.Items[0].LastUsedAt.ShouldBe(t0);

        fakeTime.Advance(TimeSpan.FromSeconds(31));
        var t2 = fakeTime.GetUtcNow();
        using var thirdResp = await client.GetAsync(new Uri("/v1/api-keys", UriKind.Relative));
        var thirdPage = await thirdResp.Content.ReadFromJsonAsync<PagedResponse<ApiKeyItemResponse>>();
        thirdPage!.Items[0].LastUsedAt.ShouldBe(t2);
    }

    [Fact]
    public async Task ListApiKeys_WithCursorPagination_IteratesFromNewestToOldest()
    {
        using var client = _fixture.Factory.CreateClient();
        var tenant = await TestApiHelpers.CreateTenantAsync(client);
        client.AuthorizeWithBearer(tenant.ApiKey.Secret);

        await client.PostAsJsonAsync("/v1/api-keys", new CreateApiKeyRequest("k2"));
        await client.PostAsJsonAsync("/v1/api-keys", new CreateApiKeyRequest("k3"));

        using var page1Resp = await client.GetAsync(new Uri("/v1/api-keys?limit=2", UriKind.Relative));
        var page1 = await page1Resp.Content.ReadFromJsonAsync<PagedResponse<ApiKeyItemResponse>>();
        page1.ShouldNotBeNull();
        page1.Items.Count.ShouldBe(2);
        page1.NextCursor.ShouldNotBeNullOrWhiteSpace();

        using var page2Resp = await client.GetAsync(
            new Uri($"/v1/api-keys?limit=2&cursor={Uri.EscapeDataString(page1.NextCursor)}", UriKind.Relative));
        var page2 = await page2Resp.Content.ReadFromJsonAsync<PagedResponse<ApiKeyItemResponse>>();
        page2.ShouldNotBeNull();
        page2.Items.Count.ShouldBe(1);
        page2.Items[0].Id.ShouldBe(tenant.ApiKey.Id);
        page2.NextCursor.ShouldBeNull();
    }

    [Fact]
    public async Task RevokeApiKey_ConcurrentRevokeOfLastTwoKeysWithDifferentKeys_PreservesOneActiveKey()
    {
        using var client1 = _fixture.Factory.CreateClient();
        for (var round = 0; round < 10; round++)
        {
            var tenant = await TestApiHelpers.CreateTenantAsync(client1, $"Concurrent-{round}");
            client1.AuthorizeWithBearer(tenant.ApiKey.Secret);

            using var createResp = await client1.PostAsJsonAsync("/v1/api-keys", new CreateApiKeyRequest("secondary"));
            var secondary = await createResp.Content.ReadFromJsonAsync<CreateApiKeyResponse>();
            secondary.ShouldNotBeNull();

            using var client2 = _fixture.Factory.CreateClient();
            client2.AuthorizeWithBearer(secondary.Secret);

            var revokeTask1 = client1.DeleteAsync(new Uri($"/v1/api-keys/{tenant.ApiKey.Id}", UriKind.Relative));
            var revokeTask2 = client2.DeleteAsync(new Uri($"/v1/api-keys/{secondary.Id}", UriKind.Relative));

            var responses = await Task.WhenAll(revokeTask1, revokeTask2);
            using var resp1 = responses[0];
            using var resp2 = responses[1];

            var statuses = new[] { resp1.StatusCode, resp2.StatusCode };
            statuses.ShouldContain(HttpStatusCode.NoContent);
            statuses.ShouldContain(HttpStatusCode.Conflict);

            var conflictResp = resp1.StatusCode == HttpStatusCode.Conflict ? resp1 : resp2;
            conflictResp.Content.Headers.ContentType?.MediaType.ShouldBe("application/problem+json");

            await using var connection = new NpgsqlConnection(_fixture.ConnectionString);
            await connection.OpenAsync();
            await using var cmd = new NpgsqlCommand(
                "SELECT COUNT(*) FROM api_keys WHERE tenant_id = @tenantId AND revoked_at IS NULL;",
                connection);
            cmd.Parameters.AddWithValue("tenantId", tenant.Id);
            var activeCount = Convert.ToInt64(await cmd.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);

            activeCount.ShouldBe(1L);
        }
    }

    [Fact]
    public async Task RevokeApiKey_ConcurrentRevokeOfLastTwoKeysWithSameKey_PreservesOneActiveKey()
    {
        using var client1 = _fixture.Factory.CreateClient();
        var tenant = await TestApiHelpers.CreateTenantAsync(client1);
        client1.AuthorizeWithBearer(tenant.ApiKey.Secret);

        using var createResp = await client1.PostAsJsonAsync("/v1/api-keys", new CreateApiKeyRequest("secondary"));
        var secondary = await createResp.Content.ReadFromJsonAsync<CreateApiKeyResponse>();
        secondary.ShouldNotBeNull();

        using var client2 = _fixture.Factory.CreateClient();
        client2.AuthorizeWithBearer(tenant.ApiKey.Secret);

        var revokeTask1 = client1.DeleteAsync(new Uri($"/v1/api-keys/{tenant.ApiKey.Id}", UriKind.Relative));
        var revokeTask2 = client2.DeleteAsync(new Uri($"/v1/api-keys/{secondary.Id}", UriKind.Relative));

        var responses = await Task.WhenAll(revokeTask1, revokeTask2);
        using var resp1 = responses[0];
        using var resp2 = responses[1];

        var statuses = new[] { resp1.StatusCode, resp2.StatusCode };
        var logsDump = string.Join(Environment.NewLine, _fixture.Factory.LogSink.Entries);
        if (!statuses.Contains(HttpStatusCode.Conflict))
        {
            Assert.Fail($"Expected 204+409, got [{resp1.StatusCode}, {resp2.StatusCode}]. Logs:\n{logsDump}");
        }
        statuses.ShouldContain(HttpStatusCode.NoContent, logsDump);
        statuses.ShouldContain(HttpStatusCode.Conflict, logsDump);

        await using var connection = new NpgsqlConnection(_fixture.ConnectionString);
        await connection.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            "SELECT COUNT(*) FROM api_keys WHERE tenant_id = @tenantId AND revoked_at IS NULL;",
            connection);
        cmd.Parameters.AddWithValue("tenantId", tenant.Id);
        var activeCount = Convert.ToInt64(await cmd.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);

        activeCount.ShouldBe(1L);
    }

    [Theory]
    [InlineData("/v1/api-keys?limit=0")]
    [InlineData("/v1/api-keys?limit=201")]
    [InlineData("/v1/api-keys?cursor=not-valid!")]
    public async Task ListApiKeys_InvalidLimitOrCursor_ReturnsBadRequestProblemDetails(string url)
    {
        using var client = _fixture.Factory.CreateClient();
        var tenant = await TestApiHelpers.CreateTenantAsync(client);
        client.AuthorizeWithBearer(tenant.ApiKey.Secret);

        using var response = await client.GetAsync(new Uri(url, UriKind.Relative));

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        response.Content.Headers.ContentType?.MediaType.ShouldBe("application/problem+json");
    }
}

