#nullable enable
using BazaarPlusPlus.Core.Config;
using BazaarPlusPlus.Mobile.Previews;
using Xunit;

namespace AndroidHost.Tests;

public sealed class TouchTooltipPositionTests
{
    private const double ScreenWidth = 1080;

    [Fact]
    public void Auto_keeps_the_native_right_column_while_the_tap_is_on_the_left_half()
    {
        // Tapped card at 20% / 49% of the width: the right-pinned column is not in the way.
        Assert.False(Docks(TooltipPositionPreset.Auto, 0.2, overlapsAnchor: false));
        Assert.False(Docks(TooltipPositionPreset.Auto, 0.49, overlapsAnchor: false));
    }

    [Fact]
    public void Auto_mirrors_the_column_once_the_tap_reaches_the_middle_or_the_right_half()
    {
        // Four or more encounter choices fill the width, so the middle column is covered too.
        Assert.True(Docks(TooltipPositionPreset.Auto, 0.5, overlapsAnchor: false));
        Assert.True(Docks(TooltipPositionPreset.Auto, 0.62, overlapsAnchor: false));
        Assert.True(Docks(TooltipPositionPreset.Auto, 0.9, overlapsAnchor: false));
    }

    [Fact]
    public void Auto_mirrors_the_column_when_it_already_covers_the_tapped_card()
    {
        // A narrow panel can sit left of a left-half card and still cover it; overlap wins.
        Assert.True(Docks(TooltipPositionPreset.Auto, 0.3, overlapsAnchor: true));
    }

    [Fact]
    public void An_explicit_preset_ignores_where_the_tap_landed()
    {
        Assert.False(Docks(TooltipPositionPreset.Right, 0.9, overlapsAnchor: true));
        Assert.False(Docks(TooltipPositionPreset.Right, 0.1, overlapsAnchor: false));
        Assert.True(Docks(TooltipPositionPreset.Left, 0.1, overlapsAnchor: false));
        Assert.True(Docks(TooltipPositionPreset.Left, 0.9, overlapsAnchor: true));
    }

    [Fact]
    public void An_unknown_tap_position_keeps_the_native_column()
    {
        // Without the tapped transform there is no way to tell, so the game default stays.
        Assert.False(TouchTooltipPosition.DocksLeft(TooltipPositionPreset.Auto, double.NaN, ScreenWidth, false));
        Assert.False(TouchTooltipPosition.DocksLeft(TooltipPositionPreset.Auto, double.NaN, ScreenWidth, true));
        Assert.False(TouchTooltipPosition.DocksLeft(TooltipPositionPreset.Right, double.NaN, ScreenWidth, false));
        Assert.True(TouchTooltipPosition.DocksLeft(TooltipPositionPreset.Left, double.NaN, ScreenWidth, false));
    }

    [Fact]
    public void A_zero_screen_width_never_moves_the_panel()
    {
        // Before the first layout pass Screen.width is 0; mirroring then would park the column
        // off screen for a frame.
        Assert.False(TouchTooltipPosition.DocksLeft(TooltipPositionPreset.Auto, 0d, 0d, true));
        Assert.False(TouchTooltipPosition.DocksLeft(TooltipPositionPreset.Auto, 0d, 0d, false));
    }

    [Fact]
    public void The_setting_defaults_to_auto_docking()
    {
        var setting = TouchTooltipPosition.Bind(new MemoryStore());

        Assert.Equal(TooltipPositionPreset.Auto, setting.Value);
        // Auto with a right-side tap mirrors the column, which is the behaviour players asked for.
        Assert.True(
            TouchTooltipPosition.DocksLeft(setting.Value, 900d, ScreenWidth, overlapsAnchor: false)
        );
        // Auto with a left-side tap leaves the native column alone.
        Assert.False(
            TouchTooltipPosition.DocksLeft(setting.Value, 120d, ScreenWidth, overlapsAnchor: false)
        );
    }

