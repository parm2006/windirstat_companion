using System.Runtime.InteropServices;

namespace DiskAssistant.Services;

public readonly record struct WindowPoint(double Left, double Top);

public static class WindowPlacementHelper
{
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
}
