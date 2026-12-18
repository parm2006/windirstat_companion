using System.Diagnostics;
using Spectre.Console;
using DiskAssistant.Models;
using DiskAssistant.Services;

namespace DiskAssistant.Setup;

public static class Program
{
    private const string OfficialDownloadUrl = "https://ollama.com/download/windows";
    private const string OfficialLibraryUrl = "https://ollama.com/library";

    public static async Task<int> Main(string[] args)
    {
        try
        {
            return await RunAsync(args);
        }
        catch (Exception exception)
        {
            AnsiConsole.WriteLine();
            AnsiConsole.Write(new Panel(
                new Markup(
                    "[bold red]Setup encountered an unexpected error.[/]\n\n" +
                    Markup.Escape(exception.Message)))
            {
                Border = BoxBorder.Rounded,
                BorderStyle = new Style(Color.Red),
                Padding = new Padding(2, 1)
            });

            if (!Console.IsInputRedirected)
            {
                Console.WriteLine();
                Console.Write("Press Enter to close setup...");
                Console.ReadLine();
            }

            return 1;
        }
    }

    private static async Task<int> RunAsync(string[] args)
    {
        Console.Title = "WinDirStat Companion — Ollama Setup";

        var settingsStore = new AppSettingsStore();
        using var statusService = new OllamaSetupStatusService();

        bool ensureOnly = args.Contains("--ensure", StringComparer.OrdinalIgnoreCase);
        bool forceChangeModel = args.Contains("--change-model", StringComparer.OrdinalIgnoreCase);

        // --ensure exits 0 immediately when localhost:11434/api/tags responds and saved model is installed
        if (ensureOnly)
        {
            AppSettings savedSettings = settingsStore.Load();
            try
            {
                var readiness = await statusService.CheckReadinessAsync(
                    savedSettings.Model,
                    savedSettings.Endpoint);

                if (readiness.IsServerReachable && readiness.IsModelInstalled)
                {
                    return 0;
                }
            }
            catch
            {
                // Fall through to interactive setup
            }
        }

        return await RunWizardAsync(settingsStore, statusService, forceChangeModel);
    }

