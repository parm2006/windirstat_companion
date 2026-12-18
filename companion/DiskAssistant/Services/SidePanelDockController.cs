using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;

namespace DiskAssistant.Services;

public sealed class SidePanelDockController : IDisposable
{
    private const int DefaultPanelWidthDip = 450;
    private const int MinOwnerWidthPx = 620;
    private const int SwShowMaximized = 3;
    private const int SwRestore = 9;
    private const int GwlHwndParent = -8;
    private const int DwmwaExtendedFrameBounds = 9;

    private const uint MonitorDefaultToNearest = 2;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoSize = 0x0001;

    private const uint EventObjectDestroy = 0x8001;
    private const uint EventObjectLocationChange = 0x800B;
    private const uint EventSystemMinimizeStart = 0x0016;
    private const uint EventSystemMinimizeEnd = 0x0017;
    private const uint WineventOutOfContext = 0x0000;

    private readonly Window panelWindow;
    private readonly DispatcherTimer syncTimer;
    private IntPtr ownerHwnd;
    private IntPtr panelHwnd;
    private IntPtr winEventHook;
    private IntPtr minimizeEventHook;
    private WinEventDelegate? winEventDelegate;

    private PixelRect? originalOwnerRect;
    private bool originalOwnerWasMaximized;
    private bool didSquishOwner;
    private double desiredPanelWidthDip = DefaultPanelWidthDip;
    private PixelRect lastOwnerVisualRect;
    private bool isApplyingLayout;
    private bool isDocked;
    private bool isDisposed;

    public event Action? OwnerClosed;

    public SidePanelDockController(Window panelWindow)
    {
        this.panelWindow = panelWindow ?? throw new ArgumentNullException(nameof(panelWindow));
        syncTimer = new DispatcherTimer(DispatcherPriority.Background, panelWindow.Dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(250)
        };
        syncTimer.Tick += (_, _) => PollOwnerWindowState();
    }

    public bool IsDocked => isDocked && !isDisposed && ownerHwnd != IntPtr.Zero && IsWindow(ownerHwnd);

    public bool Attach(IntPtr targetOwnerHwnd)
    {
        if (isDisposed || targetOwnerHwnd == IntPtr.Zero || !IsWindow(targetOwnerHwnd))
        {
            return false;
        }

        panelHwnd = new WindowInteropHelper(panelWindow).Handle;
        if (panelHwnd == IntPtr.Zero || targetOwnerHwnd == panelHwnd)
        {
            return false;
        }

        if (ownerHwnd != targetOwnerHwnd)
        {
            DetachHooksOnly();
            ownerHwnd = targetOwnerHwnd;

            originalOwnerWasMaximized = IsZoomed(ownerHwnd);
            if (!originalOwnerWasMaximized && TryGetWindowRect(ownerHwnd, out PixelRect initialRect))
            {
                originalOwnerRect = initialRect;
            }
            else
            {
                originalOwnerRect = null;
            }

            didSquishOwner = false;
            AttachHooks();
        }

        isDocked = true;
        SetOwnerRelationship(panelHwnd, ownerHwnd);
        SyncLayout(allowSquishOwner: true);
        syncTimer.Start();
        return true;
    }

    public void UpdatePanelWidthFromUser(double actualWidthDip)
    {
        if (!isDocked || isApplyingLayout || actualWidthDip < 300)
        {
            return;
        }

        desiredPanelWidthDip = actualWidthDip;
    }

    public void UndockAndRestoreOwner()
    {
        if (!isDocked)
        {
            return;
        }

        isDocked = false;
        syncTimer.Stop();
        DetachHooksOnly();

        if (panelHwnd != IntPtr.Zero)
        {
            SetOwnerRelationship(panelHwnd, IntPtr.Zero);
        }

        RestoreOwnerIfNeeded();
        ownerHwnd = IntPtr.Zero;
    }

