using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using DiskAssistant.Models;
using DiskAssistant.Services;

namespace DiskAssistant;

public partial class MainWindow : Window
{
    private ILlmProvider? llmProvider;
    private FileSystemItemMetadata? selectedMetadata;
    private readonly AppSettingsStore settingsStore = new();
    private readonly OllamaSetupStatusService setupStatusService = new();
    private AppSettings currentSettings = new();

    private readonly SemaphoreSlim analysisGate = new(1, 1);
    private CancellationTokenSource? currentAnalysisCts;
    private CancellationTokenSource? currentChatCts;
    private ConversationSession? conversationSession;
    private ChatCoordinator? chatCoordinator;
    private bool isSetupRunning;
    private int activeOperations;
    private bool isClosed;
    private readonly object disposeLock = new();
    private bool isDisposed;

    private const int DwmUseImmersiveDarkMode = 20;
    private const int DwmUseImmersiveDarkModeBefore20H1 = 19;
    private const int DwmBorderColor = 34;
    private const int DwmCaptionColor = 35;
    private const int DwmTextColor = 36;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(
        IntPtr windowHandle,
        int attribute,
        ref int attributeValue,
        int attributeSize);

    public MainWindow()
    {
        InitializeComponent();

        try
        {
            selectedMetadata = new LaunchContextLoader().Load(
                Environment.GetCommandLineArgs());

            SelectedPathText.Text = selectedMetadata.FullPath;

            DisplayMetadata(selectedMetadata);

            Loaded += MainWindow_Loaded;
        }
        catch (Exception exception)
        {
            ShowError(exception.Message);
        }
    }

    private async void MainWindow_Loaded(
        object sender,
        RoutedEventArgs e)
    {
        if (selectedMetadata is null || isClosed)
        {
            return;
        }

        Interlocked.Increment(ref activeOperations);
        try
        {
            currentSettings = settingsStore.Load();

            // Validate setup: use saved model if ready, else launch adjacent setup --ensure
            var readiness = await setupStatusService.CheckReadinessAsync(
                currentSettings.Model,
                currentSettings.Endpoint);

            if (isClosed)
            {
                return;
            }

            if (readiness.IsServerReachable && readiness.IsModelInstalled)
            {
                await ReplaceProviderAsync(currentSettings);
                await StartAnalysisAsync();
                return;
            }

            // Setup is not ready; launch adjacent setup --ensure
            StatusText.Text = "Ollama setup required";
            ProviderStatusText.Text = "Setup needed";
            ProviderStatusText.Foreground = Brushes.Gold;
            DisableChat();

            int exitCode = await LaunchAdjacentSetupAsync("--ensure");
            if (isClosed)
            {
                return;
            }

            if (exitCode == 0)
            {
                currentSettings = settingsStore.Load();
                var recheck = await setupStatusService.CheckReadinessAsync(
                    currentSettings.Model,
                    currentSettings.Endpoint);

                if (isClosed)
                {
                    return;
                }

                if (recheck.IsServerReachable && recheck.IsModelInstalled)
                {
                    await ReplaceProviderAsync(currentSettings);
                    await StartAnalysisAsync();
                    return;
                }
            }

            if (!isClosed)
            {
                // Missing, canceled, or invalid setup gives clear status and disabled chat
                ShowSetupRequiredState();
            }
        }
        catch (ObjectDisposedException) when (isClosed)
        {
        }
        finally
        {
            Interlocked.Decrement(ref activeOperations);
            TryDisposeResources();
        }
    }

