# Privacy

WinDirStat AI Disk Assistant is designed for local use. It contains no project-operated account system, advertising, analytics, crash reporting, or telemetry.

## Data processed

When you select **Explain with AI**, WinDirStat creates a temporary context file containing filesystem metadata. This may include full paths, file and folder names, sizes, timestamps, attributes, scan totals, and metadata about the largest immediate children. The companion reads and deletes that temporary context file.

The companion sends that metadata, its guarded initial explanation, and your chat messages to the configured Ollama-compatible endpoint. It does not intentionally send file contents. Chat history stays in memory for the current window and is discarded when the window closes or the model changes.

The selected model name and endpoint are stored in:

```text
%LOCALAPPDATA%\WinDirStatCompanion\settings.json
```

## Local and remote endpoints

The default endpoint is the local Ollama service at `http://localhost:11434`. With that setting, AI requests remain on your computer, subject to Ollama and the selected model's behavior.

If you change the endpoint to another computer, proxy, or hosted service, the filesystem metadata and chat content described above will be transmitted to that endpoint. That operator's privacy and retention terms then apply. Do not configure an endpoint you do not trust.

## Third-party software

Ollama and downloaded models are installed separately and are not operated by this project. Review their licenses and privacy behavior before use. See [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md).
