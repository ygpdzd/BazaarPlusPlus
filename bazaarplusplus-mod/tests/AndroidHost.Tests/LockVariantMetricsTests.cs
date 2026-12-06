#nullable enable
using BazaarPlusPlus.Mobile.Previews;
using Xunit;

namespace BazaarPlusPlus.Android.Host.Tests;

/// <summary>
/// The lock variant panel (level / enchantment pickers) has to leave the detail column alone once
/// BPP mirrors that column to the left edge. These are the rules that decide where it goes.
/// </summary>
public sealed class LockVariantMetricsTests
{
    private static MetricsRect Rect(double minX, double minY, double maxX, double maxY) =>
        new(minX, minY, maxX, maxY);

    // A 1080x2340 phone with the detail column mirrored to the left edge.
    private const double ScreenWidth = 1080;
    private const double ScreenHeight = 2340;
    private const double Edge = ScreenWidth * LockVariantMetrics.EdgeInsetFraction;

    [Fact]
    public void PanelAlreadyClearOfColumnDoesNotMove()
    {
        // Panel sits fully right of the column, with more than the gap to spare.
        var panel = Rect(700, 900, 1000, 1300);
        var column = Rect(0, 0, 600, 2340);

        var (x, y) = LockVariantMetrics.Place(panel, column, null, ScreenWidth, ScreenHeight, 10, Edge);

        Assert.Equal(0, x, 3);
        Assert.Equal(0, y, 3);
    }

    [Fact]
    public void PanelUnderColumnMovesToTheClearSide()
    {
        // The panel is where the game left it: under the column.
        var panel = Rect(120, 900, 420, 1300);
        var column = Rect(0, 0, 640, 2340);

        var (x, y) = LockVariantMetrics.Place(panel, column, null, ScreenWidth, ScreenHeight, 10, Edge);

        // Column right edge 640 + gap 10 - panel left edge 120.
        Assert.Equal(530, x, 3);
        Assert.Equal(0, y, 3);
    }

    [Fact]
    public void PanelTooCloseToColumnStillMovesToTheGap()
    {
        // Already right of the column but touching it: the gap is still owed.
        var panel = Rect(600, 900, 900, 1300);
        var column = Rect(0, 0, 640, 2340);

        var (x, _) = LockVariantMetrics.Place(panel, column, null, ScreenWidth, ScreenHeight, 10, Edge);

        Assert.Equal(50, x, 3);
    }

    [Fact]
    public void PanelIsClampedToTheScreenBorder()
    {
        // A very wide column would push the panel off the right edge; the border wins.
        var panel = Rect(120, 900, 620, 1300);
        var column = Rect(0, 0, 900, 2340);

        var (x, _) = LockVariantMetrics.Place(panel, column, null, ScreenWidth, ScreenHeight, 10, Edge);

        Assert.Equal(ScreenWidth - Edge - 620, x, 3);
        Assert.True(panel.MinX + x >= Edge - 1e-6);
        Assert.True(panel.MaxX + x <= ScreenWidth - Edge + 1e-6);
    }

    [Fact]
    public void PanelMovesVerticallyOffAnIcon()
    {
        // After moving right the panel would sit on a touch icon; the shorter of the two clear moves
        // wins, which here is up (past the icon's top edge).
        var panel = Rect(120, 900, 420, 1300);
        var column = Rect(0, 0, 640, 2340);
        var icon = Rect(700, 1000, 760, 1060);

        var (x, y) = LockVariantMetrics.Place(
            panel,
            column,
            new[] { icon },
            ScreenWidth,
            ScreenHeight,
            10,
            Edge
        );

        Assert.Equal(530, x, 3);
        // Panel bottom lands 10 px above the icon: icon top 1060 + gap 10 - panel bottom 900.
        Assert.Equal(170, y, 3);
        Assert.False(LockVariantMetrics.Overlaps(panel.Shift(x, y), icon));
    }

    [Fact]
    public void PanelMovesAboveAnIconWhenBelowIsOutOfScreen()
    {
        // An icon near the bottom leaves no room underneath, so the panel goes above it.
        var panel = Rect(120, 150, 420, 550);
        var column = Rect(0, 0, 640, 2340);
        var icon = Rect(700, 60, 760, 120);

        var (_, y) = LockVariantMetrics.Place(
            panel,
            column,
            new[] { icon },
            ScreenWidth,
            ScreenHeight,
            10,
            Edge
        );

        // Above the icon: icon top 120 + gap 10 - panel bottom 150.
        Assert.Equal(130 - 150, y, 3);
    }

    [Fact]
    public void PanelCoveringTwoIconsStillEndsClear()
    {
        var panel = Rect(120, 900, 620, 1300);
        var column = Rect(0, 0, 700, 2340);
        var icons = new[] { Rect(700, 1200, 760, 1260), Rect(700, 940, 760, 1000) };

        var (x, y) = LockVariantMetrics.Place(
            panel,
            column,
            icons,
            ScreenWidth,
            ScreenHeight,
            10,
            Edge
        );

        var placed = panel.Shift(x, y);
        foreach (var icon in icons)
            Assert.False(LockVariantMetrics.Overlaps(placed, icon));
    }

    [Fact]
    public void PanelTallerThanSafeAreaKeepsItsColumnShiftOnly()
    {
        // No vertical room to dodge: the panel still leaves the column, but does not cover the icon
        // and the border at the same time.
        var panel = Rect(120, 0, 420, 2340);
        var column = Rect(0, 0, 640, 2340);
        var icon = Rect(700, 1000, 760, 1060);

        var (x, y) = LockVariantMetrics.Place(
            panel,
            column,
            new[] { icon },
            ScreenWidth,
            ScreenHeight,
            10,
            Edge
        );

        Assert.Equal(530, x, 3);
        Assert.Equal(0, y, 3);
    }

    [Fact]
    public void InvalidMeasurementsMoveNothing()
    {
        var panel = Rect(double.NaN, 0, 100, 100);
        var column = Rect(0, 0, 640, 2340);

        var (x, y) = LockVariantMetrics.Place(panel, column, null, ScreenWidth, ScreenHeight, 10, Edge);

        Assert.Equal(0, x, 3);
        Assert.Equal(0, y, 3);

        var zeroScreen = LockVariantMetrics.Place(
            Rect(0, 0, 100, 100),
            column,
            null,
            0,
            ScreenHeight,
            10,
            Edge
        );
        Assert.Equal(0, zeroScreen.X, 3);
    }

    [Fact]
    public void OverlapRequiresSharedPixels()
    {
        Assert.True(LockVariantMetrics.Overlaps(Rect(0, 0, 100, 100), Rect(50, 50, 150, 150)));
        Assert.False(LockVariantMetrics.Overlaps(Rect(0, 0, 100, 100), Rect(100, 0, 200, 100)));
        Assert.False(LockVariantMetrics.Overlaps(Rect(0, 0, 100, 100), Rect(0, 100, 100, 200)));
    }

    [Fact]
    public void ResidualOverlapReportsTheUncorrectedPart()
    {
        // The panel was clamped, so it still reaches this far into the column.
        Assert.Equal(40, LockVariantMetrics.ResidualOverlap(Rect(600, 0, 900, 100), Rect(0, 0, 630, 100), 10), 3);
        // A panel already clear reports nothing.
        Assert.Equal(0, LockVariantMetrics.ResidualOverlap(Rect(700, 0, 900, 100), Rect(0, 0, 600, 100), 10), 3);
    }
}