    private async void ChangeModelButton_Click(
        object sender,
        RoutedEventArgs e)
    {
        if (isSetupRunning || isClosed)
        {
            return;
        }

        Interlocked.Increment(ref activeOperations);
        try
        {
            // Prevent concurrent analysis
            CancelOngoingAnalysis();
            CancelOngoingChat();
            DisableChat();

            StatusText.Text = "Opening model setup...";
            ProviderStatusText.Text = "Setup in progress";
            ProviderStatusText.Foreground = Brushes.Gold;

            // Launch adjacent DiskAssistant.Setup.exe --change-model asynchronously
            int exitCode = await LaunchAdjacentSetupAsync("--change-model");

            if (isClosed)
            {
                return;
            }

            if (exitCode == 0)
            {
                // Reload settings
                currentSettings = settingsStore.Load();

                var recheck = await setupStatusService.CheckReadinessAsync(
                    currentSettings.Model,
                    currentSettings.Endpoint);

                if (isClosed)
                {
                    return;
                }

                if (recheck.IsServerReachable && recheck.IsModelInstalled)
                {
                    // Recreate OllamaProvider
                    await ReplaceProviderAsync(currentSettings);

                    // Restart initial analysis / new conversation
                    ResetConversationState();
                    if (selectedMetadata is not null)
                    {
                        await StartAnalysisAsync();
                    }
                    return;
                }
            }

            if (isClosed)
            {
                return;
            }

            // If canceled or validation failed
            var fallbackCheck = await setupStatusService.CheckReadinessAsync(
                currentSettings.Model,
                currentSettings.Endpoint);

            if (isClosed)
            {
                return;
            }

            if (fallbackCheck.IsServerReachable && fallbackCheck.IsModelInstalled && llmProvider is not null)
            {
                StatusText.Text = "Model change canceled";
                ProviderStatusText.Text = $"Ollama: {currentSettings.Model}";
                ProviderStatusText.Foreground = Brushes.LightGreen;
                EnableChat();
            }
            else
            {
                ShowSetupRequiredState();
            }
        }
        catch (ObjectDisposedException) when (isClosed)
        {
        }
        finally
        {
            Interlocked.Decrement(ref activeOperations);
            TryDisposeResources();
        }
    }

    private async Task ReplaceProviderAsync(AppSettings settings)
    {
        ILlmProvider? previousProvider = llmProvider;
        llmProvider = null;

        if (previousProvider is not null)
        {
            using var releaseTimeout = new CancellationTokenSource(
                TimeSpan.FromSeconds(2));
            await previousProvider.ReleaseModelAsync(releaseTimeout.Token);
            if (previousProvider is IDisposable disposableProvider)
            {
                disposableProvider.Dispose();
            }
        }

        string normalizedEndpoint = OllamaSetupStatusService.NormalizeEndpoint(settings.Endpoint);
        llmProvider = new OllamaProvider(
            new HttpClient
            {
                BaseAddress = new Uri(normalizedEndpoint),
                Timeout = TimeSpan.FromMinutes(5)
            },
            settings.Model
        );
    }

    private async Task StartAnalysisAsync()
    {
        if (selectedMetadata is null || llmProvider is null || isClosed)
        {
            return;
        }

        // Prevent concurrent analysis
        CancelOngoingAnalysis();

        var cts = new CancellationTokenSource();
        currentAnalysisCts = cts;

        Interlocked.Increment(ref activeOperations);
        bool gateAcquired = false;
        try
        {
            await analysisGate.WaitAsync();
            gateAcquired = true;

            if (isClosed || cts.IsCancellationRequested)
            {
                return;
            }

            StatusText.Text = $"Analyzing selected item ({currentSettings.Model})...";
            ProviderStatusText.Text = "Ollama: working";
            ProviderStatusText.Foreground = Brushes.Gold;
            DisableChat();

            FileExplanation explanation =
                await llmProvider.ExplainAsync(selectedMetadata, cts.Token);

            if (isClosed || cts.IsCancellationRequested)
            {
                return;
            }

            DisplayExplanation(explanation);

            conversationSession = new ConversationSession(
                selectedMetadata,
                explanation);
            chatCoordinator = new ChatCoordinator(
                conversationSession,
                llmProvider);

            StatusText.Text = "Analysis complete";
            ProviderStatusText.Text = $"Ollama: {currentSettings.Model}";
            ProviderStatusText.Foreground = Brushes.LightGreen;
            EnableChat();
        }
        catch (OperationCanceledException)
        {
            if (!isClosed)
            {
                StatusText.Text = "Analysis canceled";
                ProviderStatusText.Text = "Ollama: idle";
                ProviderStatusText.Foreground = Brushes.LightGray;
            }
        }
        catch (ObjectDisposedException) when (isClosed)
        {
        }
        catch (LlmConnectionException exception)
        {
            if (!isClosed)
            {
                ShowAnalysisFailure(
                    "Ollama: offline",
                    "Connection error",
                    exception.Message);
            }
        }
        catch (LlmTimeoutException exception)
        {
            if (!isClosed)
            {
                ShowAnalysisFailure(
                    "Ollama: timed out",
                    "Response timeout",
                    exception.Message);
            }
        }
        catch (LlmResponseException exception)
        {
            if (!isClosed)
            {
                ShowAnalysisFailure(
                    "Ollama: response error",
                    "Response format error",
                    exception.Message);
            }
        }
        catch (Exception exception)
        {
            if (!isClosed)
            {
                ShowAnalysisFailure(
                    "Analysis error",
                    "Unexpected analysis error",
                    exception.Message);
            }
        }
        finally
        {
            if (gateAcquired)
            {
                try
                {
                    analysisGate.Release();
                }
                catch (ObjectDisposedException)
                {
                }
            }

            cts.Dispose();
            if (ReferenceEquals(currentAnalysisCts, cts))
            {
                currentAnalysisCts = null;
            }

            Interlocked.Decrement(ref activeOperations);
            TryDisposeResources();
        }
    }

