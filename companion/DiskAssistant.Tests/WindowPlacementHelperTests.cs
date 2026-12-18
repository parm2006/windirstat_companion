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

    [Fact]
    public void ComputeDockedLayout_squishes_maximized_owner_to_fit_panel_on_right()
    {
        var workArea = new PixelRect(0, 0, 1920, 1040);
        DockedPanelLayout layout = WindowPlacementHelper.ComputeDockedLayout(
            ownerRect: workArea,
            workArea: workArea,
            desiredPanelWidth: 450,
            minOwnerWidth: 620,
            ownerWasMaximized: true);

        Assert.True(layout.ShouldResizeOwner);
        Assert.Equal(0, layout.OwnerTargetRect.Left);
        Assert.Equal(1470, layout.OwnerTargetRect.Right);
        Assert.Equal(1470, layout.PanelTargetRect.Left);
        Assert.Equal(1920, layout.PanelTargetRect.Right);
        Assert.Equal(1040, layout.PanelTargetRect.Height);
    }

    [Fact]
    public void ComputeDockedLayout_snaps_without_resizing_when_ample_room_exists()
    {
        var workArea = new PixelRect(0, 0, 1920, 1040);
        var owner = new PixelRect(100, 80, 1100, 900);
        DockedPanelLayout layout = WindowPlacementHelper.ComputeDockedLayout(
            ownerRect: owner,
            workArea: workArea,
            desiredPanelWidth: 450,
            minOwnerWidth: 620,
            ownerWasMaximized: false);

        Assert.False(layout.ShouldResizeOwner);
        Assert.Equal(owner, layout.OwnerTargetRect);
        Assert.Equal(1100, layout.PanelTargetRect.Left);
        Assert.Equal(1550, layout.PanelTargetRect.Right);
        Assert.Equal(80, layout.PanelTargetRect.Top);
        Assert.Equal(900, layout.PanelTargetRect.Bottom);
    }

    [Fact]
    public void ComputeDockedLayout_squishes_owner_near_right_edge_respecting_min_width()
    {
        var workArea = new PixelRect(0, 0, 1280, 800);
        var owner = new PixelRect(100, 40, 1260, 780);
        DockedPanelLayout layout = WindowPlacementHelper.ComputeDockedLayout(
            ownerRect: owner,
            workArea: workArea,
            desiredPanelWidth: 450,
            minOwnerWidth: 620,
            ownerWasMaximized: false);

        Assert.True(layout.ShouldResizeOwner);
        Assert.True(layout.OwnerTargetRect.Width >= 620);
        Assert.Equal(layout.OwnerTargetRect.Right, layout.PanelTargetRect.Left);
        Assert.True(layout.PanelTargetRect.Right <= workArea.Right);
    }
}
