using System.IO;
using System.Text;
using DiskAssistant.Models;
using DiskAssistant.Services;

namespace DiskAssistant.Tests;

public sealed class AppSettingsStoreTests
{
    [Fact]
    public void Load_non_existent_file_returns_defaults()
    {
        string tempDir = CreateTestDirectory();
        try
        {
            string settingsPath = Path.Combine(tempDir, "settings.json");
            var store = new AppSettingsStore(settingsPath);

            AppSettings settings = store.Load();

            Assert.Equal(LlmProviderType.Ollama, settings.ProviderType);
            Assert.Equal(AppSettings.DefaultEndpoint, settings.Endpoint);
            Assert.Equal(AppSettings.DefaultModel, settings.Model);
            Assert.Null(settings.EncryptedApiKey);
            Assert.False(settings.CloudConsentGiven);
            Assert.True(settings.RedactCloudMetadata);
            Assert.False(settings.IsCloudProvider);
        }
        finally
        {
            DeleteTestDirectory(tempDir);
        }
    }

    [Fact]
    public void Save_and_Load_roundtrips_cleanly()
    {
        string tempDir = CreateTestDirectory();
        try
        {
            string settingsPath = Path.Combine(tempDir, "settings.json");
            var store = new AppSettingsStore(settingsPath);

            var original = new AppSettings
            {
                ProviderType = LlmProviderType.OpenAiCompatible,
                Endpoint = "https://api.openai.com/v1/",
                Model = "gpt-4.1-mini",
                EncryptedApiKey = "encrypted-blob-123",
                CloudConsentGiven = true,
                RedactCloudMetadata = true
            };

            store.Save(original);
            AppSettings loaded = store.Load();

            Assert.Equal(LlmProviderType.OpenAiCompatible, loaded.ProviderType);
            Assert.Equal("https://api.openai.com/v1/", loaded.Endpoint);
            Assert.Equal("gpt-4.1-mini", loaded.Model);
            Assert.Equal("encrypted-blob-123", loaded.EncryptedApiKey);
            Assert.True(loaded.CloudConsentGiven);
            Assert.True(loaded.RedactCloudMetadata);
            Assert.True(loaded.IsCloudProvider);
        }
        finally
        {
            DeleteTestDirectory(tempDir);
        }
    }

    [Fact]
    public void Save_creates_directory_and_writes_atomically()
    {
        string tempDir = CreateTestDirectory();
        try
        {
            string settingsPath = Path.Combine(tempDir, "nested", "subfolder", "settings.json");
            var store = new AppSettingsStore(settingsPath);

            var settings = new AppSettings
            {
                Endpoint = "http://localhost:11434/",
                Model = "qwen3:4b-instruct"
            };

            store.Save(settings);

            Assert.True(File.Exists(settingsPath));
            AppSettings loaded = store.Load();
            Assert.Equal("qwen3:4b-instruct", loaded.Model);
        }
        finally
        {
            DeleteTestDirectory(tempDir);
        }
    }

    [Fact]
    public void Load_empty_file_tolerates_and_returns_defaults()
    {
        string tempDir = CreateTestDirectory();
        try
        {
            string settingsPath = Path.Combine(tempDir, "settings.json");
            File.WriteAllText(settingsPath, string.Empty);
            var store = new AppSettingsStore(settingsPath);

            AppSettings settings = store.Load();

            Assert.Equal(AppSettings.DefaultEndpoint, settings.Endpoint);
            Assert.Equal(AppSettings.DefaultModel, settings.Model);
        }
        finally
        {
            DeleteTestDirectory(tempDir);
        }
    }

    [Fact]
    public void Load_whitespace_file_tolerates_and_returns_defaults()
    {
        string tempDir = CreateTestDirectory();
        try
        {
            string settingsPath = Path.Combine(tempDir, "settings.json");
            File.WriteAllText(settingsPath, "   \r\n\t  ");
            var store = new AppSettingsStore(settingsPath);

            AppSettings settings = store.Load();

            Assert.Equal(AppSettings.DefaultEndpoint, settings.Endpoint);
            Assert.Equal(AppSettings.DefaultModel, settings.Model);
        }
        finally
        {
            DeleteTestDirectory(tempDir);
        }
    }

    [Fact]
    public void Load_malformed_json_tolerates_and_returns_defaults()
    {
        string tempDir = CreateTestDirectory();
        try
        {
            string settingsPath = Path.Combine(tempDir, "settings.json");
            File.WriteAllText(settingsPath, "{ \"endpoint\": \"http://bad.json\", \"model\":");
            var store = new AppSettingsStore(settingsPath);

            AppSettings settings = store.Load();

            Assert.Equal(AppSettings.DefaultEndpoint, settings.Endpoint);
            Assert.Equal(AppSettings.DefaultModel, settings.Model);
        }
        finally
        {
            DeleteTestDirectory(tempDir);
        }
    }

    [Fact]
    public void Load_partially_valid_legacy_json_fills_defaults()
    {
        string tempDir = CreateTestDirectory();
        try
        {
            string settingsPath = Path.Combine(tempDir, "settings.json");
            File.WriteAllText(settingsPath, "{\"endpoint\":\"http://custom-host:11434/\"}");
            var store = new AppSettingsStore(settingsPath);

            AppSettings settings = store.Load();

            Assert.Equal(LlmProviderType.Ollama, settings.ProviderType);
            Assert.Equal("http://custom-host:11434/", settings.Endpoint);
            Assert.Equal(AppSettings.DefaultModel, settings.Model);
            Assert.True(settings.RedactCloudMetadata);
            Assert.False(settings.CloudConsentGiven);
        }
        finally
        {
            DeleteTestDirectory(tempDir);
        }
    }

    [Fact]
    public void Load_tolerates_case_differences_in_json()
    {
        string tempDir = CreateTestDirectory();
        try
        {
            string settingsPath = Path.Combine(tempDir, "settings.json");
            File.WriteAllText(settingsPath, "{\"Endpoint\":\"http://remote:11434/\",\"Model\":\"qwen3:4b-instruct\"}");
            var store = new AppSettingsStore(settingsPath);

            AppSettings settings = store.Load();

            Assert.Equal("http://remote:11434/", settings.Endpoint);
            Assert.Equal("qwen3:4b-instruct", settings.Model);
        }
        finally
        {
            DeleteTestDirectory(tempDir);
        }
    }

    [Fact]
    public void Save_overwrites_existing_file_atomically()
    {
        string tempDir = CreateTestDirectory();
        try
        {
            string settingsPath = Path.Combine(tempDir, "settings.json");
            var store = new AppSettingsStore(settingsPath);

            store.Save(new AppSettings { Model = "qwen3:0.6b" });
            Assert.Equal("qwen3:0.6b", store.Load().Model);

            store.Save(new AppSettings { Model = "qwen3:1.7b" });
            Assert.Equal("qwen3:1.7b", store.Load().Model);
        }
        finally
        {
            DeleteTestDirectory(tempDir);
        }
    }

    private static string CreateTestDirectory()
    {
        string path = Path.Combine(Path.GetTempPath(), $"AppSettingsStoreTest-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static void DeleteTestDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
        }
    }
}