    private void CancelOngoingAnalysis()
    {
        if (currentAnalysisCts is not null)
        {
            try
            {
                currentAnalysisCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
            catch
            {
            }
            currentAnalysisCts = null;
        }
    }

    private void CancelOngoingChat()
    {
        if (currentChatCts is null)
        {
            return;
        }

        try
        {
            currentChatCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        currentChatCts = null;
    }

    private async void SendButton_Click(
        object sender,
        RoutedEventArgs e)
    {
        await SendChatMessageAsync();
    }

    private async void ChatInput_PreviewKeyDown(
        object sender,
        KeyEventArgs e)
    {
        if (e.Key != Key.Enter ||
            Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
        {
            return;
        }

        e.Handled = true;
        await SendChatMessageAsync();
    }

    private async Task SendChatMessageAsync()
    {
        if (conversationSession is null ||
            chatCoordinator is null ||
            chatCoordinator.IsSending ||
            isClosed)
        {
            return;
        }

        string pendingInput = ChatInput.Text;
        string normalizedInput;
        try
        {
            normalizedInput = conversationSession
                .CreateRequest(pendingInput)
                .UserMessage;
        }
        catch (ArgumentException exception)
        {
            StatusText.Text = exception.Message;
            ChatInput.Focus();
            return;
        }

        Border userCard = AddChatCard(
            "You",
            normalizedInput,
            Color.FromRgb(0x24, 0x3A, 0x50),
            Color.FromRgb(0x40, 0x78, 0xA8));

        ChatInput.Clear();
        DisableChat();
        StatusText.Text = $"Asking {currentSettings.Model}...";
        ProviderStatusText.Text = "Ollama: answering";
        ProviderStatusText.Foreground = Brushes.Gold;

        var cts = new CancellationTokenSource();
        currentChatCts = cts;
        Interlocked.Increment(ref activeOperations);

        try
        {
            ChatTurnResult result = await chatCoordinator.SendAsync(
                normalizedInput,
                cts.Token);

            if (isClosed || cts.IsCancellationRequested)
            {
                return;
            }

            AddChatCard(
                "AI",
                result.AssistantMessage,
                Color.FromRgb(0x30, 0x30, 0x30),
                Color.FromRgb(0x55, 0x55, 0x55));

            if (result.ShowDeletionSafetyReminder)
            {
                AddChatCard(
                    "Verified deletion boundary",
                    result.DeletionSafetySummary,
                    Color.FromRgb(0x3A, 0x34, 0x20),
                    Color.FromRgb(0x9A, 0x82, 0x2E));
            }

            StatusText.Text = "Conversation ready";
            ProviderStatusText.Text = $"Ollama: {currentSettings.Model}";
            ProviderStatusText.Foreground = Brushes.LightGreen;
        }
        catch (OperationCanceledException)
        {
            if (!isClosed)
            {
                ChatHistoryPanel.Children.Remove(userCard);
                ChatInput.Text = pendingInput;
                StatusText.Text = "Question canceled";
            }
        }
        catch (Exception exception) when (
            exception is LlmConnectionException or
            LlmTimeoutException or
            LlmResponseException)
        {
            if (!isClosed)
            {
                ChatHistoryPanel.Children.Remove(userCard);
                ChatInput.Text = pendingInput;
                AddChatCard(
                    "Could not send",
                    exception.Message + " Your question is still in the input box.",
                    Color.FromRgb(0x45, 0x25, 0x25),
                    Color.FromRgb(0xA8, 0x48, 0x48));
                StatusText.Text = "Chat failed — retry when ready";
                ProviderStatusText.Text = "Ollama: chat error";
                ProviderStatusText.Foreground = Brushes.OrangeRed;
            }
        }
        catch (Exception exception)
        {
            if (!isClosed)
            {
                ChatHistoryPanel.Children.Remove(userCard);
                ChatInput.Text = pendingInput;
                AddChatCard(
                    "Could not send",
                    "An unexpected chat error occurred. Your question is still in the input box.",
                    Color.FromRgb(0x45, 0x25, 0x25),
                    Color.FromRgb(0xA8, 0x48, 0x48));
                StatusText.Text = "Chat failed — retry when ready";
                ProviderStatusText.Text = "Ollama: chat error";
                ProviderStatusText.Foreground = Brushes.OrangeRed;
                Debug.WriteLine(exception);
            }
        }
        finally
        {
            cts.Dispose();
            if (ReferenceEquals(currentChatCts, cts))
            {
                currentChatCts = null;
            }

            if (!isClosed && chatCoordinator is not null)
            {
                EnableChat();
                ChatInput.Focus();
            }

            Interlocked.Decrement(ref activeOperations);
            TryDisposeResources();
        }
    }

    private Border AddChatCard(
        string heading,
        string content,
        Color background,
        Color borderColor)
    {
        var body = new StackPanel();
        body.Children.Add(new TextBlock
        {
            Text = heading,
            FontWeight = FontWeights.SemiBold,
            Foreground = Brushes.White,
            Margin = new Thickness(0, 0, 0, 4)
        });
        body.Children.Add(new TextBlock
        {
            Text = content,
            Foreground = new SolidColorBrush(Color.FromRgb(0xE2, 0xE2, 0xE2)),
            TextWrapping = TextWrapping.Wrap
        });

        var card = new Border
        {
            Background = new SolidColorBrush(background),
            BorderBrush = new SolidColorBrush(borderColor),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(3),
            Padding = new Thickness(10),
            Margin = new Thickness(0, 0, 0, 8),
            Child = body
        };

        ChatHistoryPanel.Children.Add(card);
        ConversationScrollViewer.ScrollToEnd();
        return card;
    }

    private async Task<int> LaunchAdjacentSetupAsync(string arguments)
    {
        string? setupExePath = OllamaSetupStatusService.GetAdjacentSetupExePath();
        if (string.IsNullOrEmpty(setupExePath) || !File.Exists(setupExePath))
        {
            ShowSetupMissingState();
            return -1;
        }

        isSetupRunning = true;
        ChangeModelButton.IsEnabled = false;

        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = setupExePath,
                Arguments = arguments,
                UseShellExecute = true
            };

            using var process = Process.Start(startInfo);
            if (process is null)
            {
                ShowSetupMissingState();
                return -1;
            }

            // Setup never stays open during analysis - await exit before proceeding
            await process.WaitForExitAsync();
            return process.ExitCode;
        }
        catch (Exception exception)
        {
            ShowSetupFailure(exception.Message);
            return -1;
        }
        finally
        {
            isSetupRunning = false;
            if (!isClosed)
            {
                ChangeModelButton.IsEnabled = true;
            }
        }
    }

    private void ResetConversationState()
    {
        conversationSession = null;
        chatCoordinator = null;
        DisableChat();
        ChatInput.Clear();

        PurposeText.Text = "Waiting for analysis...";
        RiskText.Text = "Not analyzed";
        RiskText.Foreground = Brushes.Gold;
        RecommendationText.Text = "The local model's recommendation will appear here.";

        // Reset chat history panel to default welcome prompt
        ChatHistoryPanel.Children.Clear();

        var label = new TextBlock
        {
            Text = "Conversation",
            Margin = new Thickness(0, 0, 0, 7),
            Style = (Style)FindResource("SectionLabelStyle")
        };

        var border = new Border
        {
            Background = new SolidColorBrush(Color.FromRgb(0x30, 0x30, 0x30)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0x45, 0x45, 0x45)),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(10)
        };

        var message = new TextBlock
        {
            Text = "Ask what uses this item, why it exists, or how it can be cleaned safely.",
            Foreground = new SolidColorBrush(Color.FromRgb(0xC8, 0xC8, 0xC8)),
            TextWrapping = TextWrapping.Wrap
        };

        border.Child = message;
        ChatHistoryPanel.Children.Add(label);
        ChatHistoryPanel.Children.Add(border);
    }