    private static async Task<int> RunWizardAsync(
        AppSettingsStore settingsStore,
        OllamaSetupStatusService statusService,
        bool forceChangeModel)
    {
        AppSettings currentSettings = settingsStore.Load();

        AnsiConsole.Clear();

        var headerPanel = new Panel(
            new Markup(
                "[bold cyan]WinDirStat Companion[/] [bold white]— Local Ollama AI Setup[/]\n" +
                "[dim]Private, on-device disk analysis using Ollama models[/]"))
        {
            Border = BoxBorder.Rounded,
            BorderStyle = new Style(Color.Cyan1),
            Padding = new Padding(2, 1)
        };
        AnsiConsole.Write(headerPanel);
        AnsiConsole.WriteLine();

        // 1. Show ollama --version
        string? cliVersion = GetOllamaCliVersion();
        if (!string.IsNullOrWhiteSpace(cliVersion))
        {
            AnsiConsole.MarkupLine($"[green]✓[/] [bold]CLI Version:[/] [dim]{Markup.Escape(cliVersion)}[/]");
        }
        else
        {
            AnsiConsole.MarkupLine("[yellow]![/] [bold]CLI:[/] [dim]ollama command was not found in system PATH[/]");
        }

        // 2. Verify Ollama service connectivity
        string endpoint = currentSettings.Endpoint;
        bool serviceReady = false;

        while (!serviceReady)
        {
            OllamaReadinessStatus initialStatus = await AnsiConsole.Status()
                .Spinner(Spinner.Known.Dots)
                .SpinnerStyle(Style.Parse("yellow"))
                .StartAsync($"Checking Ollama service at [dim]{Markup.Escape(endpoint)}[/]...", async _ =>
                {
                    return await statusService.CheckReadinessAsync(currentSettings.Model, endpoint);
                });

            if (initialStatus.IsServerReachable)
            {
                string versionInfo = !string.IsNullOrWhiteSpace(initialStatus.ServerVersion)
                    ? $" (Server v{Markup.Escape(initialStatus.ServerVersion)})"
                    : "";
                AnsiConsole.MarkupLine($"[green]✓[/] [bold]Service:[/] Connected to Ollama at [cyan]{Markup.Escape(endpoint)}[/]{versionInfo}");
                serviceReady = true;
                break;
            }

            AnsiConsole.WriteLine();
            var offlinePanel = new Panel(
                new Markup(
                    $"[bold red]Ollama is not running or not reachable at[/] [yellow]{Markup.Escape(endpoint)}[/]\n\n" +
                    "WinDirStat Companion requires Ollama to run local AI models.\n\n" +
                    "• [bold]Quick Install:[/]     [cyan]irm https://ollama.com/install.ps1 | iex[/]\n" +
                    $"• [bold]Official Download:[/] [link={OfficialDownloadUrl}]{OfficialDownloadUrl}[/]\n" +
                    $"• [bold]Model Library:[/]     [link={OfficialLibraryUrl}]{OfficialLibraryUrl}[/]"))
            {
                Border = BoxBorder.Rounded,
                BorderStyle = new Style(Color.Red),
                Padding = new Padding(2, 1)
            };
            AnsiConsole.Write(offlinePanel);
            AnsiConsole.WriteLine();

            var action = AnsiConsole.Prompt(
                new SelectionPrompt<string>()
                    .Title("[bold white]Choose an action to proceed:[/]")
                    .AddChoices(
                        "Install Ollama now (PowerShell: irm https://ollama.com/install.ps1 | iex)",
                        "Retry connection",
                        "Open official download page in browser",
                        "Change endpoint URL",
                        "Exit setup"));

            if (action.StartsWith("Install Ollama now", StringComparison.OrdinalIgnoreCase))
            {
                await InstallOllamaViaPowerShellAsync();
                continue;
            }
            if (action == "Retry connection")
            {
                continue;
            }
            if (action == "Open official download page in browser")
            {
                OpenBrowserUrl(OfficialDownloadUrl);
                continue;
            }
            if (action == "Change endpoint URL")
            {
                endpoint = AnsiConsole.Ask<string>(
                    "Enter Ollama endpoint URL:",
                    currentSettings.Endpoint);
                endpoint = OllamaSetupStatusService.NormalizeEndpoint(endpoint);
                continue;
            }

            AnsiConsole.MarkupLine("[yellow]Setup canceled by user.[/]");
            return 1;
        }

        AnsiConsole.WriteLine();

        // 3. If model already ready and not forced to change model, allow keeping current
        if (!forceChangeModel)
        {
            var modelStatus = await statusService.CheckReadinessAsync(currentSettings.Model, endpoint);
            if (modelStatus.IsModelInstalled)
            {
                var readyPanel = new Panel(
                    new Markup(
                        $"[bold green]Model '{Markup.Escape(currentSettings.Model)}' is already installed and verified![/]\n" +
                        $"Endpoint: [dim]{Markup.Escape(endpoint)}[/]"))
                {
                    Border = BoxBorder.Rounded,
                    BorderStyle = new Style(Color.Green),
                    Padding = new Padding(2, 1)
                };
                AnsiConsole.Write(readyPanel);
                AnsiConsole.WriteLine();

                var choice = AnsiConsole.Prompt(
                    new SelectionPrompt<string>()
                        .Title("[bold white]What would you like to do?[/]")
                        .AddChoices(
                            $"Keep current model ({Markup.Escape(currentSettings.Model)})",
                            "Change AI model",
                            "Exit"));

                if (choice.StartsWith("Keep current model", StringComparison.OrdinalIgnoreCase))
                {
                    currentSettings = currentSettings with { Endpoint = endpoint };
                    settingsStore.Save(currentSettings);
                    return 0;
                }
                if (choice == "Exit")
                {
                    return 0;
                }
            }
        }

        // 4. Model selection picker flow
        return await RunModelSelectionPickerAsync(settingsStore, statusService, endpoint);
    }

