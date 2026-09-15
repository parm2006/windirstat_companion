using System.IO;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using DiskAssistant.Models;

namespace DiskAssistant.Services;

public sealed record OllamaReadinessStatus(
    bool IsServerReachable,
    bool IsModelInstalled,
    string TestedModel,
    string Endpoint,
    IReadOnlyList<string> InstalledModels,
    string? ServerVersion = null,
    string? ErrorMessage = null);

public sealed class OllamaSetupStatusService : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly HttpClient httpClient;
    private readonly bool disposeHttpClient;
    private readonly string defaultEndpoint;

    public OllamaSetupStatusService(
        HttpClient httpClient,
        string defaultEndpoint = AppSettings.DefaultEndpoint)
    {
        this.httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        this.disposeHttpClient = false;
        this.defaultEndpoint = NormalizeEndpoint(defaultEndpoint);
    }

    public OllamaSetupStatusService(string defaultEndpoint = AppSettings.DefaultEndpoint)
    {
        this.httpClient = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(5)
        };
        this.disposeHttpClient = true;
        this.defaultEndpoint = NormalizeEndpoint(defaultEndpoint);
    }

    public async Task<OllamaReadinessStatus> CheckReadinessAsync(
        string modelName,
        string? endpoint = null,
        CancellationToken cancellationToken = default)
    {
        string targetEndpoint = NormalizeEndpoint(endpoint ?? defaultEndpoint);

        try
        {
            IReadOnlyList<string> installedModels = await GetInstalledModelsAsync(
                targetEndpoint,
                cancellationToken);

            bool isInstalled = IsModelInstalled(modelName, installedModels);
            string? version = await TryGetOllamaServerVersionAsync(targetEndpoint, cancellationToken);

            return new OllamaReadinessStatus(
                IsServerReachable: true,
                IsModelInstalled: isInstalled,
                TestedModel: modelName,
                Endpoint: targetEndpoint,
                InstalledModels: installedModels,
                ServerVersion: version,
                ErrorMessage: isInstalled ? null : $"Model '{modelName}' is not installed in Ollama.");
        }
        catch (HttpRequestException exception)
        {
            return new OllamaReadinessStatus(
                IsServerReachable: false,
                IsModelInstalled: false,
                TestedModel: modelName,
                Endpoint: targetEndpoint,
                InstalledModels: [],
                ErrorMessage: $"Cannot connect to Ollama at {targetEndpoint}: {exception.Message}");
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new OllamaReadinessStatus(
                IsServerReachable: false,
                IsModelInstalled: false,
                TestedModel: modelName,
                Endpoint: targetEndpoint,
                InstalledModels: [],
                ErrorMessage: $"Connection to Ollama at {targetEndpoint} timed out.");
        }
        catch (Exception exception)
        {
            return new OllamaReadinessStatus(
                IsServerReachable: false,
                IsModelInstalled: false,
                TestedModel: modelName,
                Endpoint: targetEndpoint,
                InstalledModels: [],
                ErrorMessage: $"Error checking Ollama status: {exception.Message}");
        }
    }

    public async Task<IReadOnlyList<string>> GetInstalledModelsAsync(
        string? endpoint = null,
        CancellationToken cancellationToken = default)
    {
        string targetEndpoint = NormalizeEndpoint(endpoint ?? defaultEndpoint);
        Uri requestUri = new(new Uri(targetEndpoint), "api/tags");

        using var request = new HttpRequestMessage(HttpMethod.Get, requestUri);
        HttpResponseMessage response = await httpClient.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken);

        response.EnsureSuccessStatusCode();

        OllamaTagsResponse? tagsResponse = await response.Content
            .ReadFromJsonAsync<OllamaTagsResponse>(JsonOptions, cancellationToken);

        if (tagsResponse?.Models is null)
        {
            return [];
        }

        var installed = new List<string>();
        foreach (var item in tagsResponse.Models)
        {
            string? name = item.Name ?? item.Model;
            if (!string.IsNullOrWhiteSpace(name))
            {
                installed.Add(name.Trim());
            }
        }

        return installed;
    }

    public async Task<string?> TryGetOllamaServerVersionAsync(
        string? endpoint = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            string targetEndpoint = NormalizeEndpoint(endpoint ?? defaultEndpoint);
            Uri requestUri = new(new Uri(targetEndpoint), "api/version");

            using var request = new HttpRequestMessage(HttpMethod.Get, requestUri);
            HttpResponseMessage response = await httpClient.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            OllamaVersionResponse? versionResponse = await response.Content
                .ReadFromJsonAsync<OllamaVersionResponse>(JsonOptions, cancellationToken);

            return versionResponse?.Version;
        }
        catch
        {
            return null;
        }
    }

    public static bool IsModelInstalled(string targetModel, IEnumerable<string> installedModels)
    {
        if (string.IsNullOrWhiteSpace(targetModel) || installedModels is null)
        {
            return false;
        }

        return installedModels.Any(model => IsModelMatch(targetModel, model));
    }

    public static bool IsModelMatch(string targetModel, string candidateModel)
    {
        if (string.IsNullOrWhiteSpace(targetModel) || string.IsNullOrWhiteSpace(candidateModel))
        {
            return false;
        }

        string trimmedTarget = targetModel.Trim();
        string trimmedCandidate = candidateModel.Trim();

        if (string.Equals(trimmedTarget, trimmedCandidate, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        string cleanTarget = StripRegistryPrefix(trimmedTarget);
        string cleanCandidate = StripRegistryPrefix(trimmedCandidate);

        if (string.Equals(cleanTarget, cleanCandidate, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        string targetWithTag = cleanTarget.Contains(':') ? cleanTarget : $"{cleanTarget}:latest";
        string candidateWithTag = cleanCandidate.Contains(':') ? cleanCandidate : $"{cleanCandidate}:latest";

        return string.Equals(targetWithTag, candidateWithTag, StringComparison.OrdinalIgnoreCase);
    }

    private static string StripRegistryPrefix(string modelName)
    {
        int lastSlash = modelName.LastIndexOf('/');
        return lastSlash >= 0 ? modelName[(lastSlash + 1)..] : modelName;
    }

    public static string NormalizeEndpoint(string? endpoint)
    {
        if (string.IsNullOrWhiteSpace(endpoint))
        {
            return AppSettings.DefaultEndpoint;
        }

        string trimmed = endpoint.Trim();
        return trimmed.EndsWith('/') ? trimmed : trimmed + "/";
    }

    public static string? GetAdjacentSetupExePath()
    {
        string baseDirectory = AppContext.BaseDirectory;
        const string setupExeName = "DiskAssistant.Setup.exe";

        string adjacentPath = Path.Combine(baseDirectory, setupExeName);
        if (File.Exists(adjacentPath))
        {
            return adjacentPath;
        }

        string[] relativeFallbackPaths =
        [
            Path.Combine(baseDirectory, "..", "..", "..", "..", "DiskAssistant.Setup", "bin", "Debug", "net10.0-windows", setupExeName),
            Path.Combine(baseDirectory, "..", "..", "..", "..", "DiskAssistant.Setup", "bin", "Release", "net10.0-windows", setupExeName),
            Path.Combine(baseDirectory, "..", "DiskAssistant.Setup", setupExeName),
            Path.Combine(baseDirectory, "DiskAssistant.Setup", setupExeName)
        ];

        foreach (string relative in relativeFallbackPaths)
        {
            string fullPath = Path.GetFullPath(relative);
            if (File.Exists(fullPath))
            {
                return fullPath;
            }
        }

        return null;
    }

    public void Dispose()
    {
        if (disposeHttpClient)
        {
            httpClient.Dispose();
        }
    }

    private sealed record OllamaTagsResponse(
        IReadOnlyList<OllamaTagItem>? Models);

    private sealed record OllamaTagItem(
        string? Name,
        string? Model,
        long? Size);

    private sealed record OllamaVersionResponse(
        string? Version);
}
