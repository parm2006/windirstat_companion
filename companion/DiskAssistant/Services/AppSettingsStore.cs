using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using DiskAssistant.Models;

namespace DiskAssistant.Services;

public sealed class AppSettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = CreateJsonOptions();

    private readonly string settingsFilePath;

    public AppSettingsStore(string? settingsFilePath = null)
    {
        this.settingsFilePath = !string.IsNullOrWhiteSpace(settingsFilePath)
            ? settingsFilePath
            : GetDefaultSettingsPath();
    }

    public string SettingsFilePath => settingsFilePath;

    public static string GetDefaultSettingsPath() =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "WinDirStatCompanion",
            "settings.json");

    public AppSettings Load()
    {
        try
        {
            if (!File.Exists(settingsFilePath))
            {
                return new AppSettings();
            }

            string json = File.ReadAllText(settingsFilePath);
            if (string.IsNullOrWhiteSpace(json))
            {
                return new AppSettings();
            }

            AppSettings? settings = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions);
            if (settings is null)
            {
                return new AppSettings();
            }

            return Sanitize(settings);
        }
        catch
        {
            // Tolerate malformed, corrupted, or inaccessible files
            return new AppSettings();
        }
    }

    public void Save(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        AppSettings sanitized = Sanitize(settings);
        string? directory = Path.GetDirectoryName(settingsFilePath);
        if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
        {
            Directory.CreateDirectory(directory);
        }

        string tempFilePath = Path.Combine(
            directory ?? ".",
            $"{Path.GetFileName(settingsFilePath)}.{Guid.NewGuid():N}.tmp");

        try
        {
            string json = JsonSerializer.Serialize(sanitized, JsonOptions);
            File.WriteAllText(tempFilePath, json, Encoding.UTF8);

            if (File.Exists(settingsFilePath))
            {
                try
                {
                    File.Replace(tempFilePath, settingsFilePath, null);
                }
                catch
                {
                    File.Move(tempFilePath, settingsFilePath, overwrite: true);
                }
            }
            else
            {
                File.Move(tempFilePath, settingsFilePath, overwrite: true);
            }
        }
        catch
        {
            try
            {
                if (File.Exists(tempFilePath))
                {
                    File.Delete(tempFilePath);
                }
            }
            catch
            {
                // Suppress cleanup error
            }

            throw;
        }
    }

    private static AppSettings Sanitize(AppSettings settings)
    {
        LlmProviderType providerType = Enum.IsDefined(settings.ProviderType)
            ? settings.ProviderType
            : LlmProviderType.Ollama;

        string endpoint = string.IsNullOrWhiteSpace(settings.Endpoint)
            ? AppSettings.DefaultEndpoint
            : settings.Endpoint.Trim();

        string model = string.IsNullOrWhiteSpace(settings.Model)
            ? AppSettings.DefaultModel
            : settings.Model.Trim();

        string? encryptedApiKey = string.IsNullOrWhiteSpace(settings.EncryptedApiKey)
            ? null
            : settings.EncryptedApiKey.Trim();

        return new AppSettings
        {
            ProviderType = providerType,
            Endpoint = endpoint,
            Model = model,
            EncryptedApiKey = encryptedApiKey,
            CloudConsentGiven = settings.CloudConsentGiven,
            RedactCloudMetadata = settings.RedactCloudMetadata,
            AutoRunAgentActions = settings.AutoRunAgentActions
        };
    }

    private static JsonSerializerOptions CreateJsonOptions()
    {
        var options = new JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNameCaseInsensitive = true
        };
        options.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
        return options;
    }
}
