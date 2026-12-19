using System.IO;
using DiskAssistant.Models;
using DiskAssistant.Services;

namespace DiskAssistant.Tests;

public sealed class MetadataRedactorTests
{
    [Fact]
    public void Redact_masks_windows_profile_username_and_preserves_app_structure()
    {
        var redactor = new MetadataRedactor("alexdev", "WORKSTATION-42");
        FileSystemItemMetadata metadata = CreateMetadata(
            @"C:\Users\alexdev\AppData\Local\NVIDIA\DXCache",
            "DXCache",
            isDirectory: true);

        RedactionResult result = redactor.Redact(metadata);

        Assert.Equal(@"C:\Users\<USER>\AppData\Local\NVIDIA\DXCache", result.RedactedMetadata.FullPath);
        Assert.Equal("DXCache", result.RedactedMetadata.Name);
        Assert.Contains("windowsUsername", result.RedactedCategories);
    }

    [Fact]
    public void Redact_masks_username_on_secondary_drive_paths_case_insensitively()
    {
        var redactor = new MetadataRedactor("alexdev", "WORKSTATION-42");
        FileSystemItemMetadata metadata = CreateMetadata(
            @"D:\AlexDev\MyDownloads\pixilart-sprite.png",
            "pixilart-sprite.png");

        RedactionResult result = redactor.Redact(metadata);

        Assert.Equal(@"D:\<USER>\MyDownloads\pixilart-sprite.png", result.RedactedMetadata.FullPath);
        Assert.Contains("windowsUsername", result.RedactedCategories);
    }

    [Fact]
    public void Redact_preserves_shared_windows_profile_folders_like_public_and_default()
    {
        var redactor = new MetadataRedactor("alexdev", "WORKSTATION-42");
        FileSystemItemMetadata metadata = CreateMetadata(
            @"C:\Users\Public\Documents\readme.txt",
            "readme.txt");

        RedactionResult result = redactor.Redact(metadata);

        Assert.Equal(@"C:\Users\Public\Documents\readme.txt", result.RedactedMetadata.FullPath);
        Assert.Empty(result.RedactedCategories);
    }

    [Fact]
    public void Redact_preserves_system_and_program_files_paths_without_false_positives()
    {
        var redactor = new MetadataRedactor("alexdev", "WORKSTATION-42");
        FileSystemItemMetadata winSxs = CreateMetadata(@"C:\Windows\WinSxS", "WinSxS", isDirectory: true);
        FileSystemItemMetadata docker = CreateMetadata(@"C:\Program Files\Docker\Docker", "Docker", isDirectory: true);
        FileSystemItemMetadata buildFile = CreateMetadata(
            @"C:\Windows\WinSxS\amd64_microsoft-windows_10.0.19045.5131_none\file.dll",
            "file.dll");

        Assert.Equal(@"C:\Windows\WinSxS", redactor.Redact(winSxs).RedactedMetadata.FullPath);
        Assert.Equal(@"C:\Program Files\Docker\Docker", redactor.Redact(docker).RedactedMetadata.FullPath);
        Assert.Equal(
            @"C:\Windows\WinSxS\amd64_microsoft-windows_10.0.19045.5131_none\file.dll",
            redactor.Redact(buildFile).RedactedMetadata.FullPath);
    }

    [Fact]
    public void Redact_masks_unc_hostnames_emails_and_non_loopback_ips()
    {
        var redactor = new MetadataRedactor("alexdev", "DEVBOX-01");
        FileSystemItemMetadata metadata = CreateMetadata(
            @"\\fileserver-corp\team-exports\192.168.10.55\invoice_alice.smith@example.com.pdf",
            "invoice_alice.smith@example.com.pdf");

        RedactionResult result = redactor.Redact(metadata);

        Assert.Equal(
            @"\\<HOST>\team-exports\<IP>\<EMAIL>.pdf",
            result.RedactedMetadata.FullPath);
        Assert.Equal("<EMAIL>.pdf", result.RedactedMetadata.Name);
        Assert.Contains("uncHost", result.RedactedCategories);
        Assert.Contains("ipAddress", result.RedactedCategories);
        Assert.Contains("email", result.RedactedCategories);
    }

