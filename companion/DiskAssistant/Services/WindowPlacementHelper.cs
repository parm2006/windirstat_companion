using System.Runtime.InteropServices;

namespace DiskAssistant.Services;

public readonly record struct WindowPoint(double Left, double Top);

public readonly record struct PixelRect(int Left, int Top, int Right, int Bottom)
{
    public int Width => Math.Max(0, Right - Left);
    public int Height => Math.Max(0, Bottom - Top);
}

public sealed record DockedPanelLayout(
    PixelRect OwnerTargetRect,
    PixelRect PanelTargetRect,
    bool ShouldResizeOwner);

public static class WindowPlacementHelper
{
    public const int DefaultMinPanelWidth = 360;

    private const uint MonitorDefaultToNearest = 2;

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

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
    private static extern IntPtr MonitorFromPoint(NativePoint pt, uint dwFlags);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MonitorInfo lpmi);

    public static WindowPoint ComputeAnchoredPosition(
        double cursorX,
        double cursorY,
        double windowWidth,
        double windowHeight,
        double workLeft,
        double workTop,
        double workWidth,
        double workHeight,
        double offset = 14)
    {
        double safeWidth = Math.Max(1, windowWidth);
        double safeHeight = Math.Max(1, windowHeight);

        double preferredLeft = cursorX + offset;
        double preferredTop = cursorY + offset;

        if (preferredLeft + safeWidth > workLeft + workWidth)
        {
            double flippedLeft = cursorX - safeWidth - offset;
            preferredLeft = flippedLeft >= workLeft
                ? flippedLeft
                : workLeft + workWidth - safeWidth;
        }

        if (preferredTop + safeHeight > workTop + workHeight)
        {
            double flippedTop = cursorY - safeHeight - offset;
            preferredTop = flippedTop >= workTop
                ? flippedTop
                : workTop + workHeight - safeHeight;
        }

        double maxLeft = Math.Max(workLeft, workLeft + workWidth - safeWidth);
        double maxTop = Math.Max(workTop, workTop + workHeight - safeHeight);

        double clampedLeft = Math.Clamp(preferredLeft, workLeft, maxLeft);
        double clampedTop = Math.Clamp(preferredTop, workTop, maxTop);

        return new WindowPoint(clampedLeft, clampedTop);
    }

    public static bool TryGetMonitorWorkAreaForPhysicalPoint(
        int physicalX,
        int physicalY,
        double dpiScaleX,
        double dpiScaleY,
        out double workLeft,
        out double workTop,
        out double workWidth,
        out double workHeight)
    {
        double scaleX = dpiScaleX > 0 ? dpiScaleX : 1.0;
        double scaleY = dpiScaleY > 0 ? dpiScaleY : 1.0;

        IntPtr monitor = MonitorFromPoint(
            new NativePoint { X = physicalX, Y = physicalY },
            MonitorDefaultToNearest);

        if (monitor != IntPtr.Zero)
        {
            var info = new MonitorInfo { CbSize = Marshal.SizeOf<MonitorInfo>() };
            if (GetMonitorInfo(monitor, ref info))
            {
                workLeft = info.RcWork.Left / scaleX;
                workTop = info.RcWork.Top / scaleY;
                workWidth = (info.RcWork.Right - info.RcWork.Left) / scaleX;
                workHeight = (info.RcWork.Bottom - info.RcWork.Top) / scaleY;
                return true;
            }
        }

        workLeft = 0;
        workTop = 0;
        workWidth = 0;
        workHeight = 0;
        return false;
    }

    public static DockedPanelLayout ComputeDockedLayout(
        PixelRect ownerRect,
        PixelRect workArea,
        int desiredPanelWidth,
        int minOwnerWidth,
        bool ownerWasMaximized,
        int minPanelWidth = DefaultMinPanelWidth)
    {
        int safeWorkWidth = Math.Max(200, workArea.Width);
        int safeWorkHeight = Math.Max(200, workArea.Height);
        int clampedMinPanel = Math.Clamp(minPanelWidth, 240, safeWorkWidth / 2);
        int maxPanelWidth = Math.Max(clampedMinPanel, (int)(safeWorkWidth * 0.45));
        int panelWidth = Math.Clamp(desiredPanelWidth, clampedMinPanel, maxPanelWidth);
        int safeMinOwnerWidth = Math.Clamp(minOwnerWidth, 320, Math.Max(320, safeWorkWidth - clampedMinPanel));

        if (ownerWasMaximized)
        {
            int ownerWidth = Math.Max(safeMinOwnerWidth, safeWorkWidth - panelWidth);
            if (ownerWidth + panelWidth > safeWorkWidth)
            {
                panelWidth = Math.Max(240, safeWorkWidth - ownerWidth);
            }

            int ownerRight = workArea.Left + ownerWidth;
            return new DockedPanelLayout(
                OwnerTargetRect: new PixelRect(workArea.Left, workArea.Top, ownerRight, workArea.Bottom),
                PanelTargetRect: new PixelRect(ownerRight, workArea.Top, workArea.Right, workArea.Bottom),
                ShouldResizeOwner: true);
        }

        int ownerTop = Math.Clamp(ownerRect.Top, workArea.Top, Math.Max(workArea.Top, workArea.Bottom - 200));
        int ownerBottom = Math.Clamp(ownerRect.Bottom, ownerTop + 200, workArea.Bottom);
        if (ownerBottom - ownerTop > safeWorkHeight)
        {
            ownerTop = workArea.Top;
            ownerBottom = workArea.Bottom;
        }

        // If there's ample space on the right, snap without resizing WinDirStat.
        if (ownerRect.Left >= workArea.Left &&
            ownerRect.Right + panelWidth <= workArea.Right)
        {
            var panelRect = new PixelRect(
                ownerRect.Right,
                ownerTop,
                ownerRect.Right + panelWidth,
                ownerBottom);
            return new DockedPanelLayout(
                OwnerTargetRect: ownerRect,
                PanelTargetRect: panelRect,
                ShouldResizeOwner: false);
        }

        // Squish/shift owner so both fit side-by-side inside workArea.
        int currentOwnerWidth = Math.Max(safeMinOwnerWidth, ownerRect.Width);
        int targetOwnerLeft = Math.Clamp(ownerRect.Left, workArea.Left, Math.Max(workArea.Left, workArea.Right - safeMinOwnerWidth - clampedMinPanel));

        int availableFromOwnerLeft = workArea.Right - targetOwnerLeft;
        if (currentOwnerWidth + panelWidth > availableFromOwnerLeft)
        {
            // First try shifting owner left toward workArea.Left before shrinking its width too aggressively.
            int desiredTotal = currentOwnerWidth + panelWidth;
            if (desiredTotal <= safeWorkWidth)
            {
                targetOwnerLeft = Math.Max(workArea.Left, workArea.Right - desiredTotal);
            }
            else
            {
                targetOwnerLeft = workArea.Left;
                int remainingForOwner = safeWorkWidth - panelWidth;
                if (remainingForOwner >= safeMinOwnerWidth)
                {
                    currentOwnerWidth = remainingForOwner;
                }
                else
                {
                    currentOwnerWidth = safeMinOwnerWidth;
                    panelWidth = Math.Max(240, safeWorkWidth - currentOwnerWidth);
                }
            }
        }

        int finalOwnerRight = targetOwnerLeft + currentOwnerWidth;
        var squishedOwner = new PixelRect(targetOwnerLeft, ownerTop, finalOwnerRight, ownerBottom);
        var dockedPanel = new PixelRect(finalOwnerRight, ownerTop, Math.Min(workArea.Right, finalOwnerRight + panelWidth), ownerBottom);

        return new DockedPanelLayout(
            OwnerTargetRect: squishedOwner,
            PanelTargetRect: dockedPanel,
            ShouldResizeOwner: true);
    }
}