    public void SyncLayout(bool allowSquishOwner)
    {
        if (!IsDocked || isApplyingLayout)
        {
            return;
        }

        if (IsIconic(ownerHwnd))
        {
            if (panelWindow.WindowState != WindowState.Minimized)
            {
                isApplyingLayout = true;
                try
                {
                    panelWindow.WindowState = WindowState.Minimized;
                }
                finally
                {
                    isApplyingLayout = false;
                }
            }
            return;
        }

        if (panelWindow.WindowState == WindowState.Minimized)
        {
            isApplyingLayout = true;
            try
            {
                panelWindow.WindowState = WindowState.Normal;
            }
            finally
            {
                isApplyingLayout = false;
            }
        }

        bool ownerZoomed = IsZoomed(ownerHwnd);
        if (!TryGetVisualRect(ownerHwnd, out PixelRect ownerVisual, out PixelRect ownerFrame))
        {
            return;
        }

        if (!TryGetMonitorWorkArea(ownerHwnd, out PixelRect workArea))
        {
            return;
        }

        double scaleX = GetDpiScaleX();
        int desiredWidthPx = (int)Math.Round(desiredPanelWidthDip * scaleX);
        int minPanelPx = (int)Math.Round(WindowPlacementHelper.DefaultMinPanelWidth * scaleX);

        DockedPanelLayout layout = WindowPlacementHelper.ComputeDockedLayout(
            ownerVisual,
            workArea,
            desiredWidthPx,
            MinOwnerWidthPx,
            ownerZoomed,
            minPanelPx);

        isApplyingLayout = true;
        try
        {
            if (ownerZoomed)
            {
                ShowWindow(ownerHwnd, SwRestore);
                TryGetVisualRect(ownerHwnd, out ownerVisual, out ownerFrame);
            }

            if (layout.ShouldResizeOwner && (allowSquishOwner || ownerZoomed))
            {
                PixelRect compensatedOwner = CompensateFrameForVisualTarget(
                    layout.OwnerTargetRect,
                    ownerVisual,
                    ownerFrame);

                SetWindowPos(
                    ownerHwnd,
                    IntPtr.Zero,
                    compensatedOwner.Left,
                    compensatedOwner.Top,
                    compensatedOwner.Width,
                    compensatedOwner.Height,
                    SwpNoZOrder | SwpNoActivate);

                didSquishOwner = true;
                TryGetVisualRect(ownerHwnd, out ownerVisual, out ownerFrame);
            }

            if (panelHwnd == IntPtr.Zero)
            {
                panelHwnd = new WindowInteropHelper(panelWindow).Handle;
            }

            if (panelHwnd != IntPtr.Zero &&
                TryGetVisualRect(panelHwnd, out PixelRect panelVisual, out PixelRect panelFrame))
            {
                PixelRect targetVisual = layout.PanelTargetRect;
                if (!allowSquishOwner && !ownerZoomed)
                {
                    int panelW = targetVisual.Width;
                    int rightClamped = Math.Min(workArea.Right, ownerVisual.Right + panelW);
                    int leftAligned = Math.Max(workArea.Left, rightClamped - panelW);
                    targetVisual = new PixelRect(leftAligned, ownerVisual.Top, rightClamped, ownerVisual.Bottom);
                }

                PixelRect compensatedPanel = CompensateFrameForVisualTarget(
                    targetVisual,
                    panelVisual,
                    panelFrame);

                SetWindowPos(
                    panelHwnd,
                    IntPtr.Zero,
                    compensatedPanel.Left,
                    compensatedPanel.Top,
                    compensatedPanel.Width,
                    compensatedPanel.Height,
                    SwpNoZOrder | SwpNoActivate);
            }

            lastOwnerVisualRect = ownerVisual;
        }
        finally
        {
            isApplyingLayout = false;
        }
    }

