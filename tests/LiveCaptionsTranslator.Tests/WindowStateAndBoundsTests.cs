using System.Windows;

using LiveCaptionsTranslator.models;
using LiveCaptionsTranslator.Utils;

namespace LiveCaptionsTranslator.Tests;

public sealed class WindowStateAndBoundsTests
{
    [Fact]
    public void ClampOrDefaultBoundsAllowsSecondaryMonitorsIncludingNegativeCoordinates()
    {
        var virtualScreen = new Rect(-1920, 0, 5760, 1080); // left + primary + right
        var primaryScreen = new Rect(0, 0, 1920, 1080);

        var leftMonitorRect = new Rect(-1200, 400, 750, 170);
        Assert.Equal(leftMonitorRect, MainWindow.ClampOrDefaultBounds(leftMonitorRect, virtualScreen, primaryScreen, 775, 167, 0.75));

        var rightMonitorRect = new Rect(2200, 500, 650, 135);
        Assert.Equal(rightMonitorRect, MainWindow.ClampOrDefaultBounds(rightMonitorRect, virtualScreen, primaryScreen, 650, 135, 5.0 / 6.0));

        var disconnectedMonitorRect = new Rect(6000, 200, 750, 170);
        var fallback = MainWindow.ClampOrDefaultBounds(disconnectedMonitorRect, virtualScreen, primaryScreen, 775, 167, 0.75);
        Assert.Equal((1920 - 775) / 2.0, fallback.Left);
        Assert.Equal(1080 * 0.75 - 167, fallback.Top);
    }

    [Fact]
    public void OverlayWindowOnlyModeAndSwitchModePersistAcrossSaveAndLoad()
    {
        string tempFile = Path.Combine(Path.GetTempPath(), $"lct_overlay_{Guid.NewGuid():N}.json");
        try
        {
            var setting = new Setting();
            setting.OverlayWindow.OnlyMode = CaptionVisible.TranslationOnly;
            setting.OverlayWindow.SwitchMode = CaptionLocation.SubtitleTop;
            setting.Save(tempFile);

            var loaded = Setting.Load(tempFile);
            Assert.Equal(CaptionVisible.TranslationOnly, loaded.OverlayWindow.OnlyMode);
            Assert.Equal(CaptionLocation.SubtitleTop, loaded.OverlayWindow.SwitchMode);
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }
}