    [Fact]
    public void Changing_the_setting_changes_the_applied_dock()
    {
        var setting = TouchTooltipPosition.Bind(new MemoryStore());

        setting.Value = TooltipPositionPreset.Right;

        Assert.False(
            TouchTooltipPosition.DocksLeft(setting.Value, 900d, ScreenWidth, overlapsAnchor: true)
        );

        setting.Value = TooltipPositionPreset.Left;

        Assert.True(
            TouchTooltipPosition.DocksLeft(setting.Value, 60d, ScreenWidth, overlapsAnchor: false)
        );
    }

    private static bool Docks(TooltipPositionPreset preset, double fraction, bool overlapsAnchor) =>
        TouchTooltipPosition.DocksLeft(
            preset,
            fraction * ScreenWidth,
            ScreenWidth,
            overlapsAnchor
        );

    [Fact]
    public void MirrorDelta_moves_a_right_edge_column_to_the_same_margin_on_the_left()
    {
        // A 480px column with a 24px right margin: the mirror is a 24px left margin.
        var delta = TouchTooltipPosition.MirrorDelta(ScreenWidth, 576, 1056);

        Assert.Equal(24 - 576, delta, 3);
    }

    [Fact]
    public void MirrorDelta_is_zero_when_the_column_is_already_on_the_left_half()
    {
        // The game itself put it on the left; mirroring it again would push it off screen.
        Assert.Equal(0, TouchTooltipPosition.MirrorDelta(ScreenWidth, 24, 504));
    }

    [Fact]
    public void MirrorDelta_is_zero_for_an_empty_screen_or_an_inverted_rect()
    {
        Assert.Equal(0, TouchTooltipPosition.MirrorDelta(0, 576, 1056));
        Assert.Equal(0, TouchTooltipPosition.MirrorDelta(ScreenWidth, 900, 600));
    }

    [Fact]
    public void MirrorDelta_never_asks_for_a_sub_pixel_move()
    {
        // A column already at the left margin produces no write at all, so repeat passes are cheap.
        Assert.Equal(0, TouchTooltipPosition.MirrorDelta(ScreenWidth, 24.4, 1056));
    }

    [Fact]
    public void SolveProbes_uses_an_axis_aligned_response_directly()
    {
        // A column whose plane matches the screen: one probe moves it horizontally, one vertically.
        var (a, b) = TouchTooltipPosition.SolveProbes(100, 0, 0, 100, -300);

        Assert.Equal(-3, a, 6);
        Assert.Equal(0, b, 6);
    }

    [Fact]
    public void SolveProbes_cancels_the_vertical_response_of_a_tilted_plane()
    {
        // The regression this guards: a probe along local +X also dragged the column downwards by
        // 40px, which is what put the mirrored column below-right instead of straight left.
        var (a, b) = TouchTooltipPosition.SolveProbes(100, -40, 40, 100, -300);

        var movedX = a * 100 + b * 40;
        var movedY = a * -40 + b * 100;
        Assert.Equal(-300, movedX, 6);
        Assert.Equal(0, movedY, 6);
    }

    [Fact]
    public void SolveProbes_falls_back_to_the_sideways_probe_when_both_probes_agree()
    {
        // Collinear responses carry no vertical information, so the stronger sideways probe is used
        // alone rather than a huge pair of factors that cancel each other out.
        var (a, b) = TouchTooltipPosition.SolveProbes(100, 0, 200, 0, -300);

        Assert.Equal(-300, a * 100 + b * 200, 6);
        Assert.True(a == 0 || b == 0);
    }

    [Fact]
    public void SolveProbes_refuses_a_column_that_did_not_move()
    {
        // A read-only or clamped column reports no response at all; writing an offset for it would
        // be pure guesswork, so nothing is asked for.
        Assert.Equal((0d, 0d), TouchTooltipPosition.SolveProbes(0, 0, 0, 0, -300));
    }