    private void ShowSetupRequiredState()
    {
        DisableChat();
        StatusText.Text = "Ollama setup required";
        ProviderStatusText.Text = "Ollama: not ready";
        ProviderStatusText.Foreground = Brushes.OrangeRed;

        RecommendationText.Text =
            "Ollama or the configured AI model is not ready.\n\n" +
            "Click 'Change model' to run the setup wizard and configure a local model.";
    }

    private void ShowSetupMissingState()
    {
        DisableChat();
        StatusText.Text = "Setup utility missing";
        ProviderStatusText.Text = "Setup missing";
        ProviderStatusText.Foreground = Brushes.OrangeRed;

        RecommendationText.Text =
            "DiskAssistant.Setup.exe was not found.\n\n" +
            "Ensure DiskAssistant.Setup.exe is placed adjacent to DiskAssistant.";
    }

    private void ShowSetupFailure(string details)
    {
        DisableChat();
        StatusText.Text = "Setup error";
        ProviderStatusText.Text = "Setup error";
        ProviderStatusText.Foreground = Brushes.OrangeRed;

        RecommendationText.Text =
            $"Failed to complete Ollama setup:\n\n{details}\n\n" +
            "Click 'Change model' to try again.";
    }

    private void DisableChat()
    {
        ChatInput.IsEnabled = false;
        SendButton.IsEnabled = false;
    }

