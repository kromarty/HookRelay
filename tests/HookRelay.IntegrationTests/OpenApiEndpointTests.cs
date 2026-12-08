using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Shouldly;

namespace HookRelay.IntegrationTests;

public sealed class OpenApiEndpointTests : IClassFixture<ApiFactory>
{
    private readonly ApiFactory _factory;

    public OpenApiEndpointTests(ApiFactory factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task GetOpenApiDocument_InDevelopment_ReturnsOk()
    {
        using var factory = _factory.WithWebHostBuilder(builder => builder.UseEnvironment("Development"));
        using var client = factory.CreateClient();

        var response = await client.GetAsync(new Uri("/openapi/v1.json", UriKind.Relative));

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task GetOpenApiDocument_InProduction_ReturnsOk()
    {
        using var factory = _factory.WithWebHostBuilder(builder => builder.UseEnvironment("Production"));
        using var client = factory.CreateClient();

        var response = await client.GetAsync(new Uri("/openapi/v1.json", UriKind.Relative));

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task GetOpenApiDocument_IncludesStageFourRoutesAndContracts()
    {
        using var client = _factory.CreateClient();
        using var response = await client.GetAsync(new Uri("/openapi/v1.json", UriKind.Relative));
        response.StatusCode.ShouldBe(HttpStatusCode.OK);

        await using var stream = await response.Content.ReadAsStreamAsync();
        using var doc = await JsonDocument.ParseAsync(stream);
        var paths = doc.RootElement.GetProperty("paths");

        paths.TryGetProperty("/v1/deliveries/{id}/replay", out var replayPath).ShouldBeTrue();
        var replayResponses = replayPath.GetProperty("post").GetProperty("responses");
        replayResponses.TryGetProperty("202", out _).ShouldBeTrue();
        replayResponses.TryGetProperty("401", out _).ShouldBeTrue();
        replayResponses.TryGetProperty("403", out _).ShouldBeTrue();
        replayResponses.TryGetProperty("404", out _).ShouldBeTrue();
        replayResponses.TryGetProperty("409", out _).ShouldBeTrue();

        paths.TryGetProperty("/v1/endpoints/{id}/rotate-secret", out var rotatePath).ShouldBeTrue();
        var rotateResponses = rotatePath.GetProperty("post").GetProperty("responses");
        rotateResponses.TryGetProperty("200", out _).ShouldBeTrue();
        rotateResponses.TryGetProperty("401", out _).ShouldBeTrue();
        rotateResponses.TryGetProperty("404", out _).ShouldBeTrue();

        paths.TryGetProperty("/v1/endpoints/{id}/test", out var testPath).ShouldBeTrue();
        var testResponses = testPath.GetProperty("post").GetProperty("responses");
        testResponses.TryGetProperty("202", out _).ShouldBeTrue();
        testResponses.TryGetProperty("401", out _).ShouldBeTrue();
        testResponses.TryGetProperty("403", out _).ShouldBeTrue();
        testResponses.TryGetProperty("404", out _).ShouldBeTrue();

        paths.TryGetProperty("/v1/endpoints/{id}/replay-failed", out var replayFailedPath).ShouldBeTrue();
        var replayFailedPost = replayFailedPath.GetProperty("post");
        replayFailedPost.TryGetProperty("requestBody", out var requestBody).ShouldBeTrue();
        if (requestBody.TryGetProperty("required", out var requiredProp))
        {
            requiredProp.GetBoolean().ShouldBeFalse();
        }

        var replayFailedResponses = replayFailedPost.GetProperty("responses");
        replayFailedResponses.TryGetProperty("202", out _).ShouldBeTrue();
        replayFailedResponses.TryGetProperty("400", out _).ShouldBeTrue();
        replayFailedResponses.TryGetProperty("401", out _).ShouldBeTrue();
        replayFailedResponses.TryGetProperty("403", out _).ShouldBeTrue();
        replayFailedResponses.TryGetProperty("404", out _).ShouldBeTrue();
        replayFailedResponses.TryGetProperty("413", out _).ShouldBeTrue();
        replayFailedResponses.TryGetProperty("415", out _).ShouldBeTrue();
        replayFailedResponses.TryGetProperty("422", out _).ShouldBeTrue();
    }

    [Fact]
    public async Task GetScalar_InDevelopment_ReturnsOk()
    {
        using var factory = _factory.WithWebHostBuilder(builder => builder.UseEnvironment("Development"));
        using var client = factory.CreateClient();

        var response = await client.GetAsync(new Uri("/scalar", UriKind.Relative));

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task GetScalar_InProduction_ReturnsNotFound()
    {
        using var factory = _factory.WithWebHostBuilder(builder => builder.UseEnvironment("Production"));
        using var client = factory.CreateClient();

        var response = await client.GetAsync(new Uri("/scalar", UriKind.Relative));

        response.StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }
}