    [Fact]
    public void RedactText_preserves_loopback_ip_and_windows_device_prefix()
    {
        var redactor = new MetadataRedactor("alexdev", "DEVBOX-01");

        string scrubbed = redactor.RedactText(@"\\?\C:\Users\alexdev\127.0.0.1\DEVBOX-01\log.txt");

        Assert.Equal(@"\\?\C:\Users\<USER>\127.0.0.1\<MACHINE>\log.txt", scrubbed);
    }

    [Fact]
    public void Redact_masks_secret_tokens_and_keys_in_filenames()
    {
        var redactor = new MetadataRedactor("alexdev", "DEVBOX-01");
        FileSystemItemMetadata metadata = CreateMetadata(
            @"C:\Users\alexdev\Desktop\backup_sk-proj-AbCdEf1234567890XyZ_token=0123456789abcdef0123456789abcdef.txt",
            "backup_sk-proj-AbCdEf1234567890XyZ_token=0123456789abcdef0123456789abcdef.txt");

        RedactionResult result = redactor.Redact(metadata);

        Assert.DoesNotContain("sk-proj-", result.RedactedMetadata.FullPath);
        Assert.DoesNotContain("0123456789abcdef0123456789abcdef", result.RedactedMetadata.FullPath);
        Assert.Contains("<TOKEN>", result.RedactedMetadata.FullPath);
        Assert.Contains("secretToken", result.RedactedCategories);
    }

    [Fact]
    public void Redact_scrubs_windirstat_selection_context_and_largest_children()
    {
        var redactor = new MetadataRedactor("alexdev", "DEVBOX-01");
        var context = new WinDirStatSelectionContext
        {
            SchemaVersion = 1,
            FullPath = @"C:\Users\alexdev\Projects\web-app",
            Name = "web-app",
            Extension = string.Empty,
            ItemType = WinDirStatItemType.Directory,
            PhysicalSize = 2_000_000,
            LogicalSize = 1_900_000,
            LargestChildren =
            [
                new WinDirStatChildContext
                {
                    FullPath = @"C:\Users\alexdev\Projects\web-app\ghp_1234567890abcdefghij1234567890.log",
                    Name = "ghp_1234567890abcdefghij1234567890.log",
                    ItemType = WinDirStatItemType.File
                },
                new WinDirStatChildContext
                {
                    FullPath = @"C:\Users\alexdev\Projects\web-app\node_modules",
                    Name = "node_modules",
                    ItemType = WinDirStatItemType.Directory
                }
            ]
        };

        FileSystemItemMetadata metadata = CreateMetadata(
            @"C:\Users\alexdev\Projects\web-app",
            "web-app",
            isDirectory: true,
            context: context);

        RedactionResult result = redactor.Redact(metadata);

        WinDirStatSelectionContext redactedCtx = result.RedactedMetadata.WinDirStatContext!;
        Assert.Equal(@"C:\Users\<USER>\Projects\web-app", redactedCtx.FullPath);
        Assert.Equal(@"C:\Users\<USER>\Projects\web-app\<TOKEN>.log", redactedCtx.LargestChildren[0].FullPath);
        Assert.Equal("<TOKEN>.log", redactedCtx.LargestChildren[0].Name);
        Assert.Equal(@"C:\Users\<USER>\Projects\web-app\node_modules", redactedCtx.LargestChildren[1].FullPath);
        Assert.Equal("node_modules", redactedCtx.LargestChildren[1].Name);
    }