    private void EnableChat()
    {
        bool canChat = chatCoordinator is not null &&
            !chatCoordinator.IsSending &&
            !isClosed &&
            !isSetupRunning;
        ChatInput.IsEnabled = canChat;
        SendButton.IsEnabled = canChat;
    }

    private void ShowAnalysisFailure(
        string providerStatus,
        string heading,
        string details)
    {
        StatusText.Text = heading;
        ProviderStatusText.Text = providerStatus;
        ProviderStatusText.Foreground = Brushes.OrangeRed;

        RecommendationText.Text =
            $"{heading}\n\n{details}\n\n" +
            "No deletion guidance was produced.";

        DisableChat();
    }

    private static string FormatImportance(string importance)
    {
        if (string.IsNullOrWhiteSpace(importance))
        {
            return "Unknown";
        }

        string normalized = importance.Trim().ToLowerInvariant();

        return normalized switch
        {
            "high" => "High",
            "medium" => "Medium",
            "low" => "Low",
            _ => "Unknown"
        };
    }

    private void DisplayExplanation(FileExplanation explanation)
    {
        PurposeText.Text =
            $"{explanation.Summary}\n\n{explanation.Purpose}";

        RiskText.Text = FormatImportance(explanation.Importance);
        RiskText.Foreground = Brushes.White;

        string evidence = explanation.Evidence.Count > 0
            ? string.Join("\n", explanation.Evidence.Select(item => $"• {item}"))
            : "No additional evidence was provided.";

        RecommendationText.Text =
            $"Likely created by:\n{explanation.LikelyCreatedBy}\n\n" +
            $"Can be opened by:\n{explanation.OpenedBy}\n\n" +
            $"Currently required by:\n{explanation.CurrentlyRequiredBy}\n\n" +
            $"Deletion guidance: {FormatConclusion(explanation.DeletionGuidance.Conclusion)}\n" +
            $"Target: {FormatTarget(explanation.DeletionGuidance.Target)}\n" +
            $"{explanation.DeletionGuidance.Explanation}\n\n" +
            $"Recommended action:\n{explanation.DeletionGuidance.RecommendedAction}\n\n" +
            $"Possible effects:\n{FormatList(explanation.DeletionGuidance.PossibleEffects)}\n\n" +
            $"Evidence:\n{evidence}\n\n" +
            $"Uncertainty:\n{explanation.Uncertainty}";
    }

    private static string FormatConclusion(
        DeletionConclusion conclusion)
    {
        return conclusion switch
        {
            DeletionConclusion.DoNotDelete =>
                "Do not delete",
            DeletionConclusion.UseOfficialCleanupMethod =>
                "Use the official cleanup method",
            DeletionConclusion.CanClearContents =>
                "Folder contents may be cleared",
            DeletionConclusion.CanDeleteSelectedItem =>
                "Selected item may be deleted",
            _ => "Insufficient evidence — verify before deleting"
        };
    }

    private static string FormatTarget(DeletionTarget target)
    {
        return target switch
        {
            DeletionTarget.SelectedFile => "The selected file",
            DeletionTarget.SelectedFolder => "The selected folder itself",
            DeletionTarget.FolderContentsOnly =>
                "Items inside the folder only; keep the selected folder",
            DeletionTarget.OfficialCleanupTool =>
                "Use an official cleanup or uninstall tool",
            _ => "No deletion target recommended"
        };
    }

    private static string FormatList(IReadOnlyList<string> items)
    {
        return items.Count > 0
            ? string.Join("\n", items.Select(item => $"• {item}"))
            : "None provided.";
    }

