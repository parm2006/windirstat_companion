using System.Net;
using System.Text;
using DiskAssistant.Models;
using DiskAssistant.Services;

namespace DiskAssistant.Tests;

public sealed class OllamaProviderErrorTests
{
    [Fact]
    public async Task ExplainAsync_InvalidModelJson_ThrowsResponseException()
    {
        using var client = new HttpClient(new StubHandler(
            """{"message":{"content":"not json"}}"""))
        {
            BaseAddress = new Uri("http://localhost:11434/")
        };
        var provider = new OllamaProvider(client, "test-model");

        LlmResponseException exception = await Assert.ThrowsAsync<LlmResponseException>(
            () => provider.ExplainAsync(CreateMetadata()));

        Assert.Contains("invalid JSON", exception.Message);
    }

    [Fact]
    public async Task ExplainAsync_ConnectionFailure_ThrowsConnectionException()
    {
        using var client = new HttpClient(new ThrowingHandler())
        {
            BaseAddress = new Uri("http://localhost:11434/")
        };
        var provider = new OllamaProvider(client, "test-model");

        await Assert.ThrowsAsync<LlmConnectionException>(
            () => provider.ExplainAsync(CreateMetadata()));
    }

    [Fact]
    public async Task ExplainAsync_RequestUsesExplicitJsonSchema()
    {
        var handler = new StubHandler("""{"message":{"content":"not json"}}""");
        using var client = new HttpClient(handler)
        {
            BaseAddress = new Uri("http://localhost:11434/")
        };
        var provider = new OllamaProvider(client, "test-model");

        await Assert.ThrowsAsync<LlmResponseException>(
            () => provider.ExplainAsync(CreateMetadata()));

        Assert.Contains("\"format\":{", handler.RequestBody);
        Assert.Contains("\"currentlyRequiredBy\"", handler.RequestBody);
        Assert.Contains("\"deletionGuidance\"", handler.RequestBody);
    }

    private static FileSystemItemMetadata CreateMetadata() => new(
        @"D:\Downloads\image.png",
        "image.png",
        ".png",
        false,
        100,
        FileAttributes.Archive,
        DateTime.UnixEpoch,
        DateTime.UnixEpoch,
        CloudFileState.Local,
        FileContentKind.Image,
        true);

    private sealed class StubHandler(string responseBody) : HttpMessageHandler
    {
        public string RequestBody { get; private set; } = string.Empty;

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            RequestBody = await request.Content!.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(responseBody, Encoding.UTF8, "application/json")
            };
        }
    }

    private sealed class ThrowingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            throw new HttpRequestException("connection refused");
    }
}