    [Fact]
    public void SolveProbes_refuses_non_finite_measurements()
    {
        Assert.Equal(
            (0d, 0d),
            TouchTooltipPosition.SolveProbes(double.NaN, 0, 0, 100, -300)
        );
        Assert.Equal(
            (0d, 0d),
            TouchTooltipPosition.SolveProbes(100, 0, 0, 100, double.PositiveInfinity)
        );
    }

    [Fact]
    public void VisibleInset_pushes_a_cut_off_column_back_in_by_the_overhang()
    {
        // The cooldown ring and the frame edge hang 12px left of the column: a flush mirror loses
        // them, so the column comes back in by exactly that much.
        Assert.Equal(12.5, TouchTooltipPosition.VisibleInset(12.5, ScreenWidth, 0.12), 3);
    }

    [Fact]
    public void VisibleInset_ignores_a_column_that_is_fully_on_screen()
    {
        Assert.Equal(0, TouchTooltipPosition.VisibleInset(0.4, ScreenWidth, 0.12), 3);
        Assert.Equal(0, TouchTooltipPosition.VisibleInset(-30, ScreenWidth, 0.12), 3);
    }

    [Fact]
    public void VisibleInset_never_drags_the_column_into_the_middle()
    {
        // One unrelated graphic hanging far outside the column must not move the whole panel.
        var inset = TouchTooltipPosition.VisibleInset(4000, ScreenWidth, 0.12);

        Assert.Equal(ScreenWidth * 0.12, inset, 3);
    }

    [Fact]
    public void VisibleInset_is_zero_without_a_screen_or_a_budget()
    {
        Assert.Equal(0, TouchTooltipPosition.VisibleInset(20, 0, 0.12), 3);
        Assert.Equal(0, TouchTooltipPosition.VisibleInset(20, ScreenWidth, 0), 3);
        Assert.Equal(0, TouchTooltipPosition.VisibleInset(double.NaN, ScreenWidth, 0.12), 3);
    }

    [Fact]
    public void DockInsetPixels_uses_the_measured_overhang_when_it_beats_the_floor()
    {
        // A ring hanging 30px out on a 1080 wide screen: the floor (21.6) is smaller, so the
        // measurement wins and the ring is fully visible.
        Assert.Equal(32, TouchTooltipPosition.DockInsetPixels(32, ScreenWidth, 0.02, 0.12), 3);
    }

    [Fact]
    public void DockInsetPixels_keeps_a_floor_when_nothing_measures_yet()
    {
        // Content that has not been laid out yet measures nothing; a flush column is still the one
        // place where that is visible, so a small margin is kept.
        Assert.Equal(ScreenWidth * 0.02, TouchTooltipPosition.DockInsetPixels(0, ScreenWidth, 0.02, 0.12), 3);
    }

    [Fact]
    public void DockInsetPixels_stays_under_the_ceiling()
    {
        Assert.Equal(ScreenWidth * 0.12, TouchTooltipPosition.DockInsetPixels(4000, ScreenWidth, 0.02, 0.12), 3);
    }

    [Fact]
    public void DockInsetPixels_is_zero_without_a_screen()
    {
        Assert.Equal(0, TouchTooltipPosition.DockInsetPixels(20, 0, 0.02, 0.12), 3);
        Assert.Equal(0, TouchTooltipPosition.DockInsetPixels(double.NaN, ScreenWidth, 0.02, 0.12), 3);
    }

    private sealed class MemoryStore : IBppSettingsStore    {
        private readonly Dictionary<(string, string), object> _bound = new();

        public ISetting<T> Bind<T>(
            string section,
            string key,
            T defaultValue,
            string description,
            SettingRange<T>? acceptableRange = null
        )
            where T : IComparable
        {
            var setting = new Setting<T> { Value = defaultValue };
            _bound[(section, key)] = setting;
            return setting;
        }

        public ISetting<bool> Bool(string section, string key) =>
            (ISetting<bool>)_bound[(section, key)];

        public ISetting<int> Int(string section, string key) =>
            (ISetting<int>)_bound[(section, key)];

        private sealed class Setting<T> : ISetting<T>
        {
            public T Value { get; set; } = default!;
        }
    }
}
