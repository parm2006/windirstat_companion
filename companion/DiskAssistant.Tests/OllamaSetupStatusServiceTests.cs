using System.Net;
using System.Text;
using DiskAssistant.Models;
using DiskAssistant.Services;

namespace DiskAssistant.Tests;

public sealed class OllamaSetupStatusServiceTests
{
    [Theory]
    [InlineData("qwen3:1.7b", "qwen3:1.7b")]
    [InlineData("qwen3:1.7b", "QWEN3:1.7B")]
    [InlineData("qwen3", "qwen3:latest")]
    [InlineData("qwen3:latest", "qwen3")]
    [InlineData("qwen3:1.7b", "library/qwen3:1.7b")]
    [InlineData("qwen3:1.7b", "registry.ollama.ai/library/qwen3:1.7b")]
    public void IsModelMatch_matching_models_return_true(string target, string candidate)
    {
        Assert.True(OllamaSetupStatusService.IsModelMatch(target, candidate));
    }

    [Theory]
    [InlineData("qwen3:0.6b", "qwen3:1.7b")]
    [InlineData("qwen3", "llama3:latest")]
    [InlineData("qwen3", "qwen3:0.6b")]
    [InlineData("", "qwen3:1.7b")]
    [InlineData("qwen3:1.7b", "")]
    [InlineData("   ", "qwen3:1.7b")]
    public void IsModelMatch_non_matching_models_return_false(string target, string candidate)
    {
        Assert.False(OllamaSetupStatusService.IsModelMatch(target, candidate));
    }

    [Fact]
    public void IsModelInstalled_returns_true_when_present_in_list()
    {
        string[] installed = ["llama3:latest", "qwen3:1.7b", "mistral:7b"];
        Assert.True(OllamaSetupStatusService.IsModelInstalled("qwen3:1.7b", installed));
        Assert.True(OllamaSetupStatusService.IsModelInstalled("QWEN3:1.7B", installed));
        Assert.True(OllamaSetupStatusService.IsModelInstalled("llama3", installed));
    }

    [Fact]
    public void IsModelInstalled_returns_false_when_absent()
    {
        string[] installed = ["llama3:latest", "qwen3:0.6b"];
        Assert.False(OllamaSetupStatusService.IsModelInstalled("qwen3:1.7b", installed));
        Assert.False(OllamaSetupStatusService.IsModelInstalled("phi3:mini", installed));
    }

    [Fact]
    public void NormalizeEndpoint_handles_null_empty_and_slashes()
    {
        Assert.Equal(AppSettings.DefaultEndpoint, OllamaSetupStatusService.NormalizeEndpoint(null));
        Assert.Equal(AppSettings.DefaultEndpoint, OllamaSetupStatusService.NormalizeEndpoint("   "));
        Assert.Equal("http://localhost:11434/", OllamaSetupStatusService.NormalizeEndpoint("http://localhost:11434"));
        Assert.Equal("http://localhost:11434/", OllamaSetupStatusService.NormalizeEndpoint("http://localhost:11434/"));
        Assert.Equal("http://remote-server:11434/", OllamaSetupStatusService.NormalizeEndpoint(" http://remote-server:11434 "));
    }

    [Fact]
    public async Task CheckReadinessAsync_when_server_offline_returns_not_reachable()
    {
        using var client = new HttpClient(new OfflineHandler())
        {
            BaseAddress = new Uri("http://localhost:11434/")
        };

        var service = new OllamaSetupStatusService(client);
        OllamaReadinessStatus status = await service.CheckReadinessAsync("qwen3:1.7b");

        Assert.False(status.IsServerReachable);
        Assert.False(status.IsModelInstalled);
        Assert.NotNull(status.ErrorMessage);
    }

    [Fact]
    public async Task CheckReadinessAsync_when_server_online_and_model_installed_returns_ready()
    {
        const string tagsResponseJson = """
        {
            "models": [
                { "name": "llama3:latest", "size": 4700000000 },
                { "name": "qwen3:1.7b", "size": 1400000000 }
            ]
        }
        """;

        using var client = new HttpClient(new StubTagsHandler(tagsResponseJson))
        {
            BaseAddress = new Uri("http://localhost:11434/")
        };

        var service = new OllamaSetupStatusService(client);
        OllamaReadinessStatus status = await service.CheckReadinessAsync("qwen3:1.7b");

        Assert.True(status.IsServerReachable);
        Assert.True(status.IsModelInstalled);
        Assert.Equal("qwen3:1.7b", status.TestedModel);
        Assert.Null(status.ErrorMessage);
        Assert.Equal(2, status.InstalledModels.Count);
    }

    [Fact]
    public async Task CheckReadinessAsync_when_server_online_but_model_missing_returns_not_installed()
    {
        const string tagsResponseJson = """
        {
            "models": [
                { "name": "qwen3:0.6b", "size": 523000000 }
            ]
        }
        """;

        using var client = new HttpClient(new StubTagsHandler(tagsResponseJson))
        {
            BaseAddress = new Uri("http://localhost:11434/")
        };

        var service = new OllamaSetupStatusService(client);
        OllamaReadinessStatus status = await service.CheckReadinessAsync("qwen3:1.7b");

        Assert.True(status.IsServerReachable);
        Assert.False(status.IsModelInstalled);
        Assert.NotNull(status.ErrorMessage);
        Assert.Contains("qwen3:1.7b", status.ErrorMessage);
    }

    [Fact]
    public async Task GetInstalledModelsAsync_parses_model_names_correctly()
    {
        const string tagsResponseJson = """
        {
            "models": [
                { "name": "qwen3:1.7b" },
                { "name": "qwen3:4b-instruct" },
                { "model": "fallback-name:latest" }
            ]
        }
        """;

        using var client = new HttpClient(new StubTagsHandler(tagsResponseJson))
        {
            BaseAddress = new Uri("http://localhost:11434/")
        };

        var service = new OllamaSetupStatusService(client);
        IReadOnlyList<string> models = await service.GetInstalledModelsAsync();

        Assert.Equal(3, models.Count);
        Assert.Contains("qwen3:1.7b", models);
        Assert.Contains("qwen3:4b-instruct", models);
        Assert.Contains("fallback-name:latest", models);
    }

    private sealed class OfflineHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            throw new HttpRequestException("Connection refused (localhost:11434)");
        }
    }

    private sealed class StubTagsHandler(string jsonBody) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            if (request.RequestUri?.AbsolutePath.EndsWith("api/version") == true)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"version\":\"0.5.12\"}", Encoding.UTF8, "application/json")
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(jsonBody, Encoding.UTF8, "application/json")
            });
        }
    }
}
