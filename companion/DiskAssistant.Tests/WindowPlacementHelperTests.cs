using DiskAssistant.Services;

namespace DiskAssistant.Tests;

public sealed class WindowPlacementHelperTests
{
    [Fact]
    public void ComputeAnchoredPosition_offsets_down_and_right_when_space_available()
    {
        WindowPoint pos = WindowPlacementHelper.ComputeAnchoredPosition(
            cursorX: 300,
            cursorY: 200,
            windowWidth: 460,
            windowHeight: 540,
            workLeft: 0,
            workTop: 0,
            workWidth: 1920,
            workHeight: 1040);

        Assert.Equal(314, pos.Left);
        Assert.Equal(214, pos.Top);
    }

    [Fact]
    public void ComputeAnchoredPosition_flips_and_clamps_near_bottom_right_edge()
    {
        WindowPoint pos = WindowPlacementHelper.ComputeAnchoredPosition(
            cursorX: 1850,
            cursorY: 980,
            windowWidth: 460,
            windowHeight: 540,
            workLeft: 0,
            workTop: 0,
            workWidth: 1920,
            workHeight: 1040);

        Assert.True(pos.Left >= 0 && pos.Left + 460 <= 1920);
        Assert.True(pos.Top >= 0 && pos.Top + 540 <= 1040);
        Assert.Equal(1850 - 460 - 14, pos.Left);
        Assert.Equal(980 - 540 - 14, pos.Top);
    }

    [Fact]
    public void ComputeAnchoredPosition_handles_negative_secondary_monitor_coordinates()
    {
        WindowPoint pos = WindowPlacementHelper.ComputeAnchoredPosition(
            cursorX: -1200,
            cursorY: 100,
            windowWidth: 460,
            windowHeight: 540,
            workLeft: -1920,
            workTop: 0,
            workWidth: 1920,
            workHeight: 1040);

        Assert.Equal(-1186, pos.Left);
        Assert.Equal(114, pos.Top);
    }
}
