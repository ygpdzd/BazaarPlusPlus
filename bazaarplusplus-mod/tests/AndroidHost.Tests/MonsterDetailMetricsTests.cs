#nullable enable
using BazaarPlusPlus.Mobile.Previews;
using Xunit;

namespace AndroidHost.Tests;

/// <summary>
/// The monster detail rebalance: how far the item board grows and how far the mirrored content is
/// pushed back inside the left border. Both are pure rules, so they are pinned here rather than on
/// a device.
/// </summary>
public sealed class MonsterDetailMetricsTests
{
    [Fact]
    public void Board_grows_when_it_is_narrower_than_the_column()
    {
        // 900 wide column, 600 wide board: it wants 141% but the cap keeps it at 118%.
        Assert.Equal(MonsterDetailMetrics.MaxBoardGrow, MonsterDetailMetrics.BoardGrow(600, 900), 3);
        // 900 wide column, 820 wide board: 94% of the column is a 1.03 multiple, so it still grows.
        Assert.True(MonsterDetailMetrics.BoardGrow(820, 900) > 1f);
    }

    [Fact]
    public void Board_that_already_fills_the_column_stays_as_the_game_sized_it()
    {
        // Only growing is allowed: shrinking the board the game fitted would undo its work.
        Assert.Equal(1f, MonsterDetailMetrics.BoardGrow(900, 900), 3);
        Assert.Equal(1f, MonsterDetailMetrics.BoardGrow(1200, 900), 3);
    }

    [Fact]
    public void Board_measurement_of_zero_while_the_content_is_still_being_laid_out_is_a_no_op()
    {
        Assert.Equal(1f, MonsterDetailMetrics.BoardGrow(0, 900), 3);
        Assert.Equal(1f, MonsterDetailMetrics.BoardGrow(600, 0), 3);
        Assert.Equal(1f, MonsterDetailMetrics.BoardGrow(float.NaN, 900), 3);
        Assert.Equal(1f, MonsterDetailMetrics.BoardGrow(float.PositiveInfinity, 900), 3);
    }

    [Fact]
    public void Content_already_inside_the_safe_area_is_not_moved()
    {
        Assert.Equal(0, MonsterDetailMetrics.ShiftIntoView(20, 500, 10, 1000), 3);
        Assert.Equal(0, MonsterDetailMetrics.ShiftIntoView(10, 500, 10, 1000), 3);
    }

    [Fact]
    public void Content_hanging_over_the_left_border_is_pushed_back_by_the_measured_overhang()
    {
        // 30 px of the rect sit left of the safe edge: exactly those 30 px come back.
        Assert.Equal(30, MonsterDetailMetrics.ShiftIntoView(-20, 500, 10, 1000), 3);
    }

    [Fact]
    public void Push_never_cuts_the_other_edge()
    {
        // Only 15 px of room on the right, so at most 15 px of the 80 px overhang are given back.
        Assert.Equal(
            15,
            MonsterDetailMetrics.ShiftIntoView(-70, 985, 10, 1000),
            3
        );
        // The rect already hangs over the right border: moving it right would only cut more.
        Assert.Equal(0, MonsterDetailMetrics.ShiftIntoView(-70, 1010, 10, 1000), 3);
    }

    [Fact]
    public void Degenerate_measurements_are_a_no_op()
    {
        Assert.Equal(0, MonsterDetailMetrics.ShiftIntoView(double.NaN, 500, 10, 1000), 3);
        Assert.Equal(0, MonsterDetailMetrics.ShiftIntoView(500, 400, 10, 1000), 3);
        Assert.Equal(0, MonsterDetailMetrics.ShiftIntoView(5, 500, double.PositiveInfinity, 1000), 3);
    }

    [Fact]
    public void Portrait_keeps_four_fifths_of_its_native_size()
    {
        // The portrait gives up the height the item board below it needs.
        Assert.Equal(0.8f, MonsterDetailMetrics.PortraitScale, 3);
    }
}