    private void PollOwnerWindowState()
    {
        if (!isDocked || isDisposed)
        {
            return;
        }

        if (ownerHwnd == IntPtr.Zero || !IsWindow(ownerHwnd))
        {
            HandleOwnerDestroyed();
            return;
        }

        if (IsIconic(ownerHwnd) != (panelWindow.WindowState == WindowState.Minimized))
        {
            SyncLayout(allowSquishOwner: false);
            return;
        }

        if (TryGetVisualRect(ownerHwnd, out PixelRect currentVisual, out _) &&
            currentVisual != lastOwnerVisualRect)
        {
            SyncLayout(allowSquishOwner: IsZoomed(ownerHwnd));
        }
    }

    private void HandleOwnerDestroyed()
    {
        isDocked = false;
        syncTimer.Stop();
        DetachHooksOnly();
        ownerHwnd = IntPtr.Zero;
        OwnerClosed?.Invoke();
    }

    private void RestoreOwnerIfNeeded()
    {
        if (ownerHwnd == IntPtr.Zero || !IsWindow(ownerHwnd))
        {
            return;
        }

        if (originalOwnerWasMaximized)
        {
            ShowWindow(ownerHwnd, SwShowMaximized);
        }
        else if (didSquishOwner && originalOwnerRect is PixelRect rect)
        {
            SetWindowPos(
                ownerHwnd,
                IntPtr.Zero,
                rect.Left,
                rect.Top,
                rect.Width,
                rect.Height,
                SwpNoZOrder | SwpNoActivate);
        }
    }

    private void AttachHooks()
    {
        uint threadId = GetWindowThreadProcessId(ownerHwnd, out uint processId);
        if (processId == 0)
        {
            return;
        }

        winEventDelegate = OnWinEvent;
        winEventHook = SetWinEventHook(
            EventObjectDestroy,
            EventObjectLocationChange,
            IntPtr.Zero,
            winEventDelegate,
            processId,
            threadId,
            WineventOutOfContext);

        minimizeEventHook = SetWinEventHook(
            EventSystemMinimizeStart,
            EventSystemMinimizeEnd,
            IntPtr.Zero,
            winEventDelegate,
            processId,
            threadId,
            WineventOutOfContext);
    }

    private void DetachHooksOnly()
    {
        if (winEventHook != IntPtr.Zero)
        {
            UnhookWinEvent(winEventHook);
            winEventHook = IntPtr.Zero;
        }
        if (minimizeEventHook != IntPtr.Zero)
        {
            UnhookWinEvent(minimizeEventHook);
            minimizeEventHook = IntPtr.Zero;
        }
        winEventDelegate = null;
    }

