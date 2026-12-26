using OtpClipboard.Desktop;
using Xunit;

namespace OtpClipboard.Windows.Tests;

public class SettingsLayoutTests
{
    private static SettingsState OpenState(
        bool firstRun = true,
        bool accessDenied = false,
        bool enableAdvanced = false,
        bool showSample = false,
        bool canChangeStartup = true)
    {
        var state = new SettingsState();
        state.Open(new SettingsModel(
            FirstRun: firstRun,
            Phone: true,
            Outlook: false,
            OtherApps: false,
            Bridge: false,
            RequireUnlock: false,
            ShowPopup: true,
            AutoClear: true,
            StartWithWindows: false,
            CanChangeStartup: canChangeStartup,
            Status: accessDenied ? "Access denied." : "Ready.",
            AccessDenied: accessDenied));

        if (enableAdvanced) state.SetOtherApps(true);
        if (showSample) state.TriggerSample();
        return state;
    }

    [Fact]
    public void StandardDesktopFitsWithinWorkAreaWithoutOverlappingControls()
    {
        var state = OpenState();
        var layout = SettingsLayout.Compute(
            state,
            dpi: 96,
            workLeft: 0, workTop: 0, workRight: 1920, workBottom: 1040,
            nonClientWidth: 16, nonClientHeight: 39, scrollbarWidth: 17);

        Assert.True(layout.WindowWidth <= 1920);
        Assert.True(layout.WindowHeight <= 1040);
        Assert.False(layout.NeedsVerticalScroll);
        Assert.Equal(0, layout.MaxScrollOffset);
        AssertNoOverlaps(layout.ControlRects);
        Assert.DoesNotContain(SettingsLayout.IdAdvancedConfirmCheck, layout.ControlRects.Keys);
        Assert.DoesNotContain(SettingsLayout.IdSampleEdit, layout.ControlRects.Keys);
        Assert.DoesNotContain(SettingsLayout.IdOpenPrivacyButton, layout.ControlRects.Keys);
    }

    [Fact]
    public void SmallScreenClampsWindowToWorkAreaAndEnablesVerticalScroll()
    {
        var state = OpenState(accessDenied: true, enableAdvanced: true, showSample: true, canChangeStartup: false);
        var layout = SettingsLayout.Compute(
            state,
            dpi: 144, // 150% DPI on a 1280x720 laptop screen
            workLeft: 0, workTop: 0, workRight: 1280, workBottom: 680,
            nonClientWidth: 24, nonClientHeight: 56, scrollbarWidth: 25);

        Assert.True(layout.WindowWidth <= 1280);
        Assert.True(layout.WindowHeight <= 680);
        Assert.True(layout.NeedsVerticalScroll);
        Assert.True(layout.MaxScrollOffset > 0);
        Assert.Contains(SettingsLayout.IdAdvancedConfirmCheck, layout.ControlRects.Keys);
        Assert.Contains(SettingsLayout.IdSampleEdit, layout.ControlRects.Keys);
        Assert.Contains(SettingsLayout.IdOpenPrivacyButton, layout.ControlRects.Keys);
        AssertNoOverlaps(layout.ControlRects);

        // Scrolling to MaxScrollOffset brings the bottom Save/Close buttons into the client viewport.
        var scrolled = SettingsLayout.Compute(
            state,
            dpi: 144,
            workLeft: 0, workTop: 0, workRight: 1280, workBottom: 680,
            nonClientWidth: 24, nonClientHeight: 56, scrollbarWidth: 25,
            overrideClientWidth: layout.ClientWidth,
            overrideClientHeight: layout.ClientHeight,
            requestedScrollOffset: layout.MaxScrollOffset);

        Assert.Equal(layout.MaxScrollOffset, scrolled.ScrollOffset);
        LayoutRect saveRect = scrolled.ControlRects[SettingsLayout.IdSaveButton];
        LayoutRect closeRect = scrolled.ControlRects[SettingsLayout.IdCloseButton];
        Assert.True(saveRect.Bottom <= scrolled.ClientHeight);
        Assert.True(closeRect.Bottom <= scrolled.ClientHeight);
        Assert.True(saveRect.Top >= 0);
        Assert.True(closeRect.Top >= 0);
    }

    [Fact]
    public void HigherDpiScalesControlHeightsAndWindowWidthProportionally()
    {
        var state = OpenState();
        var dpi96 = SettingsLayout.Compute(
            state, dpi: 96,
            workLeft: 0, workTop: 0, workRight: 3840, workBottom: 2100,
            nonClientWidth: 16, nonClientHeight: 39, scrollbarWidth: 17);

        var dpi192 = SettingsLayout.Compute(
            state, dpi: 192,
            workLeft: 0, workTop: 0, workRight: 3840, workBottom: 2100,
            nonClientWidth: 32, nonClientHeight: 78, scrollbarWidth: 34);

        Assert.True(dpi192.ClientWidth > dpi96.ClientWidth);
        Assert.True(dpi192.ContentHeight > dpi96.ContentHeight);
        Assert.Equal(dpi96.ControlRects[SettingsLayout.IdSaveButton].Height * 2,
            dpi192.ControlRects[SettingsLayout.IdSaveButton].Height);
    }

    private static void AssertNoOverlaps(IReadOnlyDictionary<int, LayoutRect> rects)
    {
        var items = rects.ToList();
        for (int i = 0; i < items.Count; i++)
        {
            LayoutRect a = items[i].Value;
            Assert.True(a.Width > 0 && a.Height > 0, $"Control {items[i].Key} has non-positive size.");
            for (int j = i + 1; j < items.Count; j++)
            {
                LayoutRect b = items[j].Value;
                bool overlaps = a.Left < b.Right && a.Right > b.Left && a.Top < b.Bottom && a.Bottom > b.Top;
                Assert.False(overlaps, $"Controls {items[i].Key} ({a}) and {items[j].Key} ({b}) overlap.");
            }
        }
    }
}