    private static async Task<int> RunModelSelectionPickerAsync(
        AppSettingsStore settingsStore,
        OllamaSetupStatusService statusService,
        string endpoint)
    {
        while (true)
        {
            IReadOnlyList<string> installedModels;
            try
            {
                installedModels = await AnsiConsole.Status()
                    .Spinner(Spinner.Known.Dots)
                    .SpinnerStyle(Style.Parse("cyan"))
                    .StartAsync("Retrieving installed models from Ollama...", async _ =>
                    {
                        return await statusService.GetInstalledModelsAsync(endpoint);
                    });
            }
            catch (Exception exception)
            {
                AnsiConsole.WriteLine();
                var errorPanel = new Panel(
                    new Markup(
                        $"[bold red]Failed to retrieve installed models from Ollama at[/] [yellow]{Markup.Escape(endpoint)}[/]\n\n" +
                        $"Details: {Markup.Escape(exception.Message)}\n\n" +
                        "[dim]Verify that the Ollama service is running properly and responsive.[/]"))
                {
                    Border = BoxBorder.Rounded,
                    BorderStyle = new Style(Color.Red),
                    Padding = new Padding(2, 1)
                };
                AnsiConsole.Write(errorPanel);
                AnsiConsole.WriteLine();

                var failureAction = AnsiConsole.Prompt(
                    new SelectionPrompt<string>()
                        .Title("[bold white]Choose an action to proceed:[/]")
                        .AddChoices(
                            "Retry retrieving models",
                            "Exit setup"));

                if (failureAction == "Retry retrieving models")
                {
                    continue;
                }

                AnsiConsole.MarkupLine("[yellow]Setup canceled by user.[/]");
                return 1;
            }

            var prompt = new SelectionPrompt<ModelOption>()
                .Title("[bold white]Select an AI model for WinDirStat Companion:[/]")
                .PageSize(12)
                .UseConverter(opt => opt.DisplayText);

            // Recommendations:
            // qwen3:1.7b about 1.4 GB balanced default
            // qwen3:0.6b about 523 MB
            // qwen3:4b-instruct about 2.5 GB
            var recommendations = new (string Tag, string Size, string Description)[]
            {
                (AppSettings.RecommendedModelBalanced, "about 1.4 GB", "Balanced default — optimal quality and speed"),
                (AppSettings.RecommendedModelSmall, "about 523 MB", "Lightweight — fast, minimal RAM footprint"),
                (AppSettings.RecommendedModelInstruct, "about 2.5 GB", "Instruct model — detailed analysis, needs more RAM")
            };

            foreach (var rec in recommendations)
            {
                bool isInstalled = OllamaSetupStatusService.IsModelInstalled(rec.Tag, installedModels);
                string text = BuildRecommendedModelDisplayText(
                    rec.Tag,
                    rec.Size,
                    rec.Description,
                    isInstalled);

                prompt.AddChoice(new ModelOption(rec.Tag, text, isInstalled, IsAction: false));
            }

            // List other installed models not already in recommendations
            foreach (var installed in installedModels)
            {
                bool matchesRecommendation = recommendations.Any(r =>
                    OllamaSetupStatusService.IsModelMatch(r.Tag, installed));

                if (!matchesRecommendation)
                {
                    prompt.AddChoice(new ModelOption(
                        installed,
                        BuildInstalledModelDisplayText(installed),
                        IsInstalled: true,
                        IsAction: false));
                }
            }

            // Additional actions
            prompt.AddChoice(new ModelOption("CUSTOM", "[yellow]Enter custom model name...[/]", false, IsAction: true));
            prompt.AddChoice(new ModelOption("LIBRARY", $"[blue]Browse Ollama library ({OfficialLibraryUrl})[/]", false, IsAction: true));
            prompt.AddChoice(new ModelOption("REFRESH", "[dim]Refresh model list[/]", false, IsAction: true));
            prompt.AddChoice(new ModelOption("EXIT", "[red]Cancel setup[/]", false, IsAction: true));

            ModelOption selected = AnsiConsole.Prompt(prompt);

            if (selected.Tag == "EXIT")
            {
                AnsiConsole.MarkupLine("[yellow]Setup canceled by user.[/]");
                return 1;
            }
            if (selected.Tag == "REFRESH")
            {
                continue;
            }
            if (selected.Tag == "LIBRARY")
            {
                OpenBrowserUrl(OfficialLibraryUrl);
                continue;
            }

            string targetModel = selected.Tag;
            bool isTargetInstalled = selected.IsInstalled;

            if (selected.Tag == "CUSTOM")
            {
                targetModel = AnsiConsole.Ask<string>("[bold white]Enter model name or tag (e.g. llama3.2:3b):[/]").Trim();
                if (string.IsNullOrWhiteSpace(targetModel))
                {
                    continue;
                }
                isTargetInstalled = OllamaSetupStatusService.IsModelInstalled(targetModel, installedModels);
            }

            // Explicit confirmation before running ollama pull
            if (!isTargetInstalled)
            {
                AnsiConsole.WriteLine();
                bool confirm = AnsiConsole.Confirm(
                    $"[yellow]Model '[bold white]{Markup.Escape(targetModel)}[/]' is not currently installed locally.[/]\n" +
                    $"Would you like to run [cyan]ollama pull {Markup.Escape(targetModel)}[/] now?",
                    defaultValue: true);

                if (!confirm)
                {
                    AnsiConsole.MarkupLine("[yellow]Pull canceled. Please choose another model or pull manually.[/]");
                    AnsiConsole.WriteLine();
                    continue;
                }

                AnsiConsole.WriteLine();
                AnsiConsole.MarkupLine($"[dim]Running 'ollama pull {Markup.Escape(targetModel)}'...[/]");

                bool pullSuccess = await RunOllamaPullAsync(targetModel);
                if (!pullSuccess)
                {
                    AnsiConsole.MarkupLine($"[bold red]Failed to complete 'ollama pull {Markup.Escape(targetModel)}'.[/]");
                    AnsiConsole.WriteLine();
                    continue;
                }
            }

            // Exit 0 only after model/service validation
            OllamaReadinessStatus validationStatus = await AnsiConsole.Status()
                .Spinner(Spinner.Known.Dots)
                .SpinnerStyle(Style.Parse("green"))
                .StartAsync($"Validating model [bold]{Markup.Escape(targetModel)}[/] with Ollama...", async _ =>
                {
                    return await statusService.CheckReadinessAsync(targetModel, endpoint);
                });

            if (!validationStatus.IsServerReachable || !validationStatus.IsModelInstalled)
            {
                AnsiConsole.WriteLine();
                var errorPanel = new Panel(
                    new Markup(
                        $"[bold red]Validation failed for model '{Markup.Escape(targetModel)}'[/]\n\n" +
                        $"Details: {Markup.Escape(validationStatus.ErrorMessage ?? "Model could not be verified in Ollama.")}\n\n" +
                        "Confirm that Ollama has finished downloading the model."))
                {
                    Border = BoxBorder.Rounded,
                    BorderStyle = new Style(Color.Red),
                    Padding = new Padding(2, 1)
                };
                AnsiConsole.Write(errorPanel);
                AnsiConsole.WriteLine();
                continue;
            }

            // Save endpoint/model atomically to LOCALAPPDATA\WinDirStatCompanion\settings.json
            var newSettings = new AppSettings
            {
                Endpoint = endpoint,
                Model = targetModel
            };

            settingsStore.Save(newSettings);

            AnsiConsole.WriteLine();
            var successPanel = new Panel(
                new Markup(
                    "[bold green]✓ WinDirStat Companion Setup Complete![/]\n\n" +
                    $"• [bold]Active Model:[/] [bold white]{Markup.Escape(targetModel)}[/]\n" +
                    $"• [bold]Ollama Host:[/]  [dim]{Markup.Escape(endpoint)}[/]\n" +
                    $"• [bold]Saved To:[/]     [dim]{Markup.Escape(settingsStore.SettingsFilePath)}[/]\n\n" +
                    "[dim]Model is validated and ready for AI disk analysis.[/]"))
            {
                Border = BoxBorder.Rounded,
                BorderStyle = new Style(Color.Green),
                Padding = new Padding(2, 1)
            };
            AnsiConsole.Write(successPanel);
            AnsiConsole.WriteLine();

            return 0; // Exit 0 only after successful model and service validation!
        }
    }

