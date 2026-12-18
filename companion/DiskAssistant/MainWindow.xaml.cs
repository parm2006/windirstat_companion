using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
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
    private sealed class AuditSelectableEntry
    {
        public required AuditClassifiedItem Classified { get; init; }
        public required ProposedFileAction ProposedAction { get; init; }
        public CheckBox? CheckBox { get; set; }
        public TextBlock? StatusBadge { get; set; }
        public bool IsCleaned { get; set; }
    }

    private ILlmProvider? llmProvider;
    private AppSettings? activeProviderSettings;
    private LaunchOptions? launchOptions;
    private FileSystemItemMetadata? selectedMetadata;
    private KnownPathMatch? knownPathMatch;
    private WindowsEnrichedFacts? enrichedFacts;
    private SafeActionDescriptor currentSafeAction = new(SafeActionKind.None, string.Empty, string.Empty);
    private ProposedFileAction? pendingProposedAction;
    private DriveAuditReport? driveAuditReport;
    private DriveAuditReport? liveScanReport;
    private readonly List<AuditSelectableEntry> auditCleanEntries = [];

    private readonly AppSettingsStore settingsStore = new();
    private readonly ChatHistoryStore historyStore = new();
    private readonly OllamaSetupStatusService setupStatusService = new();
    private readonly AgentToolRegistry agentToolRegistry = new();
    private AppSettings currentSettings = new();

    private readonly SemaphoreSlim analysisGate = new(1, 1);
    private CancellationTokenSource? currentAnalysisCts;
    private CancellationTokenSource? currentChatCts;
    private ConversationSession? conversationSession;
    private ChatCoordinator? chatCoordinator;
    private AgentLoopCoordinator? agentCoordinator;
    private SidePanelDockController? dockController;
    private IntPtr lastOwnerHwnd;
    private TaskCompletionSource<bool>? pendingApprovalTcs;
    private string activeSessionId = Guid.NewGuid().ToString("N");
    private DateTime activeSessionCreatedUtc = DateTime.UtcNow;
    private ulong sessionFreedBytes;

    private bool isSetupRunning;
    private bool hasSavedApiKey;
    private int activeOperations;
    private bool isClosed;
    private bool autoScrollPinned = true;
    private bool suppressAutoRunToggleEvent;
    private bool suppressDockToggleEvent;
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
        InitializeSettingsPresets();

        try
        {
            launchOptions = new LaunchContextLoader().LoadLaunchOptions(
                Environment.GetCommandLineArgs());

            ApplyLaunchOptionsToUi(launchOptions, isInitialLaunch: true);
            Loaded += MainWindow_Loaded;
        }
        catch (Exception exception)
        {
            ShowFatalLaunchError(exception.Message);
        }
    }

    private void InitializeSettingsPresets()
    {
        SettingsPresetComboBox.ItemsSource = ProviderPreset.All;
        SettingsPresetComboBox.SelectedIndex = 0;
    }

    public async Task HandleIncomingLaunchArgumentsAsync(string[] arguments)
    {
        if (isClosed)
        {
            return;
        }

        try
        {
            LaunchOptions incoming = new LaunchContextLoader().LoadLaunchOptions(arguments);

            if (incoming.OwnerHwnd is long incomingOwner && incomingOwner > 0)
            {
                lastOwnerHwnd = new IntPtr(incomingOwner);
            }

            if (incoming.Mode == LaunchMode.ScanSync && incoming.AuditContext is not null)
            {
                ApplySilentScanSync(incoming.AuditContext);
                return;
            }

            if (incoming.Mode == LaunchMode.SelectSync && incoming.ItemMetadata is not null)
            {
                ApplySilentSelectSync(incoming.ItemMetadata);
                return;
            }

            launchOptions = incoming;

            if (WindowState == WindowState.Minimized)
            {
                WindowState = WindowState.Normal;
            }

            if (lastOwnerHwnd != IntPtr.Zero && DockButton.IsChecked == true)
            {
                EnsureDockedToOwner();
            }
            else if (PinButton.IsChecked != true)
            {
                ApplyCursorAnchoringIfRequested();
            }

            Show();
            if (incoming.FocusWindow)
            {
                Activate();
            }

            // If --sidepanel was triggered when already alive, just show/focus without wiping active chat.
            if (incoming.Mode == LaunchMode.SidePanel && conversationSession is not null)
            {
                CloseAuxiliaryViews();
                return;
            }

            CancelOngoingAnalysis();
            CancelOngoingChat();
            CloseAuxiliaryViews();

            ApplyLaunchOptionsToUi(incoming, isInitialLaunch: false);

            if (incoming.Mode == LaunchMode.DriveAudit)
            {
                StatusText.Text = "Drive audit ready · Verify before deleting";
                return;
            }

            if (incoming.IsStandaloneGeneralMode || incoming.Mode == LaunchMode.SidePanel)
            {
                await InitializeStandaloneAgentAsync();
                return;
            }

            await RunActiveAnalysisPipelineAsync();
        }
        catch (Exception exception)
        {
            ShowActionFeedback($"Could not inspect selection: {exception.Message}");
        }
    }

    private void ApplySilentScanSync(WinDirStatAuditContext context)
    {
        liveScanReport = DriveAuditAnalyzer.Analyze(context);
        if (lastOwnerHwnd != IntPtr.Zero && DockButton.IsChecked == true && dockController?.IsDocked != true)
        {
            EnsureDockedToOwner();
        }

        string rootLabel = string.IsNullOrWhiteSpace(context.RootName) ? context.RootPath : context.RootName;
        string summary =
            $"Scan synced: {rootLabel} · {FormatBytes((long)context.TotalPhysicalSize)} · " +
            $"{FormatBytes((long)liveScanReport.EstimatedRecoverableBytes)} safe to clean";
        WelcomeScanStatusText.Text = summary;
        if (agentCoordinator?.IsRunning != true)
        {
            StatusText.Text = summary;
        }
    }

    private void ApplySilentSelectSync(FileSystemItemMetadata metadata)
    {
        selectedMetadata = metadata;
        knownPathMatch = KnownPathKnowledgeBase.TryMatch(metadata);
        enrichedFacts = WindowsMetadataEnricher.TryCollect(metadata);

        DisplayInitialMetadata(metadata, knownPathMatch, enrichedFacts);

        FileExplanation syncExplanation = knownPathMatch is not null
            ? KnownPathKnowledgeBase.BuildExplanation(knownPathMatch, metadata, enrichedFacts)
            : BuildDeterministicSelectionFallback(metadata);

        DisplayExplanation(syncExplanation);

        if (agentCoordinator?.IsRunning != true)
        {
            BindSessionExplanation(metadata, syncExplanation);
        }

        UpdateQuickChipsState();
    }

    private static FileExplanation BuildDeterministicSelectionFallback(FileSystemItemMetadata metadata) =>
        new(
            string.IsNullOrWhiteSpace(metadata.Name) ? metadata.FullPath : metadata.Name,
            metadata.IsDirectory ? "Selected folder in WinDirStat" : "Selected file in WinDirStat",
            "medium",
            "Windows / Installed software",
            "User or application",
            "Check contents before removing",
            [],
            "Live selection synced from WinDirStat. Ask the agent to inspect or explain.",
            ExplanationResponseHelper.BuildVerifiedGuidance(
                metadata,
                new DeletionGuidance(
                    DeletionLevel.NoDeletionRecommended,
                    DeletionConclusion.InsufficientEvidence,
                    DeletionTarget.None,
                    "Verify contents before deleting.",
                    "Ask the agent to inspect or clean safely.",
                    [],
                    [],
                    [])));

    private void ApplyLaunchOptionsToUi(LaunchOptions options, bool isInitialLaunch)
    {
        ConfirmExecuteBanner.Visibility = Visibility.Collapsed;
        ActionFeedbackBanner.Visibility = Visibility.Collapsed;

        if (options.Mode == LaunchMode.DriveAudit && options.AuditContext is not null)
        {
            InitializeAuditMode(options.AuditContext);
            return;
        }

        if (options.ItemMetadata is null)
        {
            return;
        }

        AuditView.Visibility = Visibility.Collapsed;
        HistoryView.Visibility = Visibility.Collapsed;
        SettingsView.Visibility = Visibility.Collapsed;
        SingleItemView.Visibility = Visibility.Visible;

        selectedMetadata = options.ItemMetadata;
        knownPathMatch = KnownPathKnowledgeBase.TryMatch(selectedMetadata);
        enrichedFacts = WindowsMetadataEnricher.TryCollect(selectedMetadata);

        DisplayInitialMetadata(selectedMetadata, knownPathMatch, enrichedFacts);
        UpdateQuickChipsState();

        if (!isInitialLaunch && conversationSession is not null)
        {
            AddFocusSwitchDivider(selectedMetadata.FullPath);
        }
    }

    private void InitializeAuditMode(WinDirStatAuditContext context)
    {
        SingleItemView.Visibility = Visibility.Collapsed;
        HistoryView.Visibility = Visibility.Collapsed;
        SettingsView.Visibility = Visibility.Collapsed;
        AuditView.Visibility = Visibility.Visible;

        driveAuditReport = DriveAuditAnalyzer.Analyze(context);
        liveScanReport = driveAuditReport;
        ItemTitleText.Text = string.IsNullOrWhiteSpace(context.RootName) ? "Drive Audit" : $"Audit · {context.RootName}";
        ItemBadgeText.Text = $"{context.TopItems.Count} items";
        ItemBadgeBorder.Visibility = Visibility.Visible;
        ItemStatsText.Text =
            $"{FormatBytes((long)context.TotalPhysicalSize)} · {context.TotalFiles:N0} files · {context.TotalFolders:N0} folders";

        AuditRecoverableText.Text = $"Estimated recoverable: {FormatBytes((long)driveAuditReport.EstimatedRecoverableBytes)}";
        AuditSubtitleText.Text =
            $"{driveAuditReport.SafeToClean.Count} safe to clean · " +
            $"{driveAuditReport.OfficialTool.Count} official tools · " +
            $"{driveAuditReport.Protected.Count} protected";

        AuditConfirmBanner.Visibility = Visibility.Collapsed;
        AuditAiSummaryCard.Visibility = Visibility.Collapsed;
        AuditAgentThreadPanel.Children.Clear();
        AuditAgentThreadPanel.Visibility = Visibility.Collapsed;
        RenderAuditItems(driveAuditReport);
    }

    private void RenderAuditItems(DriveAuditReport report)
    {
        AuditItemsPanel.Children.Clear();
        auditCleanEntries.Clear();

        AddAuditGroup("Safe to Clean / Rebuild", report.SafeToClean, Color.FromRgb(0x3F, 0xB9, 0x50), selectable: true);
        AddAuditGroup("Use Official Cleanup / Uninstaller", report.OfficialTool, Color.FromRgb(0x58, 0xA6, 0xFF), selectable: false);
        AddAuditGroup("Protected System Items", report.Protected, Color.FromRgb(0xF8, 0x51, 0x49), selectable: false);
        AddAuditGroup("Needs Review", report.NeedsReview, Color.FromRgb(0xD2, 0x99, 0x22), selectable: false);

        UpdateAuditBatchBar();
    }

    private void AddAuditGroup(
        string heading,
        IReadOnlyList<AuditClassifiedItem> items,
        Color accentColor,
        bool selectable)
    {
        if (items.Count == 0)
        {
            return;
        }

        AuditItemsPanel.Children.Add(new TextBlock
        {
            Text = $"{heading} ({items.Count})",
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(Color.FromRgb(0xB4, 0xB4, 0xBC)),
            Margin = new Thickness(0, 6, 0, 6)
        });

        foreach (AuditClassifiedItem entry in items)
        {
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(3) });
            if (selectable)
            {
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            }
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var bar = new Border
            {
                Background = new SolidColorBrush(accentColor),
                CornerRadius = new CornerRadius(3, 0, 0, 3)
            };
            Grid.SetColumn(bar, 0);
            grid.Children.Add(bar);

            int textCol = 1;
            AuditSelectableEntry? selectableEntry = null;
            if (selectable)
            {
                bool isDir = entry.Item.ItemType != WinDirStatItemType.File;
                KnownPathMatch? match = KnownPathKnowledgeBase.TryMatchPath(entry.Item.FullPath, isDir);
                FileActionKind kind = match?.Target == DeletionTarget.FolderContentsOnly
                    ? FileActionKind.ClearFolderContents
                    : FileActionKind.MoveToRecycleBin;

                var proposed = new ProposedFileAction(
                    Id: $"audit-{auditCleanEntries.Count}",
                    Kind: kind,
                    Title: kind == FileActionKind.ClearFolderContents ? "Clear contents" : "Move to Recycle Bin",
                    Description: entry.Summary,
                    TargetPathOrCommandId: entry.Item.FullPath,
                    EstimatedBytes: entry.Item.PhysicalSize,
                    IsUndoableViaRecycleBin: true);

                bool canSelect = !SafeFileActionExecutor.IsProtectedPath(entry.Item.FullPath);
                var checkBox = new CheckBox
                {
                    IsChecked = canSelect,
                    IsEnabled = canSelect,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(9, 0, 2, 0)
                };
                checkBox.Checked += (_, _) => UpdateAuditBatchBar();
                checkBox.Unchecked += (_, _) => UpdateAuditBatchBar();
                Grid.SetColumn(checkBox, 1);
                grid.Children.Add(checkBox);

                selectableEntry = new AuditSelectableEntry
                {
                    Classified = entry,
                    ProposedAction = proposed,
                    CheckBox = checkBox
                };
                auditCleanEntries.Add(selectableEntry);
                textCol = 2;
            }

            var left = new StackPanel { Margin = new Thickness(10, 8, 8, 8) };
            var titleRow = new StackPanel { Orientation = Orientation.Horizontal };
            titleRow.Children.Add(new TextBlock
            {
                Text = $"{entry.Item.Name}  ·  {FormatBytes((long)entry.Item.PhysicalSize)}",
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Color.FromRgb(0xEC, 0xEC, 0xEF)),
                TextTrimming = TextTrimming.CharacterEllipsis
            });

            if (selectableEntry is not null)
            {
                var statusBadge = new TextBlock
                {
                    FontFamily = new FontFamily("Cascadia Mono, Consolas, Courier New"),
                    FontSize = 10.5,
                    Foreground = new SolidColorBrush(Color.FromRgb(0x4A, 0xE0, 0x6E)),
                    Margin = new Thickness(8, 1, 0, 0),
                    Visibility = Visibility.Collapsed
                };
                selectableEntry.StatusBadge = statusBadge;
                titleRow.Children.Add(statusBadge);
            }

            left.Children.Add(titleRow);
            left.Children.Add(new TextBlock
            {
                Text = entry.Item.FullPath,
                FontFamily = new FontFamily("Cascadia Mono, Consolas, Courier New"),
                FontSize = 10.5,
                Foreground = new SolidColorBrush(Color.FromRgb(0x6E, 0x6E, 0x77)),
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(0, 1, 0, 2)
            });
            left.Children.Add(new TextBlock
            {
                Text = entry.Summary,
                FontSize = 11,
                Foreground = new SolidColorBrush(Color.FromRgb(0x9B, 0x9B, 0xA3)),
                TextWrapping = TextWrapping.Wrap
            });

            Grid.SetColumn(left, textCol);
            grid.Children.Add(left);

            if (entry.SafeAction.Kind != SafeActionKind.None)
            {
                var actionBtn = new Button
                {
                    Content = entry.SafeAction.Label,
                    Style = (Style)FindResource("SubtleButtonStyle"),
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 0, 10, 0),
                    Tag = entry.SafeAction
                };
                actionBtn.Click += (_, _) => ExecuteSafeDescriptor(entry.SafeAction);
                Grid.SetColumn(actionBtn, textCol + 1);
                grid.Children.Add(actionBtn);
            }

            var card = new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(0x20, 0x20, 0x24)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(0x2A, 0x2A, 0x30)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(0),
                Margin = new Thickness(0, 0, 0, 6),
                Child = grid
            };
            AuditItemsPanel.Children.Add(card);
        }
    }

    private void UpdateAuditBatchBar()
    {
        List<AuditSelectableEntry> checkedItems = auditCleanEntries
            .Where(e => !e.IsCleaned && e.CheckBox?.IsChecked == true)
            .ToList();

        if (auditCleanEntries.Count == 0)
        {
            AuditBatchBar.Visibility = Visibility.Collapsed;
            return;
        }

        AuditBatchBar.Visibility = Visibility.Visible;
        ulong totalBytes = 0;
        foreach (AuditSelectableEntry item in checkedItems)
        {
            totalBytes += item.Classified.Item.PhysicalSize;
        }

        AuditCleanSelectedButton.IsEnabled = checkedItems.Count > 0;
        AuditCleanSelectedButton.Content = checkedItems.Count > 0
            ? $"Clean {checkedItems.Count} Selected ({FormatBytes((long)totalBytes)} → Recycle Bin)"
            : "Select items above to clean";
    }

    private void AuditCleanSelectedButton_Click(object sender, RoutedEventArgs e)
    {
        List<AuditSelectableEntry> selected = auditCleanEntries
            .Where(entry => !entry.IsCleaned && entry.CheckBox?.IsChecked == true)
            .ToList();

        if (selected.Count == 0)
        {
            return;
        }

        ulong totalBytes = 0;
        foreach (AuditSelectableEntry entry in selected)
        {
            totalBytes += entry.Classified.Item.PhysicalSize;
        }

        AuditConfirmTitleText.Text = $"Clean {selected.Count} selected item(s)?";
        AuditConfirmDetailText.Text =
            $"Estimated {FormatBytes((long)totalBytes)}. Items move to the Windows Recycle Bin; locked files in use will be skipped.";
        AuditConfirmBanner.Visibility = Visibility.Visible;
    }

    private void AuditConfirmCancelButton_Click(object sender, RoutedEventArgs e) =>
        AuditConfirmBanner.Visibility = Visibility.Collapsed;

    private async void AuditConfirmRunButton_Click(object sender, RoutedEventArgs e)
    {
        List<AuditSelectableEntry> selected = auditCleanEntries
            .Where(entry => !entry.IsCleaned && entry.CheckBox?.IsChecked == true)
            .ToList();

        if (selected.Count == 0)
        {
            AuditConfirmBanner.Visibility = Visibility.Collapsed;
            return;
        }

        AuditConfirmRunButton.IsEnabled = false;
        AuditCleanSelectedButton.IsEnabled = false;
        ulong totalFreed = 0;
        int cleanedCount = 0;
        int skippedCount = 0;

        try
        {
            foreach (AuditSelectableEntry entry in selected)
            {
                StatusText.Text = $"Cleaning {entry.Classified.Item.Name}...";
                FileActionExecutionResult result = await SafeFileActionExecutor.ExecuteAsync(entry.ProposedAction);

                if (result.Success)
                {
                    cleanedCount++;
                    totalFreed += result.FreedBytes;
                    skippedCount += result.ItemsSkipped;
                    entry.IsCleaned = true;
                    if (entry.CheckBox is not null)
                    {
                        entry.CheckBox.IsChecked = false;
                        entry.CheckBox.IsEnabled = false;
                    }
                    if (entry.StatusBadge is not null)
                    {
                        entry.StatusBadge.Text = result.FreedBytes > 0
                            ? $"Cleaned · {FormatBytes((long)result.FreedBytes)}"
                            : "Cleaned";
                        entry.StatusBadge.Visibility = Visibility.Visible;
                    }
                }
            }

            AddSessionFreedBytes(totalFreed);
            AuditConfirmBanner.Visibility = Visibility.Collapsed;
            UpdateAuditBatchBar();
            StatusText.Text = $"Cleaned {cleanedCount} item(s), freed {FormatBytes((long)totalFreed)}" +
                              (skippedCount > 0 ? $" ({skippedCount} locked skipped)" : string.Empty);
        }
        finally
        {
            AuditConfirmRunButton.IsEnabled = true;
        }
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        if (launchOptions?.OwnerHwnd is long ownerHwnd && ownerHwnd > 0)
        {
            lastOwnerHwnd = new IntPtr(ownerHwnd);
        }

        if (lastOwnerHwnd != IntPtr.Zero && DockButton.IsChecked == true)
        {
            EnsureDockedToOwner();
        }
        else
        {
            suppressDockToggleEvent = true;
            DockButton.IsChecked = false;
            suppressDockToggleEvent = false;
            ApplyCursorAnchoringIfRequested();
        }

        if (isClosed)
        {
            return;
        }

        currentSettings = settingsStore.Load();
        SyncAutoRunToggleUi(currentSettings.AutoRunAgentActions);
        UpdateProviderPill(currentSettings);
        PopulateSettingsUi(currentSettings);

        if (launchOptions?.Mode == LaunchMode.DriveAudit)
        {
            StatusText.Text = "Drive audit ready · Verify before deleting";
            return;
        }

        if (selectedMetadata is null)
        {
            return;
        }

        if (launchOptions?.IsStandaloneGeneralMode == true || launchOptions?.Mode == LaunchMode.SidePanel)
        {
            await InitializeStandaloneAgentAsync();
            return;
        }

        await RunActiveAnalysisPipelineAsync();
    }

    private void EnsureDockedToOwner()
    {
        if (lastOwnerHwnd == IntPtr.Zero)
        {
            return;
        }

        if (dockController is null)
        {
            dockController = new SidePanelDockController(this);
            dockController.OwnerClosed += () =>
            {
                if (!isClosed)
                {
                    Dispatcher.BeginInvoke(() =>
                    {
                        if (!isClosed)
                        {
                            Close();
                        }
                    });
                }
            };
        }

        if (!dockController.Attach(lastOwnerHwnd))
        {
            suppressDockToggleEvent = true;
            DockButton.IsChecked = false;
            suppressDockToggleEvent = false;
            ApplyCursorAnchoringIfRequested();
        }
    }

    private void DockButton_Changed(object sender, RoutedEventArgs e)
    {
        if (suppressDockToggleEvent || !IsLoaded)
        {
            return;
        }

        if (DockButton.IsChecked == true)
        {
            if (lastOwnerHwnd != IntPtr.Zero)
            {
                EnsureDockedToOwner();
            }
            else
            {
                suppressDockToggleEvent = true;
                DockButton.IsChecked = false;
                suppressDockToggleEvent = false;
                ShowActionFeedback("Launch from WinDirStat (Ctrl+Space) to dock side-by-side.");
            }
        }
        else
        {
            dockController?.UndockAndRestoreOwner();
        }
    }

    private void MainWindow_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (IsLoaded && dockController?.IsDocked == true)
        {
            dockController.UpdatePanelWidthFromUser(ActualWidth);
        }
    }

    private async Task InitializeStandaloneAgentAsync()
    {
        if (selectedMetadata is null || isClosed)
        {
            return;
        }

        FileExplanation generalExplanation = new(
            "General Disk & System Agent",
            "Inspect drives, find duplicates or bloat, clean to Recycle Bin, and run PowerShell tasks.",
            "medium",
            "Windows",
            "Windows",
            "Active drive",
            [],
            "Standing by in general agent mode.",
            new DeletionGuidance(
                DeletionLevel.NoDeletionRecommended,
                DeletionConclusion.InsufficientEvidence,
                DeletionTarget.None,
                "Verify before deleting.",
                "Ask the agent to inspect a folder or run a drive check.",
                [],
                [],
                []));

        DisplayExplanation(generalExplanation);
        BindSessionExplanation(selectedMetadata, generalExplanation);
        UpdateQuickChipsState();

        if (currentSettings.IsCloudProvider && !currentSettings.CloudConsentGiven)
        {
            ConsentTitleText.Text = $"Send scrubbed metadata to {GetShortProviderName(currentSettings)}?";
            ConsentBanner.Visibility = Visibility.Visible;
            StatusText.Text = "Confirm cloud privacy banner or switch to Local Ollama";
            DisableChat();
            return;
        }

        StatusText.Text = "Agent ready · Ask anything or click items in WinDirStat";
        await InitializeProviderForFollowUpOrCloudAsync(runInitialLlmAnalysis: false);
    }

    private void ApplyCursorAnchoringIfRequested()
    {
        if (launchOptions?.CursorPhysicalX is not int cursorX ||
            launchOptions.CursorPhysicalY is not int cursorY)
        {
            return;
        }

        PresentationSource? source = PresentationSource.FromVisual(this);
        double scaleX = source?.CompositionTarget?.TransformToDevice.M11 ?? 1.0;
        double scaleY = source?.CompositionTarget?.TransformToDevice.M22 ?? 1.0;
        if (scaleX <= 0) scaleX = 1.0;
        if (scaleY <= 0) scaleY = 1.0;

        if (!WindowPlacementHelper.TryGetMonitorWorkAreaForPhysicalPoint(
                cursorX,
                cursorY,
                scaleX,
                scaleY,
                out double workLeft,
                out double workTop,
                out double workWidth,
                out double workHeight))
        {
            workLeft = SystemParameters.WorkArea.Left;
            workTop = SystemParameters.WorkArea.Top;
            workWidth = SystemParameters.WorkArea.Width;
            workHeight = SystemParameters.WorkArea.Height;
        }

        double cursorDipX = cursorX / scaleX;
        double cursorDipY = cursorY / scaleY;
        double winW = ActualWidth > 0 ? ActualWidth : Width;
        double winH = ActualHeight > 0 ? ActualHeight : Height;

        WindowPoint pos = WindowPlacementHelper.ComputeAnchoredPosition(
            cursorDipX,
            cursorDipY,
            winW,
            winH,
            workLeft,
            workTop,
            workWidth,
            workHeight);

        WindowStartupLocation = WindowStartupLocation.Manual;
        Left = pos.Left;
        Top = pos.Top;
    }

    private async Task RunActiveAnalysisPipelineAsync()
    {
        if (selectedMetadata is null || isClosed)
        {
            return;
        }

        // Fast path: verified local KB match answers instantly at 0ms.
        if (knownPathMatch is not null && knownPathMatch.BypassLlm)
        {
            FileExplanation kbExplanation = KnownPathKnowledgeBase.BuildExplanation(
                knownPathMatch,
                selectedMetadata,
                enrichedFacts);
            DisplayExplanation(kbExplanation);
            BindSessionExplanation(selectedMetadata, kbExplanation);
            UpdateQuickChipsState();
            StatusText.Text = "Matched local knowledge base · Verify before deleting";

            await InitializeProviderForFollowUpOrCloudAsync(runInitialLlmAnalysis: false);
            return;
        }

        if (currentSettings.IsCloudProvider && !currentSettings.CloudConsentGiven)
        {
            ConsentTitleText.Text = $"Send scrubbed metadata to {GetShortProviderName(currentSettings)}?";
            ConsentBanner.Visibility = Visibility.Visible;
            VerdictTitleText.Text = "Awaiting cloud privacy confirmation";
            VerdictTargetText.Text = "Choose Allow Cloud Queries or Stay Local (Ollama)";
            SummaryText.Text = "Cloud queries send scrubbed path/size metadata only (never file contents).";
            DisableChat();
            return;
        }

        await InitializeProviderForFollowUpOrCloudAsync(runInitialLlmAnalysis: true);
    }

    private async Task InitializeProviderForFollowUpOrCloudAsync(bool runInitialLlmAnalysis)
    {
        if (selectedMetadata is null || isClosed)
        {
            return;
        }

        Interlocked.Increment(ref activeOperations);
        try
        {
            bool providerAlreadyWarm = llmProvider is not null && activeProviderSettings == currentSettings;

            if (!providerAlreadyWarm)
            {
                if (currentSettings.ProviderType == LlmProviderType.Ollama)
                {
                    OllamaReadinessStatus readiness = await setupStatusService.CheckReadinessAsync(
                        currentSettings.Model,
                        currentSettings.Endpoint);

                    if (isClosed) return;

                    if (!readiness.IsServerReachable || !readiness.IsModelInstalled)
                    {
                        if (!runInitialLlmAnalysis)
                        {
                            DisableChat();
                            StatusText.Text = !readiness.IsServerReachable
                                ? "Ollama not running · Open Settings to connect Ollama or use Cloud API"
                                : $"Model '{currentSettings.Model}' missing · Open Settings to pick/pull model";
                            return;
                        }

                        StatusText.Text = "Ollama setup required";
                        int exitCode = await LaunchAdjacentSetupAsync("--ensure");
                        if (isClosed) return;

                        if (exitCode == 0)
                        {
                            currentSettings = settingsStore.Load();
                            UpdateProviderPill(currentSettings);
                            var recheck = await setupStatusService.CheckReadinessAsync(
                                currentSettings.Model,
                                currentSettings.Endpoint);
                            if (isClosed) return;

                            if (!recheck.IsServerReachable || !recheck.IsModelInstalled)
                            {
                                ShowSetupRequiredState();
                                return;
                            }
                        }
                        else
                        {
                            ShowSetupRequiredState();
                            return;
                        }
                    }
                }
                else
                {
                    string? apiKey = DpapiSecretProtector.Unprotect(currentSettings.EncryptedApiKey);
                    if (string.IsNullOrWhiteSpace(apiKey) &&
                        !TryIsLoopbackEndpoint(currentSettings.Endpoint))
                    {
                        if (runInitialLlmAnalysis)
                        {
                            ShowAnalysisFailure(
                                "API key missing",
                                $"Add your {GetShortProviderName(currentSettings)} API key in Settings to analyze unknown items.");
                        }
                        return;
                    }
                }

                await ReplaceProviderAsync(currentSettings);
            }

            if (runInitialLlmAnalysis)
            {
                await StartAnalysisAsync();
            }
            else if (llmProvider is not null && conversationSession is not null)
            {
                BindCoordinators(conversationSession, llmProvider);
                EnableChat();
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
        activeProviderSettings = null;

        if (previousProvider is not null)
        {
            using var releaseTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await previousProvider.ReleaseModelAsync(releaseTimeout.Token);
            if (previousProvider is IDisposable disposableProvider)
            {
                disposableProvider.Dispose();
            }
        }

        llmProvider = LlmProviderFactory.Create(settings);
        activeProviderSettings = settings;
    }

    private async Task StartAnalysisAsync()
    {
        if (selectedMetadata is null || llmProvider is null || isClosed)
        {
            return;
        }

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

            StatusText.Text = $"Analyzing with {currentSettings.Model}...";
            DisableChat();

            FileExplanation explanation = await llmProvider.ExplainAsync(selectedMetadata, cts.Token);
            if (isClosed || cts.IsCancellationRequested)
            {
                return;
            }

            DisplayExplanation(explanation);
            UpdateScrubbedPayloadView();
            BindSessionExplanation(selectedMetadata, explanation);
            UpdateQuickChipsState();

            BindCoordinators(conversationSession!, llmProvider);
            SaveCurrentSessionToHistory();

            StatusText.Text = "Agent ready · Verify before deleting";
            EnableChat();
        }
        catch (OperationCanceledException)
        {
            if (!isClosed)
            {
                StatusText.Text = "Analysis canceled";
            }
        }
        catch (ObjectDisposedException) when (isClosed)
        {
        }
        catch (Exception exception) when (
            exception is LlmConnectionException or LlmTimeoutException or LlmResponseException)
        {
            if (!isClosed)
            {
                ShowAnalysisFailure("Analysis error", exception.Message);
            }
        }
        catch (Exception exception)
        {
            if (!isClosed)
            {
                ShowAnalysisFailure("Unexpected analysis error", exception.Message);
            }
        }
        finally
        {
            if (gateAcquired)
            {
                try { analysisGate.Release(); } catch (ObjectDisposedException) { }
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

    private void BindCoordinators(ConversationSession session, ILlmProvider provider)
    {
        chatCoordinator = new ChatCoordinator(session, provider);
        agentCoordinator = new AgentLoopCoordinator(
            session,
            provider,
            agentToolRegistry,
            new MetadataRedactor());
    }

    private void BindSessionExplanation(
        FileSystemItemMetadata metadata,
        FileExplanation explanation)
    {
        if (conversationSession is null)
        {
            conversationSession = new ConversationSession(metadata, explanation);
        }
        else
        {
            conversationSession.SwitchFocus(metadata, explanation);
        }
    }

    private void DisplayInitialMetadata(
        FileSystemItemMetadata metadata,
        KnownPathMatch? kbMatch,
        WindowsEnrichedFacts? facts)
    {
        ItemTitleText.Text = string.IsNullOrWhiteSpace(metadata.Name) ? metadata.FullPath : metadata.Name;
        SelectedPathText.Text = metadata.FullPath;

        if (metadata.WinDirStatContext is WinDirStatSelectionContext wds)
        {
            ItemStatsText.Text = metadata.IsDirectory
                ? $"{FormatBytes((long)wds.PhysicalSize)} · {wds.FileCount:N0} files · {wds.FolderCount:N0} folders"
                : $"{FormatBytes((long)wds.PhysicalSize)} · File";
        }
        else
        {
            string size = metadata.LogicalSize is long bytes ? FormatBytes(bytes) : "Folder";
            ItemStatsText.Text = $"{size} · {metadata.CloudState}";
        }

        if (kbMatch is not null)
        {
            ItemBadgeText.Text = "KB Match";
            ItemBadgeBorder.Visibility = Visibility.Visible;
        }
        else if (facts?.Publisher is not null)
        {
            ItemBadgeText.Text = "Signed PE";
            ItemBadgeBorder.Visibility = Visibility.Visible;
        }
        else
        {
            ItemBadgeBorder.Visibility = Visibility.Collapsed;
        }

        MetaSourceText.Text = facts?.Publisher ?? kbMatch?.SourceLabel ?? (metadata.IsDirectory ? "Directory" : metadata.Extension);
        MetaModifiedText.Text = metadata.LastModifiedUtc.ToLocalTime().ToString("MMM d, yyyy", CultureInfo.CurrentCulture);
        MetaMatchText.Text = kbMatch?.DisplayName ?? metadata.ContentKind.ToString();

        ApplyDeterministicPreview(metadata, kbMatch);
        SummaryText.Text = "Analyzing item details...";
    }

    private void ApplyDeterministicPreview(
        FileSystemItemMetadata metadata,
        KnownPathMatch? kbMatch)
    {
        var placeholder = new DeletionGuidance(
            DeletionLevel.NoDeletionRecommended,
            DeletionConclusion.InsufficientEvidence,
            DeletionTarget.None,
            string.Empty,
            string.Empty,
            [],
            [],
            []);

        DeletionGuidance previewGuidance = ExplanationResponseHelper.BuildVerifiedGuidance(metadata, placeholder);
        ApplyVerdictVisuals(previewGuidance);
        MetaCeilingText.Text = previewGuidance.Target.ToString();
        UpdateActionButtons(metadata, previewGuidance, kbMatch);
    }

    private void DisplayExplanation(FileExplanation explanation)
    {
        SummaryText.Text = $"{explanation.Summary} {explanation.Purpose}".Trim();

        DeletionGuidance dg = explanation.DeletionGuidance;
        ApplyVerdictVisuals(dg);

        MetaSourceText.Text = !string.IsNullOrWhiteSpace(enrichedFacts?.Publisher)
            ? enrichedFacts.Publisher
            : explanation.LikelyCreatedBy;
        MetaMatchText.Text = knownPathMatch?.Category ?? FormatImportance(explanation.Importance);
        MetaCeilingText.Text = dg.Target.ToString();

        UpdateActionButtons(selectedMetadata!, dg, knownPathMatch);

        string evidence = explanation.Evidence.Count > 0
            ? string.Join("\n", explanation.Evidence.Select(item => $"• {item}"))
            : "No additional evidence.";

        DetailsText.Text =
            $"Created by: {explanation.LikelyCreatedBy}\n" +
            $"Opened by: {explanation.OpenedBy}\n" +
            $"Currently required by: {explanation.CurrentlyRequiredBy}\n" +
            $"Recommended action: {dg.RecommendedAction}\n\n" +
            $"Evidence:\n{evidence}\n\n" +
            $"Uncertainty: {explanation.Uncertainty}";
    }

    private void UpdateActionButtons(
        FileSystemItemMetadata metadata,
        DeletionGuidance guidance,
        KnownPathMatch? kbMatch)
    {
        currentSafeAction = KnownPathKnowledgeBase.ResolveSafeAction(metadata, guidance, kbMatch);

        if (currentSafeAction.Kind != SafeActionKind.None)
        {
            SafeActionButton.Content = currentSafeAction.Label;
            SafeActionButton.Visibility = Visibility.Visible;
        }
        else
        {
            SafeActionButton.Visibility = Visibility.Collapsed;
        }

        IReadOnlyList<ProposedFileAction> proposed = KnownPathKnowledgeBase.BuildProposedActions(
            metadata,
            guidance,
            kbMatch);

        pendingProposedAction = proposed.FirstOrDefault(a =>
            a.Kind is FileActionKind.ClearFolderContents or FileActionKind.MoveToRecycleBin or FileActionKind.RunVerifiedCommand);

        if (pendingProposedAction is not null)
        {
            ConfirmActionButton.Content = pendingProposedAction.Kind switch
            {
                FileActionKind.ClearFolderContents => "Clear Contents",
                FileActionKind.MoveToRecycleBin => "Recycle Bin",
                FileActionKind.RunVerifiedCommand => "Run Command",
                _ => pendingProposedAction.Title
            };
            ConfirmActionButton.ToolTip = pendingProposedAction.Description;
            ConfirmActionButton.Visibility = Visibility.Visible;
        }
        else
        {
            ConfirmActionButton.Visibility = Visibility.Collapsed;
            ConfirmExecuteBanner.Visibility = Visibility.Collapsed;
        }
    }

    private void ConfirmActionButton_Click(object sender, RoutedEventArgs e)
    {
        if (pendingProposedAction is null)
        {
            return;
        }

        ConfirmExecuteTitleText.Text = pendingProposedAction.Title;
        string targetInfo = pendingProposedAction.Kind == FileActionKind.RunVerifiedCommand &&
            SafeFileActionExecutor.VerifiedCommands.TryGetValue(pendingProposedAction.TargetPathOrCommandId, out var cmd)
                ? $"Command: {cmd.DisplayCommand}" + (cmd.RequiresElevation ? " (requires UAC prompt)" : string.Empty)
                : $"Target: {pendingProposedAction.TargetPathOrCommandId}" +
                  (pendingProposedAction.IsUndoableViaRecycleBin ? " (undoable via Recycle Bin)" : " (moves children to Recycle Bin)");

        ConfirmExecuteDetailText.Text = targetInfo;
        ConfirmExecuteBanner.Visibility = Visibility.Visible;
    }

    private void ConfirmCancelButton_Click(object sender, RoutedEventArgs e) =>
        ConfirmExecuteBanner.Visibility = Visibility.Collapsed;

    private async void ConfirmRunButton_Click(object sender, RoutedEventArgs e)
    {
        if (pendingProposedAction is null)
        {
            return;
        }

        ProposedFileAction actionToRun = pendingProposedAction;
        ConfirmRunButton.IsEnabled = false;
        ConfirmActionButton.IsEnabled = false;
        StatusText.Text = $"Running: {actionToRun.Title}...";

        try
        {
            FileActionExecutionResult result = await SafeFileActionExecutor.ExecuteAsync(actionToRun);
            ConfirmExecuteBanner.Visibility = Visibility.Collapsed;

            string feedback = result.Summary;
            if (!string.IsNullOrWhiteSpace(result.CommandOutput))
            {
                string trimmedOutput = result.CommandOutput.Trim();
                if (trimmedOutput.Length > 180)
                {
                    trimmedOutput = trimmedOutput[..180] + "...";
                }
                feedback += $"\n{trimmedOutput}";
            }

            ShowActionFeedback(feedback);
            AddChatCard(
                result.Success ? "Action completed" : "Action failed",
                feedback,
                isUser: false,
                isWarning: !result.Success);

            if (result.Success && result.FreedBytes > 0)
            {
                AddSessionFreedBytes(result.FreedBytes);
            }

            SaveCurrentSessionToHistory();
            StatusText.Text = "Verify before deleting · No file contents read";
        }
        catch (Exception exception)
        {
            ShowActionFeedback($"Action error: {exception.Message}");
        }
        finally
        {
            ConfirmRunButton.IsEnabled = true;
            ConfirmActionButton.IsEnabled = true;
        }
    }

    private void AddSessionFreedBytes(ulong bytes)
    {
        if (bytes == 0)
        {
            return;
        }

        sessionFreedBytes += bytes;
        FreedBadgeText.Text = $"Freed {FormatBytes((long)sessionFreedBytes)}";
        FreedBadgeBorder.Visibility = Visibility.Visible;
    }

    private void UpdateQuickChipsState()
    {
        ChipBiggestFiles.Visibility = selectedMetadata?.IsDirectory == true
            ? Visibility.Visible
            : Visibility.Collapsed;
        ChipFindDuplicates.Visibility = selectedMetadata?.IsDirectory == true
            ? Visibility.Visible
            : Visibility.Collapsed;
        ChipComparePrev.Visibility = conversationSession?.FocusedItems.Count > 1
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void ContextDetailsToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded)
        {
            return;
        }

        bool expanded = ContextDetailsToggle.IsChecked == true;
        ContextDetailsPanel.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
        ContextDetailsToggleLabel.Text = expanded ? "Details ▴" : "Details ▾";
    }

    private void SyncAutoRunToggleUi(bool autoRun)
    {
        suppressAutoRunToggleEvent = true;
        AutoRunToggle.IsChecked = autoRun;
        AutoRunToggleLabel.Text = autoRun ? "Auto-run ON" : "Ask before changes";
        suppressAutoRunToggleEvent = false;
    }

    private void AutoRunToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (suppressAutoRunToggleEvent || !IsLoaded)
        {
            return;
        }

        bool enabled = AutoRunToggle.IsChecked == true;
        AutoRunToggleLabel.Text = enabled ? "Auto-run ON" : "Ask before changes";
        currentSettings = currentSettings with { AutoRunAgentActions = enabled };
        settingsStore.Save(currentSettings);
    }

    private void ChatInput_TextChanged(object sender, TextChangedEventArgs e)
    {
        ChatInputPlaceholder.Visibility = string.IsNullOrEmpty(ChatInput.Text)
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void ConversationScrollViewer_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (e.ExtentHeightChange == 0)
        {
            autoScrollPinned = ConversationScrollViewer.VerticalOffset >=
                ConversationScrollViewer.ScrollableHeight - 28;
        }
    }

    private void ScrollChatToBottomIfPinned()
    {
        if (autoScrollPinned)
        {
            ConversationScrollViewer.ScrollToEnd();
        }
    }

    private void ApplyVerdictVisuals(DeletionGuidance guidance)
    {
        Color accent = guidance.Conclusion switch
        {
            DeletionConclusion.CanClearContents => Color.FromRgb(0x3F, 0xB9, 0x50),
            DeletionConclusion.CanDeleteSelectedItem => Color.FromRgb(0xD2, 0x99, 0x22),
            DeletionConclusion.UseOfficialCleanupMethod => Color.FromRgb(0x58, 0xA6, 0xFF),
            DeletionConclusion.DoNotDelete => Color.FromRgb(0xF8, 0x51, 0x49),
            _ => Color.FromRgb(0x8B, 0x8B, 0x94)
        };

        var brush = new SolidColorBrush(accent);
        VerdictAccentBar.Background = brush;
        VerdictDot.Fill = brush;

        VerdictTitleText.Text = guidance.Conclusion switch
        {
            DeletionConclusion.DoNotDelete => "Do not delete manually",
            DeletionConclusion.UseOfficialCleanupMethod => "Use official uninstaller / tool",
            DeletionConclusion.CanClearContents => "Safe to clear contents",
            DeletionConclusion.CanDeleteSelectedItem => "Safe to delete or rebuild",
            _ => "Insufficient evidence — verify first"
        };

        VerdictTargetText.Text = guidance.Target switch
        {
            DeletionTarget.FolderContentsOnly => "Target: Contents inside folder · Keep folder",
            DeletionTarget.SelectedFolder => "Target: Selected folder itself",
            DeletionTarget.SelectedFile => "Target: Selected file (preview first)",
            DeletionTarget.OfficialCleanupTool => "Target: Official cleanup or uninstaller",
            _ => "Target: None"
        };
    }

    private void UpdateProviderPill(AppSettings settings)
    {
        bool isCloud = settings.IsCloudProvider;
        ProviderDot.Fill = new SolidColorBrush(isCloud
            ? Color.FromRgb(0x58, 0xA6, 0xFF)
            : Color.FromRgb(0x3F, 0xB9, 0x50));
        string prefix = isCloud ? "Cloud" : "Local";
        ProviderLabelText.Text = $"{prefix} · {settings.Model}";
        UpdateScrubbedPayloadView();
    }

    private void UpdateScrubbedPayloadView()
    {
        string? redactedJson = llmProvider switch
        {
            OpenAiCompatibleProvider openAi => openAi.LastRedactedPayloadJson,
            AnthropicProvider anthropic => anthropic.LastRedactedPayloadJson,
            _ => null
        };

        if (currentSettings.IsCloudProvider && !string.IsNullOrWhiteSpace(redactedJson))
        {
            ScrubbedPayloadButton.Visibility = Visibility.Visible;
            PayloadJsonTextBox.Text = redactedJson;
        }
        else
        {
            ScrubbedPayloadButton.Visibility = Visibility.Collapsed;
            PayloadDrawer.Visibility = Visibility.Collapsed;
        }
    }

    private void PopulateSettingsUi(AppSettings settings)
    {
        string presetId = ProviderPreset.InferPresetId(settings);
        ProviderPreset? preset = ProviderPreset.FindById(presetId) ?? ProviderPreset.All[0];
        SettingsPresetComboBox.SelectedItem = preset;

        SettingsUrlTextBox.Text = settings.Endpoint;
        PopulateModelSuggestions(settings.Model, [settings.Model, preset.DefaultModel]);
        SettingsRedactCheckBox.IsChecked = settings.RedactCloudMetadata;

        hasSavedApiKey = !string.IsNullOrWhiteSpace(DpapiSecretProtector.Unprotect(settings.EncryptedApiKey));
        SettingsApiKeyBox.Clear();
        SettingsApiKeyHintText.Text = hasSavedApiKey
            ? "A key is saved and encrypted. Leave blank to keep it."
            : "Enter an API key from your provider.";
        UpdateSettingsVisibilityForPreset(preset);
    }

    private void PopulateModelSuggestions(string? preferredModel, IEnumerable<string> models)
    {
        string currentText = !string.IsNullOrWhiteSpace(preferredModel)
            ? preferredModel
            : SettingsModelComboBox.Text;

        var distinct = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var items = new List<string>();
        foreach (string model in models)
        {
            if (!string.IsNullOrWhiteSpace(model) && distinct.Add(model.Trim()))
            {
                items.Add(model.Trim());
            }
        }

        if (!string.IsNullOrWhiteSpace(currentText) && distinct.Add(currentText.Trim()))
        {
            items.Insert(0, currentText.Trim());
        }

        SettingsModelComboBox.ItemsSource = items;
        SettingsModelComboBox.Text = currentText;
    }

    private void UpdateSettingsVisibilityForPreset(ProviderPreset preset)
    {
        SettingsApiKeyPanel.Visibility = preset.RequiresApiKey ? Visibility.Visible : Visibility.Collapsed;
        SettingsSetupWizardButton.Visibility = preset.ProviderType == LlmProviderType.Ollama
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private AppSettings BuildSettingsFromUi()
    {
        var preset = SettingsPresetComboBox.SelectedItem as ProviderPreset ?? ProviderPreset.All[0];
        string enteredKey = SettingsApiKeyBox.Password?.Trim() ?? string.Empty;

        string? encryptedKey = currentSettings.EncryptedApiKey;
        if (preset.RequiresApiKey && !string.IsNullOrWhiteSpace(enteredKey))
        {
            encryptedKey = DpapiSecretProtector.Protect(enteredKey);
        }

        string model = string.IsNullOrWhiteSpace(SettingsModelComboBox.Text)
            ? preset.DefaultModel
            : SettingsModelComboBox.Text.Trim();

        return currentSettings with
        {
            ProviderType = preset.ProviderType,
            Endpoint = SettingsUrlTextBox.Text.Trim(),
            Model = model,
            EncryptedApiKey = encryptedKey,
            RedactCloudMetadata = SettingsRedactCheckBox.IsChecked == true
        };
    }

    private async void SettingsTestButton_Click(object sender, RoutedEventArgs e)
    {
        SettingsTestButton.IsEnabled = false;
        SettingsTestStatusText.Text = "Checking...";
        SettingsTestStatusText.Foreground = new SolidColorBrush(Color.FromRgb(0x9B, 0x9B, 0xA3));

        try
        {
            AppSettings probeSettings = BuildSettingsFromUi();
            string? enteredKey = string.IsNullOrWhiteSpace(SettingsApiKeyBox.Password)
                ? null
                : SettingsApiKeyBox.Password.Trim();

            ConnectionTestResult result = await LlmProviderFactory.TestConnectionAsync(
                probeSettings,
                enteredKey);

            SettingsTestStatusText.Text = result.Message;
            SettingsTestStatusText.Foreground = new SolidColorBrush(result.Success
                ? Color.FromRgb(0x3F, 0xB9, 0x50)
                : Color.FromRgb(0xF8, 0x51, 0x49));

            if (result.AvailableModels is { Count: > 0 })
            {
                string preferred = result.AvailableModels.Contains(probeSettings.Model, StringComparer.OrdinalIgnoreCase)
                    ? probeSettings.Model
                    : result.AvailableModels[0];
                PopulateModelSuggestions(preferred, result.AvailableModels);
            }
        }
        catch (Exception exception)
        {
            SettingsTestStatusText.Text = exception.Message;
            SettingsTestStatusText.Foreground = new SolidColorBrush(Color.FromRgb(0xF8, 0x51, 0x49));
        }
        finally
        {
            SettingsTestButton.IsEnabled = true;
        }
    }

    private async void SettingsSaveButton_Click(object sender, RoutedEventArgs e)
    {
        AppSettings updated = BuildSettingsFromUi();
        if (updated.IsCloudProvider)
        {
            updated = updated with { CloudConsentGiven = true };
        }

        settingsStore.Save(updated);
        currentSettings = settingsStore.Load();
        activeProviderSettings = null;
        UpdateProviderPill(currentSettings);
        PopulateSettingsUi(currentSettings);
        CloseAuxiliaryViews();

        if (selectedMetadata is not null)
        {
            ConsentBanner.Visibility = Visibility.Collapsed;
            if (launchOptions?.IsStandaloneGeneralMode == true || launchOptions?.Mode == LaunchMode.SidePanel)
            {
                await InitializeStandaloneAgentAsync();
            }
            else if (launchOptions?.Mode == LaunchMode.SingleItem)
            {
                await RunActiveAnalysisPipelineAsync();
            }
        }
    }

    private void SettingsPresetComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (SettingsPresetComboBox.SelectedItem is not ProviderPreset preset)
        {
            return;
        }

        if (IsLoaded)
        {
            SettingsUrlTextBox.Text = preset.DefaultBaseUrl;
            PopulateModelSuggestions(preset.DefaultModel, [preset.DefaultModel]);
            SettingsTestStatusText.Text = string.Empty;
        }

        UpdateSettingsVisibilityForPreset(preset);
    }

    private async void NewChatButton_Click(object sender, RoutedEventArgs e)
    {
        SaveCurrentSessionToHistory();
        CancelOngoingChat();
        ResetConversationHistory();
        CloseAuxiliaryViews();
        UpdateQuickChipsState();

        if (selectedMetadata is not null)
        {
            if (launchOptions?.IsStandaloneGeneralMode == true || launchOptions?.Mode == LaunchMode.SidePanel)
            {
                await InitializeStandaloneAgentAsync();
            }
            else if (launchOptions?.Mode == LaunchMode.SingleItem)
            {
                await RunActiveAnalysisPipelineAsync();
            }
        }
    }

    private void HistoryButton_Click(object sender, RoutedEventArgs e)
    {
        if (HistoryView.Visibility == Visibility.Visible)
        {
            CloseAuxiliaryViews();
            return;
        }

        SaveCurrentSessionToHistory();
        RenderHistoryList();
        SingleItemView.Visibility = Visibility.Collapsed;
        AuditView.Visibility = Visibility.Collapsed;
        SettingsView.Visibility = Visibility.Collapsed;
        HistoryView.Visibility = Visibility.Visible;
    }

    private void HistoryBackButton_Click(object sender, RoutedEventArgs e) => CloseAuxiliaryViews();

    private void RenderHistoryList()
    {
        HistoryListPanel.Children.Clear();
        IReadOnlyList<ChatSessionRecord> sessions = historyStore.ListSummaries();
        HistoryEmptyText.Visibility = sessions.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        foreach (ChatSessionRecord session in sessions)
        {
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var textStack = new StackPanel { Margin = new Thickness(0, 0, 8, 0), Cursor = Cursors.Hand };
            textStack.Children.Add(new TextBlock
            {
                Text = session.Title,
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Color.FromRgb(0xEC, 0xEC, 0xEF)),
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            textStack.Children.Add(new TextBlock
            {
                Text = $"{session.UpdatedUtc.ToLocalTime():MMM d, HH:mm} · {session.FocusedPaths.Count} items · {session.Messages.Count} msgs",
                FontSize = 11,
                FontFamily = new FontFamily("Cascadia Mono, Consolas, Courier New"),
                Foreground = new SolidColorBrush(Color.FromRgb(0x9B, 0x9B, 0xA3)),
                Margin = new Thickness(0, 2, 0, 0)
            });

            textStack.MouseLeftButtonUp += async (_, _) => await ResumeHistorySessionAsync(session);
            Grid.SetColumn(textStack, 0);
            grid.Children.Add(textStack);

            var deleteBtn = new Button
            {
                Content = "✕",
                Style = (Style)FindResource("IconButtonStyle"),
                VerticalAlignment = VerticalAlignment.Center,
                ToolTip = "Delete session"
            };
            deleteBtn.Click += (_, _) =>
            {
                historyStore.Delete(session.Id);
                RenderHistoryList();
            };
            Grid.SetColumn(deleteBtn, 1);
            grid.Children.Add(deleteBtn);

            var card = new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(0x20, 0x20, 0x24)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(0x2E, 0x2E, 0x33)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(10, 8, 10, 8),
                Margin = new Thickness(0, 0, 0, 6),
                Child = grid
            };
            HistoryListPanel.Children.Add(card);
        }
    }

    private async Task ResumeHistorySessionAsync(ChatSessionRecord record)
    {
        activeSessionId = record.Id;
        activeSessionCreatedUtc = record.CreatedUtc;

        ChatHistoryPanel.Children.Clear();
        ChatHistoryPanel.Visibility = record.Messages.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        foreach (ChatMessage msg in record.Messages)
        {
            AddChatCard(
                msg.Role == ChatRole.User ? "You" : "AI",
                msg.Content,
                isUser: msg.Role == ChatRole.User);
        }

        string? lastPath = record.FocusedPaths.LastOrDefault();
        if (!string.IsNullOrWhiteSpace(lastPath) &&
            (Directory.Exists(lastPath) || File.Exists(lastPath)))
        {
            selectedMetadata = new FileSystemMetadataCollector().Collect(lastPath);
            knownPathMatch = KnownPathKnowledgeBase.TryMatch(selectedMetadata);
            enrichedFacts = WindowsMetadataEnricher.TryCollect(selectedMetadata);
            DisplayInitialMetadata(selectedMetadata, knownPathMatch, enrichedFacts);
        }

        if (selectedMetadata is not null)
        {
            FileExplanation resumeExplanation = knownPathMatch is not null
                ? KnownPathKnowledgeBase.BuildExplanation(knownPathMatch, selectedMetadata, enrichedFacts)
                : new FileExplanation(
                    record.Title,
                    "Resumed session context",
                    "unknown",
                    "Unknown",
                    "Unknown",
                    "No verified dependency",
                    [],
                    "Resumed from saved chat history.",
                    ExplanationResponseHelper.BuildVerifiedGuidance(
                        selectedMetadata,
                        new DeletionGuidance(
                            DeletionLevel.NoDeletionRecommended,
                            DeletionConclusion.InsufficientEvidence,
                            DeletionTarget.None,
                            "Verify before deleting.",
                            "Inspect before deleting.",
                            [],
                            [],
                            [])));

            DisplayExplanation(resumeExplanation);
            conversationSession = new ConversationSession(selectedMetadata, resumeExplanation);
            conversationSession.LoadHistory(record.Messages);
            UpdateQuickChipsState();
            await InitializeProviderForFollowUpOrCloudAsync(runInitialLlmAnalysis: false);
        }

        CloseAuxiliaryViews();
    }

    private void SaveCurrentSessionToHistory()
    {
        if (conversationSession is null || conversationSession.Messages.Count == 0)
        {
            return;
        }

        string title = conversationSession.FocusedItems.Count > 1
            ? $"{conversationSession.ActiveMetadata.Name} (+{conversationSession.FocusedItems.Count - 1} more)"
            : conversationSession.ActiveMetadata.Name;

        if (string.IsNullOrWhiteSpace(title))
        {
            title = conversationSession.ActiveMetadata.FullPath;
        }

        var record = new ChatSessionRecord(
            Id: activeSessionId,
            Title: title,
            CreatedUtc: activeSessionCreatedUtc,
            UpdatedUtc: DateTime.UtcNow,
            FocusedPaths: conversationSession.FocusedItems.Select(i => i.FullPath).ToArray(),
            Messages: conversationSession.Messages.ToArray());

        try
        {
            historyStore.Save(record);
        }
        catch
        {
        }
    }

    private void SettingsButton_Click(object sender, RoutedEventArgs e) => ToggleSettingsView();
    private void ProviderPillButton_Click(object sender, RoutedEventArgs e) => OpenSettingsView();
    private void SettingsBackButton_Click(object sender, RoutedEventArgs e) => CloseAuxiliaryViews();

    private void ToggleSettingsView()
    {
        if (SettingsView.Visibility == Visibility.Visible)
        {
            CloseAuxiliaryViews();
        }
        else
        {
            OpenSettingsView();
        }
    }

    private void OpenSettingsView()
    {
        PopulateSettingsUi(currentSettings);
        SettingsTestStatusText.Text = string.Empty;
        SingleItemView.Visibility = Visibility.Collapsed;
        AuditView.Visibility = Visibility.Collapsed;
        HistoryView.Visibility = Visibility.Collapsed;
        SettingsView.Visibility = Visibility.Visible;
    }

    private void CloseAuxiliaryViews()
    {
        SettingsView.Visibility = Visibility.Collapsed;
        HistoryView.Visibility = Visibility.Collapsed;
        if (launchOptions?.Mode == LaunchMode.DriveAudit)
        {
            AuditView.Visibility = Visibility.Visible;
            SingleItemView.Visibility = Visibility.Collapsed;
        }
        else
        {
            SingleItemView.Visibility = Visibility.Visible;
            AuditView.Visibility = Visibility.Collapsed;
        }
    }

    private async void ConsentAllowButton_Click(object sender, RoutedEventArgs e)
    {
        ConsentBanner.Visibility = Visibility.Collapsed;
        currentSettings = currentSettings with { CloudConsentGiven = true };
        settingsStore.Save(currentSettings);
        bool runExplain = launchOptions?.Mode == LaunchMode.SingleItem && launchOptions?.IsStandaloneGeneralMode != true;
        await InitializeProviderForFollowUpOrCloudAsync(runInitialLlmAnalysis: runExplain);
    }

    private async void ConsentStayLocalButton_Click(object sender, RoutedEventArgs e)
    {
        ConsentBanner.Visibility = Visibility.Collapsed;
        currentSettings = currentSettings with
        {
            ProviderType = LlmProviderType.Ollama,
            Endpoint = AppSettings.DefaultEndpoint,
            Model = AppSettings.DefaultModel
        };
        settingsStore.Save(currentSettings);
        activeProviderSettings = null;
        UpdateProviderPill(currentSettings);
        if (launchOptions?.IsStandaloneGeneralMode == true || launchOptions?.Mode == LaunchMode.SidePanel)
        {
            await InitializeStandaloneAgentAsync();
        }
        else
        {
            await RunActiveAnalysisPipelineAsync();
        }
    }

    private void PinButton_Changed(object sender, RoutedEventArgs e)
    {
        Topmost = PinButton.IsChecked == true;
    }

    private void CopyPathButton_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrEmpty(SelectedPathText.Text))
        {
            Clipboard.SetText(SelectedPathText.Text);
            ShowActionFeedback("Copied full path to clipboard.");
        }
    }

    private void SafeActionButton_Click(object sender, RoutedEventArgs e) =>
        ExecuteSafeDescriptor(currentSafeAction);

    private void ExecuteSafeDescriptor(SafeActionDescriptor action)
    {
        try
        {
            switch (action.Kind)
            {
                case SafeActionKind.OpenInExplorer:
                    if (File.Exists(action.TargetOrCommand))
                    {
                        Process.Start("explorer.exe", $"/select,\"{action.TargetOrCommand}\"");
                        ShowActionFeedback("Selected item in File Explorer.");
                    }
                    else
                    {
                        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{action.TargetOrCommand}\"")
                        {
                            UseShellExecute = true
                        });
                        ShowActionFeedback("Opened folder in File Explorer.");
                    }
                    break;

                case SafeActionKind.OpenInstalledApps:
                    Process.Start(new ProcessStartInfo(action.TargetOrCommand)
                    {
                        UseShellExecute = true
                    });
                    ShowActionFeedback("Opened Windows Installed Apps.");
                    break;

                case SafeActionKind.CopyCommand:
                    Clipboard.SetText(action.TargetOrCommand);
                    ShowActionFeedback($"Copied command: {action.TargetOrCommand}");
                    break;
            }
        }
        catch (Exception exception)
        {
            ShowActionFeedback($"Action failed: {exception.Message}");
        }
    }

    private void ShowActionFeedback(string message)
    {
        ActionFeedbackText.Text = message;
        ActionFeedbackBanner.Visibility = Visibility.Visible;
    }

    private void ScrubbedPayloadButton_Click(object sender, RoutedEventArgs e)
    {
        PayloadDrawer.Visibility = PayloadDrawer.Visibility == Visibility.Visible
            ? Visibility.Collapsed
            : Visibility.Visible;
    }

    private void ClosePayloadButton_Click(object sender, RoutedEventArgs e) =>
        PayloadDrawer.Visibility = Visibility.Collapsed;

    private async void AuditAiSummaryButton_Click(object sender, RoutedEventArgs e)
    {
        await RunAuditQuestionAsync(null);
    }

    private async void AuditSendButton_Click(object sender, RoutedEventArgs e)
    {
        string question = AuditChatInput.Text.Trim();
        if (string.IsNullOrEmpty(question))
        {
            return;
        }

        AuditChatInput.Clear();
        await RunAuditQuestionAsync(question);
    }

    private async void AuditChatInput_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
        {
            return;
        }

        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
        {
            int caret = AuditChatInput.CaretIndex;
            string current = AuditChatInput.Text ?? string.Empty;
            AuditChatInput.Text = current.Insert(caret, Environment.NewLine);
            AuditChatInput.CaretIndex = caret + Environment.NewLine.Length;
            e.Handled = true;
            return;
        }

        e.Handled = true;
        string question = AuditChatInput.Text.Trim();
        if (string.IsNullOrEmpty(question))
        {
            return;
        }

        AuditChatInput.Clear();
        await RunAuditQuestionAsync(question);
    }

    private async Task RunAuditQuestionAsync(string? userQuestion)
    {
        if (driveAuditReport is null || isClosed)
        {
            return;
        }

        if (currentSettings.IsCloudProvider && !currentSettings.CloudConsentGiven)
        {
            AuditAiSummaryCard.Visibility = Visibility.Visible;
            AuditAiSummaryText.Text =
                "Cloud consent has not been enabled yet. Open Settings and save a cloud provider or switch to Local Ollama.";
            return;
        }

        if (!string.IsNullOrWhiteSpace(userQuestion))
        {
            await RunAuditAgentTurnAsync(userQuestion);
            return;
        }

        AuditAiSummaryButton.IsEnabled = false;
        AuditSendButton.IsEnabled = false;
        AuditAiSummaryCard.Visibility = Visibility.Visible;
        AuditAiSummaryText.Text = $"Streaming response from {currentSettings.Model}...";

        try
        {
            if (llmProvider is null || activeProviderSettings != currentSettings)
            {
                await ReplaceProviderAsync(currentSettings);
            }

            string basePrompt = DriveAuditAnalyzer.BuildScrubbedAuditSummaryPrompt(
                driveAuditReport,
                new MetadataRedactor(),
                currentSettings.RedactCloudMetadata);

            var syntheticMeta = CreateSyntheticAuditMetadata(driveAuditReport);
            var placeholderExplanation = CreateSyntheticAuditExplanation();

            var request = new ConversationRequest(
                syntheticMeta,
                placeholderExplanation,
                [],
                basePrompt);

            var accumulated = new StringBuilder();
            await foreach (string delta in llmProvider!.StreamChatAsync(request))
            {
                accumulated.Append(delta);
                AuditAiSummaryText.Text = accumulated.ToString();
            }

            if (accumulated.Length > 0)
            {
                MarkdownBlockRenderer.ApplyFormattedText(AuditAiSummaryText, accumulated.ToString());
            }
        }
        catch (Exception exception)
        {
            AuditAiSummaryText.Text = $"Could not generate AI summary: {exception.Message}";
        }
        finally
        {
            AuditAiSummaryButton.IsEnabled = true;
            AuditSendButton.IsEnabled = true;
        }
    }

    private async Task RunAuditAgentTurnAsync(string userQuestion)
    {
        if (driveAuditReport is null || isClosed)
        {
            return;
        }

        AuditAiSummaryButton.IsEnabled = false;
        AuditSendButton.IsEnabled = false;
        AuditStopButton.Visibility = Visibility.Visible;

        var cts = new CancellationTokenSource();
        currentChatCts = cts;
        Interlocked.Increment(ref activeOperations);

        try
        {
            if (llmProvider is null || activeProviderSettings != currentSettings)
            {
                await ReplaceProviderAsync(currentSettings);
            }

            if (conversationSession is null)
            {
                conversationSession = new ConversationSession(
                    CreateSyntheticAuditMetadata(driveAuditReport),
                    CreateSyntheticAuditExplanation());
            }
            BindCoordinators(conversationSession, llmProvider!);

            AuditAgentThreadPanel.Visibility = Visibility.Visible;
            AddChatCardToPanel(AuditAgentThreadPanel, AuditScrollViewer, "You", userQuestion, isUser: true);
            StatusText.Text = $"Agent working ({currentSettings.Model})...";

            var toolCards = new Dictionary<string, (Expander Expander, TextBlock Header, TextBlock Body)>(StringComparer.Ordinal);
            AgentRunResult result = await agentCoordinator!.RunAsync(
                userQuestion,
                autoRunEnabled: currentSettings.AutoRunAgentActions,
                restoreRedactedToolArguments: currentSettings.IsCloudProvider && currentSettings.RedactCloudMetadata,
                requestApprovalAsync: (req, ct) => ShowInlineApprovalCardAsync(AuditAgentThreadPanel, AuditScrollViewer, req, ct),
                onEvent: evt => HandleAgentUiEvent(AuditAgentThreadPanel, AuditScrollViewer, toolCards, evt),
                activeAuditReport: driveAuditReport,
                cancellationToken: cts.Token,
                providerSummary: GetProviderSummaryLabel(currentSettings));

            if (!isClosed && !cts.IsCancellationRequested)
            {
                AddChatCardToPanel(AuditAgentThreadPanel, AuditScrollViewer, "Agent", result.AssistantMessage, isUser: false);
                UpdateScrubbedPayloadView();
                if (result.TotalFreedBytes > 0)
                {
                    AddSessionFreedBytes(result.TotalFreedBytes);
                }
                StatusText.Text = "Drive audit agent ready";
            }
        }
        catch (OperationCanceledException)
        {
            if (!isClosed)
            {
                AddChatCardToPanel(AuditAgentThreadPanel, AuditScrollViewer, "Stopped", "Agent run canceled.", isUser: false, isWarning: true);
                StatusText.Text = "Agent canceled";
            }
        }
        catch (Exception exception)
        {
            if (!isClosed)
            {
                AddChatCardToPanel(AuditAgentThreadPanel, AuditScrollViewer, "Agent error", exception.Message, isUser: false, isWarning: true);
                StatusText.Text = "Audit agent error";
            }
        }
        finally
        {
            cts.Dispose();
            if (ReferenceEquals(currentChatCts, cts))
            {
                currentChatCts = null;
            }
            AuditStopButton.Visibility = Visibility.Collapsed;
            AuditAiSummaryButton.IsEnabled = true;
            AuditSendButton.IsEnabled = true;
            Interlocked.Decrement(ref activeOperations);
            TryDisposeResources();
        }
    }

    private static FileSystemItemMetadata CreateSyntheticAuditMetadata(DriveAuditReport report) =>
        new(
            report.Context.RootPath,
            report.Context.RootName,
            string.Empty,
            true,
            (long)report.Context.TotalPhysicalSize,
            FileAttributes.Directory,
            DateTime.UtcNow,
            DateTime.UtcNow,
            CloudFileState.Local);

    private static FileExplanation CreateSyntheticAuditExplanation() =>
        new(
            "Drive Audit Summary",
            "Prioritized storage audit",
            "medium",
            "WinDirStat",
            "WinDirStat",
            "No live dependency",
            [],
            "Summary generated from scan totals.",
            new DeletionGuidance(
                DeletionLevel.NoDeletionRecommended,
                DeletionConclusion.InsufficientEvidence,
                DeletionTarget.None,
                "Review each item individually before removing.",
                "Use the safe action buttons next to each item.",
                [],
                [],
                []));

    private async void QuickChip_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string prompt && !string.IsNullOrWhiteSpace(prompt))
        {
            await SendChatMessageAsync(prompt);
        }
    }

    private void ChipBiggestFiles_Click(object sender, RoutedEventArgs e)
    {
        if (selectedMetadata is null || !selectedMetadata.IsDirectory)
        {
            return;
        }

        string summary = LocalInspectionTools.FormatChildrenSummary(selectedMetadata.FullPath, limit: 10);
        AddChatCard("Largest immediate items (local, 0ms)", summary, isUser: false);
    }

    private async void SendButton_Click(object sender, RoutedEventArgs e) =>
        await SendChatMessageAsync();

    private void StopButton_Click(object sender, RoutedEventArgs e)
    {
        CancelOngoingChat();
        StatusText.Text = "Stopping agent...";
    }

    private async void ChatInput_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
        {
            return;
        }

        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
        {
            int caret = ChatInput.CaretIndex;
            string current = ChatInput.Text ?? string.Empty;
            ChatInput.Text = current.Insert(caret, Environment.NewLine);
            ChatInput.CaretIndex = caret + Environment.NewLine.Length;
            e.Handled = true;
            return;
        }

        e.Handled = true;
        await SendChatMessageAsync();
    }

    private async Task SendChatMessageAsync(string? overrideMessage = null)
    {
        if (conversationSession is null ||
            agentCoordinator is null ||
            agentCoordinator.IsRunning ||
            isClosed)
        {
            return;
        }

        string pendingInput = overrideMessage ?? ChatInput.Text;
        string normalizedInput;
        try
        {
            normalizedInput = conversationSession.CreateRequest(pendingInput).UserMessage;
        }
        catch (ArgumentException exception)
        {
            StatusText.Text = exception.Message;
            ChatInput.Focus();
            return;
        }

        autoScrollPinned = true;
        Border userCard = AddChatCard("You", normalizedInput, isUser: true);
        if (overrideMessage is null)
        {
            ChatInput.Clear();
        }
        DisableChat();
        StopButton.Visibility = Visibility.Visible;
        StatusText.Text = $"Agent thinking ({currentSettings.Model})...";

        var cts = new CancellationTokenSource();
        currentChatCts = cts;
        Interlocked.Increment(ref activeOperations);

        var toolCards = new Dictionary<string, (Expander Expander, TextBlock Header, TextBlock Body)>(StringComparer.Ordinal);

        try
        {
            AgentRunResult result = await agentCoordinator.RunAsync(
                normalizedInput,
                autoRunEnabled: currentSettings.AutoRunAgentActions,
                restoreRedactedToolArguments: currentSettings.IsCloudProvider && currentSettings.RedactCloudMetadata,
                requestApprovalAsync: (req, ct) => ShowInlineApprovalCardAsync(ChatHistoryPanel, ConversationScrollViewer, req, ct),
                onEvent: evt => HandleAgentUiEvent(ChatHistoryPanel, ConversationScrollViewer, toolCards, evt),
                activeAuditReport: liveScanReport ?? driveAuditReport,
                cancellationToken: cts.Token,
                providerSummary: GetProviderSummaryLabel(currentSettings));

            if (isClosed || cts.IsCancellationRequested)
            {
                return;
            }

            AddChatCard("Agent", result.AssistantMessage, isUser: false);
            ScrollChatToBottomIfPinned();
            UpdateScrubbedPayloadView();

            if (result.TotalFreedBytes > 0)
            {
                AddSessionFreedBytes(result.TotalFreedBytes);
            }

            SaveCurrentSessionToHistory();

            if (result.ShowDeletionSafetyReminder && result.ToolCallsExecuted == 0)
            {
                AddChatCard(
                    "Verified safety boundary",
                    result.DeletionSafetySummary,
                    isUser: false,
                    isWarning: true);
            }

            StatusText.Text = result.ToolCallsExecuted > 0
                ? $"Agent finished · {result.ToolCallsExecuted} tool call(s)"
                : "Agent ready · Verify before deleting";
        }
        catch (OperationCanceledException)
        {
            if (!isClosed)
            {
                AddChatCard("Stopped", "Agent run canceled.", isUser: false, isWarning: true);
                if (overrideMessage is null && string.IsNullOrEmpty(ChatInput.Text))
                {
                    ChatInput.Text = pendingInput;
                }
                StatusText.Text = "Agent stopped";
            }
        }
        catch (Exception exception) when (
            exception is LlmConnectionException or LlmTimeoutException or LlmResponseException)
        {
            if (!isClosed)
            {
                ChatHistoryPanel.Children.Remove(userCard);
                if (overrideMessage is null)
                {
                    ChatInput.Text = pendingInput;
                }
                AddChatCard("Could not send", exception.Message, isUser: false, isWarning: true);
                StatusText.Text = "Agent failed — retry when ready";
            }
        }
        catch (Exception exception)
        {
            if (!isClosed)
            {
                AddChatCard("Agent error", exception.Message, isUser: false, isWarning: true);
                StatusText.Text = "Agent error";
            }
        }
        finally
        {
            cts.Dispose();
            if (ReferenceEquals(currentChatCts, cts))
            {
                currentChatCts = null;
            }

            StopButton.Visibility = Visibility.Collapsed;
            if (!isClosed && agentCoordinator is not null)
            {
                EnableChat();
                ChatInput.Focus();
            }

            Interlocked.Decrement(ref activeOperations);
            TryDisposeResources();
        }
    }

    private void HandleAgentUiEvent(
        StackPanel targetPanel,
        ScrollViewer scroller,
        Dictionary<string, (Expander Expander, TextBlock Header, TextBlock Body)> toolCards,
        AgentUiEvent evt)
    {
        if (isClosed)
        {
            return;
        }

        _ = Dispatcher.InvokeAsync(() =>
        {
            if (isClosed)
            {
                return;
            }

            switch (evt.Kind)
            {
                case AgentUiEventKind.StepStatus:
                    StatusText.Text = evt.Message;
                    break;

                case AgentUiEventKind.ToolStarted when evt.ToolCall is not null:
                {
                    targetPanel.Visibility = Visibility.Visible;
                    if (ReferenceEquals(targetPanel, ChatHistoryPanel))
                    {
                        ChatWelcomeCard.Visibility = Visibility.Collapsed;
                    }

                    var headerText = new TextBlock
                    {
                        Text = $"⟳ Running {evt.ToolCall.ToolName}...",
                        FontFamily = new FontFamily("Cascadia Mono, Consolas, Courier New"),
                        FontSize = 11,
                        Foreground = new SolidColorBrush(Color.FromRgb(0x79, 0xB8, 0xFF))
                    };

                    var bodyText = new TextBlock
                    {
                        Text = $"Args: {evt.ToolCall.ArgumentsJson}",
                        FontFamily = new FontFamily("Cascadia Mono, Consolas, Courier New"),
                        FontSize = 10.5,
                        Foreground = new SolidColorBrush(Color.FromRgb(0x9B, 0x9B, 0xA3)),
                        TextWrapping = TextWrapping.Wrap,
                        Margin = new Thickness(0, 5, 0, 0)
                    };

                    var expander = new Expander
                    {
                        Header = headerText,
                        Content = bodyText,
                        IsExpanded = false,
                        Foreground = new SolidColorBrush(Color.FromRgb(0x9B, 0x9B, 0xA3))
                    };

                    var card = new Border
                    {
                        Background = new SolidColorBrush(Color.FromRgb(0x16, 0x18, 0x1F)),
                        BorderBrush = new SolidColorBrush(Color.FromRgb(0x28, 0x2E, 0x3D)),
                        BorderThickness = new Thickness(1),
                        CornerRadius = new CornerRadius(5),
                        Padding = new Thickness(8, 5, 8, 5),
                        Margin = new Thickness(0, 0, 0, 6),
                        Child = expander
                    };

                    toolCards[evt.ToolCall.Id] = (expander, headerText, bodyText);
                    targetPanel.Children.Add(card);
                    if (ReferenceEquals(scroller, ConversationScrollViewer)) ScrollChatToBottomIfPinned();
                    else scroller.ScrollToEnd();
                    break;
                }

                case AgentUiEventKind.ToolCompleted when evt.ToolCall is not null && evt.ToolResult is not null:
                {
                    AgentToolResult res = evt.ToolResult;
                    string icon = res.WasDenied ? "⊘" : res.Success ? "✓" : "✕";
                    Color color = res.WasDenied
                        ? Color.FromRgb(0xD2, 0x99, 0x22)
                        : res.Success
                            ? Color.FromRgb(0x3F, 0xB9, 0x50)
                            : Color.FromRgb(0xF8, 0x51, 0x49);

                    string firstLine = res.Output.Replace("\r", string.Empty, StringComparison.Ordinal)
                        .Split('\n', StringSplitOptions.RemoveEmptyEntries)
                        .FirstOrDefault() ?? (res.Success ? "done" : "failed");
                    if (firstLine.Length > 48)
                    {
                        firstLine = firstLine[..48] + "…";
                    }

                    string summaryHeader = $"{icon} {evt.ToolCall.ToolName} · {firstLine} ({evt.DurationMs}ms)";

                    if (toolCards.TryGetValue(evt.ToolCall.Id, out var entry))
                    {
                        entry.Header.Text = summaryHeader;
                        entry.Header.Foreground = new SolidColorBrush(color);
                        entry.Body.Text = $"Args: {evt.ToolCall.ArgumentsJson}\n\nOutput:\n{res.Output}";
                    }
                    else
                    {
                        targetPanel.Visibility = Visibility.Visible;
                        var card = new Border
                        {
                            Background = new SolidColorBrush(Color.FromRgb(0x16, 0x18, 0x1F)),
                            BorderBrush = new SolidColorBrush(Color.FromRgb(0x28, 0x2E, 0x3D)),
                            BorderThickness = new Thickness(1),
                            CornerRadius = new CornerRadius(5),
                            Padding = new Thickness(8, 5, 8, 5),
                            Margin = new Thickness(0, 0, 0, 6),
                            Child = new TextBlock
                            {
                                Text = summaryHeader,
                                FontFamily = new FontFamily("Cascadia Mono, Consolas, Courier New"),
                                FontSize = 11,
                                Foreground = new SolidColorBrush(color)
                            }
                        };
                        targetPanel.Children.Add(card);
                    }

                    if (ReferenceEquals(scroller, ConversationScrollViewer)) ScrollChatToBottomIfPinned();
                    else scroller.ScrollToEnd();
                    break;
                }

                case AgentUiEventKind.AssistantText:
                    AddChatCardToPanel(targetPanel, scroller, "Agent", evt.Message, isUser: false);
                    break;
            }
        });
    }

    private Task<bool> ShowInlineApprovalCardAsync(
        StackPanel targetPanel,
        ScrollViewer scroller,
        AgentToolApprovalRequest req,
        CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        pendingApprovalTcs = tcs;

        CancellationTokenRegistration reg = ct.Register(() => tcs.TrySetCanceled(ct));

        _ = Dispatcher.InvokeAsync(() =>
        {
            if (isClosed || ct.IsCancellationRequested)
            {
                tcs.TrySetCanceled(ct);
                return;
            }

            targetPanel.Visibility = Visibility.Visible;
            if (ReferenceEquals(targetPanel, ChatHistoryPanel))
            {
                ChatWelcomeCard.Visibility = Visibility.Collapsed;
            }

            var stack = new StackPanel();

            var topRow = new Grid { Margin = new Thickness(0, 0, 0, 4) };
            topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var titleTb = new TextBlock
            {
                Text = req.Title,
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Color.FromRgb(0xF0, 0xE6, 0xD2)),
                TextWrapping = TextWrapping.Wrap
            };
            Grid.SetColumn(titleTb, 0);
            topRow.Children.Add(titleTb);

            var badge = new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(0x2D, 0x22, 0x12)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(0x7A, 0x5C, 0x22)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(3),
                Padding = new Thickness(6, 1, 6, 1),
                Margin = new Thickness(8, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = req.RiskLabel,
                    FontSize = 10,
                    FontFamily = new FontFamily("Cascadia Mono, Consolas, Courier New"),
                    Foreground = new SolidColorBrush(Color.FromRgb(0xF0, 0xB8, 0x5B))
                }
            };
            Grid.SetColumn(badge, 1);
            topRow.Children.Add(badge);
            stack.Children.Add(topRow);

            stack.Children.Add(new TextBlock
            {
                Text = req.Summary,
                FontSize = 11.2,
                Foreground = new SolidColorBrush(Color.FromRgb(0xB8, 0xB8, 0xC2)),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 6)
            });

            var targetBox = new TextBox
            {
                Text = req.CommandOrTarget,
                IsReadOnly = true,
                Background = new SolidColorBrush(Color.FromRgb(0x11, 0x11, 0x15)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(0x2C, 0x2C, 0x34)),
                BorderThickness = new Thickness(1),
                Foreground = new SolidColorBrush(Color.FromRgb(0x9F, 0xD6, 0xA8)),
                FontFamily = new FontFamily("Cascadia Mono, Consolas, Courier New"),
                FontSize = 11,
                Padding = new Thickness(7, 5, 7, 5),
                MaxHeight = 110,
                TextWrapping = TextWrapping.Wrap,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Margin = new Thickness(0, 0, 0, 8)
            };
            stack.Children.Add(targetBox);

            var btnRow = new StackPanel { Orientation = Orientation.Horizontal };
            var approveBtn = new Button
            {
                Content = "Approve & Run",
                Style = (Style)FindResource("SuccessActionButtonStyle"),
                Margin = new Thickness(0, 0, 8, 0)
            };
            var denyBtn = new Button
            {
                Content = "Deny",
                Style = (Style)FindResource("SubtleButtonStyle")
            };
            var statusLabel = new TextBlock
            {
                FontSize = 11,
                FontFamily = new FontFamily("Cascadia Mono, Consolas, Courier New"),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(8, 0, 0, 0),
                Visibility = Visibility.Collapsed
            };

            void Resolve(bool decision)
            {
                approveBtn.IsEnabled = false;
                denyBtn.IsEnabled = false;
                statusLabel.Text = decision ? "Approved" : "Denied";
                statusLabel.Foreground = new SolidColorBrush(decision
                    ? Color.FromRgb(0x3F, 0xB9, 0x50)
                    : Color.FromRgb(0xD2, 0x99, 0x22));
                statusLabel.Visibility = Visibility.Visible;
                tcs.TrySetResult(decision);
            }

            approveBtn.Click += (_, _) => Resolve(true);
            denyBtn.Click += (_, _) => Resolve(false);

            btnRow.Children.Add(approveBtn);
            btnRow.Children.Add(denyBtn);
            btnRow.Children.Add(statusLabel);
            stack.Children.Add(btnRow);

            var card = new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(0x1E, 0x1D, 0x19)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(0x7A, 0x5C, 0x22)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(10, 9, 10, 9),
                Margin = new Thickness(0, 0, 0, 7),
                Child = stack
            };

            targetPanel.Children.Add(card);
            if (ReferenceEquals(scroller, ConversationScrollViewer)) ScrollChatToBottomIfPinned();
            else scroller.ScrollToEnd();
        });

        tcs.Task.ContinueWith(_ =>
        {
            reg.Dispose();
            if (ReferenceEquals(pendingApprovalTcs, tcs))
            {
                pendingApprovalTcs = null;
            }
        }, TaskScheduler.Default);

        return tcs.Task;
    }

    private void AddFocusSwitchDivider(string path)
    {
        ChatWelcomeCard.Visibility = Visibility.Collapsed;
        ChatHistoryPanel.Visibility = Visibility.Visible;
        var divider = new Border
        {
            Background = new SolidColorBrush(Color.FromRgb(0x16, 0x1A, 0x22)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0x2A, 0x35, 0x48)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(3),
            Padding = new Thickness(8, 4, 8, 4),
            Margin = new Thickness(0, 2, 0, 6),
            Child = new TextBlock
            {
                Text = $"Switched focus -> {path}",
                FontFamily = new FontFamily("Cascadia Mono, Consolas, Courier New"),
                FontSize = 10.5,
                Foreground = new SolidColorBrush(Color.FromRgb(0x88, 0xB4, 0xE6)),
                TextTrimming = TextTrimming.CharacterEllipsis
            }
        };
        ChatHistoryPanel.Children.Add(divider);
        ScrollChatToBottomIfPinned();
    }

    private Border AddChatCard(string heading, string content, bool isUser, bool isWarning = false) =>
        AddChatCardToPanel(ChatHistoryPanel, ConversationScrollViewer, heading, content, isUser, isWarning);

    private Border AddChatCardToPanel(
        StackPanel targetPanel,
        ScrollViewer scroller,
        string heading,
        string content,
        bool isUser,
        bool isWarning = false)
    {
        if (ReferenceEquals(targetPanel, ChatHistoryPanel))
        {
            ChatWelcomeCard.Visibility = Visibility.Collapsed;
        }
        targetPanel.Visibility = Visibility.Visible;

        Color bg = isWarning
            ? Color.FromRgb(0x2D, 0x25, 0x1A)
            : isUser
                ? Color.FromRgb(0x1E, 0x27, 0x36)
                : Color.FromRgb(0x1C, 0x1C, 0x21);

        Color border = isWarning
            ? Color.FromRgb(0x7A, 0x5C, 0x22)
            : isUser
                ? Color.FromRgb(0x2F, 0x42, 0x5E)
                : Color.FromRgb(0x2B, 0x2B, 0x33);

        var body = new StackPanel();
        var headerGrid = new Grid { Margin = new Thickness(0, 0, 0, 4) };
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var headingBlock = new TextBlock
        {
            Text = heading,
            FontSize = 10.8,
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(isUser
                ? Color.FromRgb(0x88, 0xB4, 0xE6)
                : Color.FromRgb(0x9B, 0x9B, 0xA3)),
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(headingBlock, 0);
        headerGrid.Children.Add(headingBlock);

        if (!isUser)
        {
            var copyBtn = new Button
            {
                Content = "Copy",
                Style = (Style)FindResource("IconButtonStyle"),
                Padding = new Thickness(5, 1, 5, 1),
                FontSize = 10
            };
            copyBtn.Click += (_, _) =>
            {
                try
                {
                    Clipboard.SetText(content);
                    copyBtn.Content = "Copied";
                }
                catch { }
            };
            Grid.SetColumn(copyBtn, 1);
            headerGrid.Children.Add(copyBtn);
        }

        body.Children.Add(headerGrid);
        body.Children.Add(MarkdownBlockRenderer.BuildBlocks(content));

        var card = new Border
        {
            Background = new SolidColorBrush(bg),
            BorderBrush = new SolidColorBrush(border),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(10, 8, 10, 8),
            Margin = isUser ? new Thickness(28, 0, 0, 7) : new Thickness(0, 0, 0, 7),
            Child = body
        };

        targetPanel.Children.Add(card);
        if (ReferenceEquals(scroller, ConversationScrollViewer)) ScrollChatToBottomIfPinned();
        else scroller.ScrollToEnd();
        return card;
    }

    private void ResetConversationHistory()
    {
        conversationSession = null;
        chatCoordinator = null;
        agentCoordinator = null;
        activeSessionId = Guid.NewGuid().ToString("N");
        activeSessionCreatedUtc = DateTime.UtcNow;
        DisableChat();
        ChatInput.Clear();
        ChatHistoryPanel.Children.Clear();
        ChatHistoryPanel.Visibility = Visibility.Collapsed;
        ChatWelcomeCard.Visibility = Visibility.Visible;
    }

    private async void SettingsSetupWizardButton_Click(object sender, RoutedEventArgs e)
    {
        if (isSetupRunning || isClosed)
        {
            return;
        }

        int exitCode = await LaunchAdjacentSetupAsync("--change-model");
        if (isClosed)
        {
            return;
        }

        if (exitCode == 0)
        {
            currentSettings = settingsStore.Load();
            activeProviderSettings = null;
            UpdateProviderPill(currentSettings);
            PopulateSettingsUi(currentSettings);
        }
    }

    private async Task<int> LaunchAdjacentSetupAsync(string arguments)
    {
        string? setupExePath = OllamaSetupStatusService.GetAdjacentSetupExePath();
        if (string.IsNullOrEmpty(setupExePath) || !File.Exists(setupExePath))
        {
            ShowAnalysisFailure("Setup utility missing", "DiskAssistant.Setup.exe was not found adjacent to DiskAssistant.exe.");
            return -1;
        }

        isSetupRunning = true;
        try
        {
            using var process = Process.Start(new ProcessStartInfo
            {
                FileName = setupExePath,
                Arguments = arguments,
                UseShellExecute = true
            });

            if (process is null)
            {
                return -1;
            }

            await process.WaitForExitAsync();
            return process.ExitCode;
        }
        catch (Exception exception)
        {
            ShowAnalysisFailure("Setup error", exception.Message);
            return -1;
        }
        finally
        {
            isSetupRunning = false;
        }
    }

    private void ShowSetupRequiredState()
    {
        DisableChat();
        StatusText.Text = "Ollama setup required";
        SummaryText.Text = "Local Ollama or the selected model is not installed yet. Click the provider pill or gear icon to set up Ollama or add a cloud API key.";
    }

    private void ShowAnalysisFailure(string heading, string details)
    {
        DisableChat();
        StatusText.Text = heading;
        SummaryText.Text = $"{heading}: {details}";
    }

    private void ShowFatalLaunchError(string message)
    {
        ItemTitleText.Text = "WinDirStat AI Companion";
        VerdictTitleText.Text = "Unable to inspect item";
        VerdictTargetText.Text = "No valid selection or context received";
        SummaryText.Text = message;
        StatusText.Text = "Launch error";
        DisableChat();
    }

    private void DisableChat()
    {
        ChatInput.IsEnabled = false;
        SendButton.IsEnabled = false;
        ChipDriveBloat.IsEnabled = false;
        ChipSafeDelete.IsEnabled = false;
        ChipFindDuplicates.IsEnabled = false;
        ChipCleanSafely.IsEnabled = false;
        ChipComparePrev.IsEnabled = false;
    }

    private void EnableChat()
    {
        bool canChat = agentCoordinator is not null &&
            !agentCoordinator.IsRunning &&
            !isClosed &&
            !isSetupRunning;
        ChatInput.IsEnabled = canChat;
        SendButton.IsEnabled = canChat;
        ChipDriveBloat.IsEnabled = canChat;
        ChipSafeDelete.IsEnabled = canChat;
        ChipFindDuplicates.IsEnabled = canChat;
        ChipCleanSafely.IsEnabled = canChat;
        ChipComparePrev.IsEnabled = canChat;
    }

    private static string GetProviderSummaryLabel(AppSettings settings) =>
        settings.IsCloudProvider
            ? $"Cloud API ({GetShortProviderName(settings)} · {settings.Model})"
            : $"Local Ollama ({settings.Model})";

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape)
        {
            return;
        }

        if (SettingsView.Visibility == Visibility.Visible || HistoryView.Visibility == Visibility.Visible)
        {
            CloseAuxiliaryViews();
            e.Handled = true;
            return;
        }

        if (ConfirmExecuteBanner.Visibility == Visibility.Visible)
        {
            ConfirmExecuteBanner.Visibility = Visibility.Collapsed;
            e.Handled = true;
            return;
        }

        if (PayloadDrawer.Visibility == Visibility.Visible)
        {
            PayloadDrawer.Visibility = Visibility.Collapsed;
            e.Handled = true;
            return;
        }

        if (PinButton.IsChecked != true && DockButton.IsChecked != true)
        {
            Close();
            e.Handled = true;
        }
    }

    private void CancelOngoingAnalysis()
    {
        try { currentAnalysisCts?.Cancel(); } catch { }
        currentAnalysisCts = null;
    }

    private void CancelOngoingChat()
    {
        try { pendingApprovalTcs?.TrySetCanceled(); } catch { }
        try { currentChatCts?.Cancel(); } catch { }
        currentChatCts = null;
    }

    private static bool TryIsLoopbackEndpoint(string endpoint) =>
        Uri.TryCreate(endpoint, UriKind.Absolute, out Uri? uri) && uri.IsLoopback;

    private static string GetShortProviderName(AppSettings settings) =>
        settings.ProviderType == LlmProviderType.Anthropic
            ? "Anthropic"
            : ProviderPreset.InferPresetId(settings) switch
            {
                "gemini" => "Gemini",
                "openai" => "OpenAI",
                "groq" => "Groq",
                "openrouter" => "OpenRouter",
                _ => "Cloud API"
            };

    private static string FormatImportance(string importance) =>
        string.IsNullOrWhiteSpace(importance)
            ? "Unknown"
            : CultureInfo.InvariantCulture.TextInfo.ToTitleCase(importance.Trim().ToLowerInvariant());

    private static string FormatBytes(long bytes)
    {
        string[] units = ["B", "KiB", "MiB", "GiB", "TiB"];
        double value = Math.Max(0, bytes);
        int unitIndex = 0;

        while (value >= 1024 && unitIndex < units.Length - 1)
        {
            value /= 1024;
            unitIndex++;
        }

        return string.Format(CultureInfo.CurrentCulture, "{0:0.##} {1}", value, units[unitIndex]);
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        IntPtr windowHandle = new WindowInteropHelper(this).Handle;
        int darkModeEnabled = 1;

        if (DwmSetWindowAttribute(windowHandle, DwmUseImmersiveDarkMode, ref darkModeEnabled, sizeof(int)) != 0)
        {
            DwmSetWindowAttribute(windowHandle, DwmUseImmersiveDarkModeBefore20H1, ref darkModeEnabled, sizeof(int));
        }

        int caption = 0x00211D1D;
        int text = 0x00EFECEC;
        int border = 0x00332E2E;

        DwmSetWindowAttribute(windowHandle, DwmCaptionColor, ref caption, sizeof(int));
        DwmSetWindowAttribute(windowHandle, DwmTextColor, ref text, sizeof(int));
        DwmSetWindowAttribute(windowHandle, DwmBorderColor, ref border, sizeof(int));
    }

    protected override void OnClosed(EventArgs e)
    {
        isClosed = true;
        SaveCurrentSessionToHistory();
        CancelOngoingAnalysis();
        CancelOngoingChat();
        dockController?.Dispose();
        dockController = null;
        ILlmProvider? providerToRelease = llmProvider;
        llmProvider = null;
        if (providerToRelease is not null)
        {
            _ = ReleaseAndDisposeProviderAsync(providerToRelease);
        }
        TryDisposeResources();
        base.OnClosed(e);
    }

    private static async Task ReleaseAndDisposeProviderAsync(ILlmProvider provider)
    {
        try
        {
            using var releaseTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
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