    [Fact]
    public void RedactConversationRequest_scrubs_metadata_history_and_user_message()
    {
        var redactor = new MetadataRedactor("alexdev", "DEVBOX-01");
        FileSystemItemMetadata metadata = CreateMetadata(
            @"C:\Users\alexdev\AppData\Local\Temp",
            "Temp",
            isDirectory: true);

        var explanation = new FileExplanation(
            Summary: @"Temp folder for alexdev on DEVBOX-01",
            Purpose: "Holds temp files",
            Importance: "low",
            LikelyCreatedBy: "Windows",
            OpenedBy: "Apps",
            CurrentlyRequiredBy: "No evidence",
            Evidence: [@"Located under C:\Users\alexdev\AppData\Local"],
            Uncertainty: "Active locks unknown",
            DeletionGuidance: new DeletionGuidance(
                DeletionLevel.NoDeletionRecommended,
                DeletionConclusion.InsufficientEvidence,
                DeletionTarget.None,
                @"Inspect C:\Users\alexdev\AppData\Local\Temp first.",
                "Verify before removing.",
                [],
                [],
                []));

        var request = new ConversationRequest(
            metadata,
            explanation,
            [
                new ChatMessage(ChatRole.User, @"Can alexdev delete C:\Users\alexdev\AppData\Local\Temp?"),
                new ChatMessage(ChatRole.Assistant, "Be careful with active temp files on DEVBOX-01.")
            ],
            "What about alice@example.com backup inside Temp?");

        ConversationRequest scrubbed = redactor.RedactConversationRequest(request);

        Assert.Equal(@"C:\Users\<USER>\AppData\Local\Temp", scrubbed.Metadata.FullPath);
        Assert.DoesNotContain("alexdev", scrubbed.InitialExplanation.Summary, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("DEVBOX-01", scrubbed.InitialExplanation.Summary, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(@"Can <USER> delete C:\Users\<USER>\AppData\Local\Temp?", scrubbed.PreviousMessages[0].Content);
        Assert.Equal("Be careful with active temp files on <MACHINE>.", scrubbed.PreviousMessages[1].Content);
        Assert.Equal("What about <EMAIL> backup inside Temp?", scrubbed.UserMessage);
    }

    [Fact]
    public void RestoreRedactedText_restores_username_and_machine_name_round_trip()
    {
        var redactor = new MetadataRedactor(currentUserName: "alexdev", machineName: "DEVBOX-01");
        string original = @"C:\Users\alexdev\Documents\report.txt on DEVBOX-01";
        string scrubbed = redactor.RedactText(original);

        Assert.Equal(@"C:\Users\<USER>\Documents\report.txt on <MACHINE>", scrubbed);
        Assert.Equal(original, redactor.RestoreRedactedText(scrubbed));
    }

    [Fact]
    public void RestoreRedactedText_restores_json_escaped_user_and_machine_placeholders()
    {
        var redactor = new MetadataRedactor(currentUserName: "alexdev", machineName: "DEVBOX-01");
        string escapedArgs = """{"path":"C:\\Users\\\u003cUSER\u003e\\AppData\\Local","host":"\u003CMACHINE\u003E"}""";

        string restored = redactor.RestoreRedactedText(escapedArgs);

        Assert.Equal("""{"path":"C:\\Users\\alexdev\\AppData\\Local","host":"DEVBOX-01"}""", restored);
    }

    [Fact]
    public void RestoreRedactedText_restores_literal_and_json_escaped_host_placeholders()
    {
        var redactor = new MetadataRedactor(currentUserName: "TestOperator", machineName: "WORKSTATION-42");
        string original = @"\\WORKSTATION-42\Users\TestOperator\Downloads\archive.zip";
        string scrubbed = redactor.RedactText(original);

        Assert.Equal(@"\\<HOST>\Users\<USER>\Downloads\archive.zip", scrubbed);
        Assert.Equal(original, redactor.RestoreRedactedText(scrubbed));

        string escaped = scrubbed.Replace("<", @"\u003c").Replace(">", @"\u003e");
        Assert.Equal(original, redactor.RestoreRedactedText(escaped));
    }

    private static FileSystemItemMetadata CreateMetadata(
        string fullPath,
        string name,
        bool isDirectory = false,
        WinDirStatSelectionContext? context = null) =>
        new(
            fullPath,
            name,
            isDirectory ? string.Empty : Path.GetExtension(name),
            isDirectory,
            isDirectory ? null : 1024,
            isDirectory ? FileAttributes.Directory : FileAttributes.Archive,
            DateTime.UnixEpoch,
            DateTime.UnixEpoch,
            CloudFileState.Local,
            FileContentKind.Unknown,
            false,
            context);
}