    private static async Task<bool> RunOllamaPullAsync(string model)
    {
        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = "ollama",
                UseShellExecute = false
            };
            startInfo.ArgumentList.Add("pull");
            startInfo.ArgumentList.Add(model);

            using var process = Process.Start(startInfo);
            if (process is null)
            {
                AnsiConsole.MarkupLine("[bold red]Failed to start ollama process.[/]");
                return false;
            }

            await process.WaitForExitAsync();
            return process.ExitCode == 0;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            AnsiConsole.MarkupLine(
                "[bold red]Could not find 'ollama' in system PATH.[/]\n" +
                $"Please download Ollama from {OfficialDownloadUrl} or run manually:\n" +
                $"  ollama pull {Markup.Escape(model)}");
            return false;
        }
        catch (Exception exception)
        {
            AnsiConsole.MarkupLine($"[bold red]Error running ollama pull: {Markup.Escape(exception.Message)}[/]");
            return false;
        }
    }

    private static async Task InstallOllamaViaPowerShellAsync()
    {
        AnsiConsole.WriteLine();
        AnsiConsole.MarkupLine("[cyan]Running Ollama installer via PowerShell:[/] [dim]irm https://ollama.com/install.ps1 | iex[/]");

        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = "-NoProfile -ExecutionPolicy Bypass -Command \"irm https://ollama.com/install.ps1 | iex\"",
                UseShellExecute = false
            };

            using var process = Process.Start(startInfo);
            if (process is null)
            {
                AnsiConsole.MarkupLine("[red]Failed to launch PowerShell.[/]");
                return;
            }

            await process.WaitForExitAsync();
            if (process.ExitCode == 0)
            {
                AnsiConsole.MarkupLine("[green]✓ Ollama installation completed. Re-checking service...[/]");
            }
            else
            {
                AnsiConsole.MarkupLine($"[yellow]! Installer exited with code {process.ExitCode}. Re-checking service...[/]");
            }
        }
        catch (Exception exception)
        {
            AnsiConsole.MarkupLine($"[red]Could not run Ollama PowerShell installer: {Markup.Escape(exception.Message)}[/]");
        }
    }

    private static string? GetOllamaCliVersion()
    {
        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = "ollama",
                Arguments = "--version",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            using var process = Process.Start(startInfo);
            if (process is null)
            {
                return null;
            }

            string output = process.StandardOutput.ReadToEnd().Trim();
            process.WaitForExit(3000);

            if (!string.IsNullOrWhiteSpace(output))
            {
                return output;
            }

            string error = process.StandardError.ReadToEnd().Trim();
            return !string.IsNullOrWhiteSpace(error) ? error : null;
        }
        catch
        {
            return null;
        }
    }

    private static void OpenBrowserUrl(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = url,
                UseShellExecute = true
            });
            AnsiConsole.MarkupLine($"[dim]Opened {Markup.Escape(url)} in web browser.[/]");
        }
        catch (Exception exception)
        {
            AnsiConsole.MarkupLine($"[yellow]Unable to open browser: {Markup.Escape(exception.Message)}[/]");
            AnsiConsole.MarkupLine($"[yellow]Please visit: {Markup.Escape(url)}[/]");
        }
    }

    internal static string BuildRecommendedModelDisplayText(
        string tag,
        string size,
        string description,
        bool isInstalled)
    {
        string installedLabel = Markup.Escape("[installed]");
        string details =
            $"[bold white]{Markup.Escape(tag)}[/] ({Markup.Escape(size)}) — " +
            $"[dim]{Markup.Escape(description)}[/]";

        return isInstalled
            ? $"[green]{installedLabel}[/] {details}"
            : details;
    }

    internal static string BuildInstalledModelDisplayText(string model)
    {
        string installedLabel = Markup.Escape("[installed]");
        return $"[green]{installedLabel}[/] [cyan]{Markup.Escape(model)}[/]";
    }

    private sealed record ModelOption(
        string Tag,
        string DisplayText,
        bool IsInstalled,
        bool IsAction);
}