    private void DisplayMetadata(FileSystemItemMetadata metadata)
    {
        string itemType = metadata.IsDirectory ? "Folder" : "File";
        string extension = string.IsNullOrEmpty(metadata.Extension)
            ? "None"
            : metadata.Extension;
        string size = metadata.LogicalSize is long bytes
            ? FormatBytes(bytes)
            : "Provided by WinDirStat in the next integration step";

        PurposeText.Text =
            $"Type: {itemType}\n" +
            $"Name: {metadata.Name}\n" +
            $"Extension: {extension}\n" +
            $"Logical size: {size}";

        RiskText.Text = metadata.CloudState switch
        {
            CloudFileState.Local => "Stored locally",
            CloudFileState.Offline => "Offline cloud item",
            CloudFileState.RecallOnOpen => "Downloads when opened",
            CloudFileState.RecallOnDataAccess => "Downloads when accessed",
            _ => "Cloud state unknown"
        };
        RiskText.Foreground = metadata.CloudState == CloudFileState.Local
            ? Brushes.LightGreen
            : Brushes.Orange;

        RecommendationText.Text =
            $"Attributes: {metadata.Attributes}\n" +
            $"Created: {metadata.CreatedUtc.ToLocalTime():g}\n" +
            $"Last modified: {metadata.LastModifiedUtc.ToLocalTime():g}\n\n" +
            "Metadata collected successfully. AI analysis is not connected yet.";

        StatusText.Text = "Metadata ready";
        ProviderStatusText.Text = "Ollama: not connected";
    }

    private void ShowError(string message)
    {
        PurposeText.Text = "Metadata unavailable";
        RiskText.Text = "Error";
        RiskText.Foreground = Brushes.OrangeRed;
        RecommendationText.Text = message;
        StatusText.Text = "Unable to inspect selected item";
    }

    private static string FormatBytes(long bytes)
    {
        string[] units = ["bytes", "KiB", "MiB", "GiB", "TiB"];
        double value = bytes;
        int unitIndex = 0;

        while (value >= 1024 && unitIndex < units.Length - 1)
        {
            value /= 1024;
            unitIndex++;
        }

        return string.Format(
            CultureInfo.CurrentCulture,
            "{0:0.##} {1}", value, units[unitIndex]);
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        IntPtr windowHandle = new WindowInteropHelper(this).Handle;
        int darkModeEnabled = 1;

        int result = DwmSetWindowAttribute(
            windowHandle,
            DwmUseImmersiveDarkMode,
            ref darkModeEnabled,
            sizeof(int));

        if (result != 0)
        {
            DwmSetWindowAttribute(
                windowHandle,
                DwmUseImmersiveDarkModeBefore20H1,
                ref darkModeEnabled,
                sizeof(int));
        }

        int black = 0x00000000;
        int white = 0x00FFFFFF;
        int darkBorder = 0x002E2E2E;

        DwmSetWindowAttribute(windowHandle, DwmCaptionColor, ref black, sizeof(int));
        DwmSetWindowAttribute(windowHandle, DwmTextColor, ref white, sizeof(int));
        DwmSetWindowAttribute(windowHandle, DwmBorderColor, ref darkBorder, sizeof(int));
    }

    protected override void OnClosed(EventArgs e)
    {
        isClosed = true;
        CancelOngoingAnalysis();
        CancelOngoingChat();
        ILlmProvider? providerToRelease = llmProvider;
        llmProvider = null;
        if (providerToRelease is not null)
        {
            _ = ReleaseAndDisposeProviderAsync(providerToRelease);
        }
        TryDisposeResources();
        base.OnClosed(e);
    }

    private static async Task ReleaseAndDisposeProviderAsync(
        ILlmProvider provider)
    {
        try
        {
            using var releaseTimeout = new CancellationTokenSource(
                TimeSpan.FromSeconds(2));
            await provider.ReleaseModelAsync(releaseTimeout.Token);
        }
        finally
        {
            if (provider is IDisposable disposableProvider)
            {
                disposableProvider.Dispose();
            }
        }
    }

    private void TryDisposeResources()
    {
        if (!isClosed || Volatile.Read(ref activeOperations) != 0)
        {
            return;
        }

        lock (disposeLock)
        {
            if (isDisposed || Volatile.Read(ref activeOperations) != 0)
            {
                return;
            }

            setupStatusService.Dispose();
            analysisGate.Dispose();
            isDisposed = true;
        }
    }
}