    private void OnWinEvent(
        IntPtr hWinEventHook,
        uint eventType,
        IntPtr hwnd,
        int idObject,
        int idChild,
        uint dwEventThread,
        uint dwmsEventTime)
    {
        if (isDisposed || !isDocked || hwnd != ownerHwnd || idObject != 0)
        {
            return;
        }

        if (eventType == EventObjectDestroy)
        {
            panelWindow.Dispatcher.BeginInvoke(HandleOwnerDestroyed);
            return;
        }

        if (eventType is EventObjectLocationChange or EventSystemMinimizeStart or EventSystemMinimizeEnd)
        {
            if (!isApplyingLayout)
            {
                panelWindow.Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
                {
                    if (isDocked && !isDisposed)
                    {
                        SyncLayout(allowSquishOwner: IsZoomed(ownerHwnd));
                    }
                });
            }
        }
    }

    private double GetDpiScaleX()
    {
        PresentationSource? source = PresentationSource.FromVisual(panelWindow);
        double scale = source?.CompositionTarget?.TransformToDevice.M11 ?? 1.0;
        return scale > 0 ? scale : 1.0;
    }

    private static PixelRect CompensateFrameForVisualTarget(
        PixelRect targetVisual,
        PixelRect currentVisual,
        PixelRect currentFrame)
    {
        int leftMargin = currentVisual.Left - currentFrame.Left;
        int topMargin = currentVisual.Top - currentFrame.Top;
        int rightMargin = currentFrame.Right - currentVisual.Right;
        int bottomMargin = currentFrame.Bottom - currentVisual.Bottom;

        // Guard against unreasonable offsets when a window is minimized or newly created.
        if (leftMargin is < 0 or > 32) leftMargin = 0;
        if (topMargin is < 0 or > 32) topMargin = 0;
        if (rightMargin is < 0 or > 32) rightMargin = 0;
        if (bottomMargin is < 0 or > 32) bottomMargin = 0;

        return new PixelRect(
            targetVisual.Left - leftMargin,
            targetVisual.Top - topMargin,
            targetVisual.Right + rightMargin,
            targetVisual.Bottom + bottomMargin);
    }

    private static bool TryGetVisualRect(IntPtr hwnd, out PixelRect visualRect, out PixelRect frameRect)
    {
        if (!TryGetWindowRect(hwnd, out frameRect))
        {
            visualRect = default;
            return false;
        }

        if (DwmGetWindowAttribute(hwnd, DwmwaExtendedFrameBounds, out NativeRect dwmRect, Marshal.SizeOf<NativeRect>()) == 0)
        {
            visualRect = new PixelRect(dwmRect.Left, dwmRect.Top, dwmRect.Right, dwmRect.Bottom);
            return true;
        }

        visualRect = frameRect;
        return true;
    }

    private static bool TryGetWindowRect(IntPtr hwnd, out PixelRect rect)
    {
        if (GetWindowRect(hwnd, out NativeRect nativeRect))
        {
            rect = new PixelRect(nativeRect.Left, nativeRect.Top, nativeRect.Right, nativeRect.Bottom);
            return true;
        }

        rect = default;
        return false;
    }

    private static bool TryGetMonitorWorkArea(IntPtr hwnd, out PixelRect workArea)
    {
        IntPtr monitor = MonitorFromWindow(hwnd, MonitorDefaultToNearest);
        if (monitor != IntPtr.Zero)
        {
            var info = new MonitorInfo { CbSize = Marshal.SizeOf<MonitorInfo>() };
            if (GetMonitorInfo(monitor, ref info))
            {
                workArea = new PixelRect(info.RcWork.Left, info.RcWork.Top, info.RcWork.Right, info.RcWork.Bottom);
                return true;
            }
        }

        workArea = default;
        return false;
    }

    private static void SetOwnerRelationship(IntPtr childHwnd, IntPtr newOwnerHwnd)
    {
        if (IntPtr.Size == 8)
        {
            SetWindowLongPtr64(childHwnd, GwlHwndParent, newOwnerHwnd);
        }
        else
        {
            SetWindowLong32(childHwnd, GwlHwndParent, newOwnerHwnd.ToInt32());
        }
    }

    public void Dispose()
    {
        if (isDisposed)
        {
            return;
        }

        isDisposed = true;
        UndockAndRestoreOwner();
    }

    private delegate void WinEventDelegate(
        IntPtr hWinEventHook,
        uint eventType,
        IntPtr hwnd,
        int idObject,
        int idChild,
        uint dwEventThread,
        uint dwmsEventTime);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int CbSize;
        public NativeRect RcMonitor;
        public NativeRect RcWork;
        public uint DwFlags;
    }

    [DllImport("user32.dll")]
    private static extern bool IsWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsZoomed(IntPtr hWnd);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetWindowRect(IntPtr hWnd, out NativeRect lpRect);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(
        IntPtr hWnd,
        IntPtr hWndInsertAfter,
        int x,
        int y,
        int cx,
        int cy,
        uint uFlags);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MonitorInfo lpmi);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    private static extern IntPtr SetWinEventHook(
        uint eventMin,
        uint eventMax,
        IntPtr hmodWinEventProc,
        WinEventDelegate lpfnWinEventProc,
        uint idProcess,
        uint idThread,
        uint dwFlags);

    [DllImport("user32.dll")]
    private static extern bool UnhookWinEvent(IntPtr hWinEventHook);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr64(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")]
    private static extern int SetWindowLong32(IntPtr hWnd, int nIndex, int dwNewLong);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(
        IntPtr hwnd,
        int dwAttribute,
        out NativeRect pvAttribute,
        int cbAttribute);
}
