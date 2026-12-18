using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using DiskAssistant.Models;

namespace DiskAssistant.Services;

internal static class CloudHttpHelper
{
    private static readonly JsonSerializerOptions PrettyJsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    public static Uri NormalizeBaseUri(string endpoint)
    {
        string trimmed = (endpoint ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            throw new ArgumentException("Endpoint URL cannot be empty.", nameof(endpoint));
        }

        if (!trimmed.EndsWith("/", StringComparison.Ordinal))
        {
            trimmed += "/";
        }

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out Uri? uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            throw new ArgumentException(
                $"Invalid endpoint URL '{endpoint}'. Use an http:// or https:// URL.",
                nameof(endpoint));
        }

        return uri;
    }

    public static Uri ResolveRelativeUri(HttpClient client, string relativePath)
    {
        if (client.BaseAddress is null)
        {
            throw new InvalidOperationException("HttpClient.BaseAddress must be configured.");
        }

        string baseStr = client.BaseAddress.AbsoluteUri;
        if (!baseStr.EndsWith("/", StringComparison.Ordinal))
        {
            baseStr += "/";
        }

        return new Uri(new Uri(baseStr, UriKind.Absolute), relativePath.TrimStart('/'));
    }

    public static string SerializeMetadataSnapshot(FileSystemItemMetadata metadata) =>
        JsonSerializer.Serialize(metadata, PrettyJsonOptions);

    public static async Task<HttpResponseMessage> SendWithMappedErrorsAsync(
        HttpClient httpClient,
        Func<HttpRequestMessage> requestFactory,
        string providerName,
        CancellationToken cancellationToken)
    {
        const int maxAttempts = 2;
        HttpResponseMessage? response = null;

        for (int attempt = 1; attempt <= maxAttempts; attempt++)
        {
            using HttpRequestMessage request = requestFactory();
            try
            {
                response = await httpClient.SendAsync(request, cancellationToken);
            }
            catch (TaskCanceledException exception)
                when (!cancellationToken.IsCancellationRequested)
            {
                throw new LlmTimeoutException(
                    $"{providerName} timed out waiting for a response. If this persists, try another model (e.g., gemini-3-flash-preview or gemini-3.1-flash-lite) in Settings.",
                    exception);
            }
            catch (HttpRequestException exception)
            {
                throw new LlmConnectionException(
                    $"Could not connect to {providerName}. Check your internet connection and endpoint URL.",
                    exception);
            }

            if (response.StatusCode == HttpStatusCode.ServiceUnavailable && attempt < maxAttempts)
            {
                response.Dispose();
                response = null;
                await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
                continue;
            }

            break;
        }

        if (response is null)
        {
            throw new LlmConnectionException(
                $"Could not connect to {providerName}.",
                new HttpRequestException($"No HTTP response received from {providerName}."));
        }

        if (!response.IsSuccessStatusCode)
        {
            string body = await response.Content.ReadAsStringAsync(cancellationToken);
            throw CreateHttpStatusException(providerName, response.StatusCode, body);
        }

        return response;
    }

    public static LlmResponseException CreateHttpStatusException(
        string providerName,
        HttpStatusCode statusCode,
        string errorBody)
    {
        string snippet = TruncateErrorBody(errorBody);
        string detailsSuffix = string.IsNullOrEmpty(snippet) ? string.Empty : $" ({snippet})";
        return statusCode switch
        {
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden =>
                new LlmResponseException(
                    $"{providerName} rejected the API key (HTTP {(int)statusCode}). Check your API key in Settings.{detailsSuffix}"),
            HttpStatusCode.TooManyRequests =>
                new LlmResponseException(
                    $"{providerName} rate limit exceeded (HTTP 429). Wait a moment and try again.{detailsSuffix}"),
            HttpStatusCode.NotFound =>
                new LlmResponseException(
                    $"{providerName} endpoint or model was not found (HTTP 404). Check the Endpoint URL and Model name.{detailsSuffix}"),
            HttpStatusCode.ServiceUnavailable =>
                new LlmResponseException(
                    $"{providerName} is temporarily overloaded (HTTP 503). Try again or switch to another model (e.g., gemini-3-flash-preview or gemini-3.1-flash-lite) in Settings.{detailsSuffix}"),
            _ =>
                new LlmResponseException(
                    string.IsNullOrEmpty(snippet)
                        ? $"{providerName} returned HTTP {(int)statusCode}."
                        : $"{providerName} returned HTTP {(int)statusCode}: {snippet}")
        };
    }

    private static string TruncateErrorBody(string errorBody)
    {
        if (string.IsNullOrWhiteSpace(errorBody))
        {
            return string.Empty;
        }

        string singleLine = errorBody.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return singleLine.Length <= 240
            ? singleLine
            : singleLine[..240] + "...";
    }
}
