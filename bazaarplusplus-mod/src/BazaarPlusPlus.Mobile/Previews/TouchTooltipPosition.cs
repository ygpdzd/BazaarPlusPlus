#nullable enable
using BazaarPlusPlus.Core.Config;
using BazaarPlusPlus.Game.Settings;
using BazaarPlusPlus.Localization;

namespace BazaarPlusPlus.Mobile.Previews;

/// <summary>
/// Where the Android card/event detail panel docks. The game draws this panel as one vertical
/// column pinned to the right edge on every device; it never offers a diagonal or free offset.
/// So the only meaningful settings are "leave it on the right" and "mirror it to the left edge".
/// </summary>
public enum TooltipPositionPreset
{
    /// <summary>
    /// Mirror the panel to the left edge whenever the tapped card sits on the right half of the
    /// screen. With four or more encounter choices the choices themselves fill the screen width,
    /// so a panel pinned right always covers the ones the player still has to tap.
    /// </summary>
    Auto,

    /// <summary>Never move the panel: exactly the game native right-edge column.</summary>
    Right,

    /// <summary>Always mirror the panel to the left edge, whatever was tapped.</summary>
    Left,
}

internal static class TouchTooltipPosition
{
    public const TooltipPositionPreset DefaultPreset = TooltipPositionPreset.Auto;

    /// <summary>
    /// Fraction of the screen width at or above which a tap counts as "on the right". The boundary
    /// stays at the centre instead of further out: a card in the middle column is still covered by
    /// a right-pinned panel, and that is the case players hit with four or more choices.
    /// </summary>
    internal const double RightHalfFraction = 0.5;

    public static readonly LocalizedTextSet Label = new(
        "Card info position",
        "卡牌信息位置",
        "卡牌資訊位置"
    );

    private static readonly TooltipPositionPreset[] Ladder =
    {
        TooltipPositionPreset.Auto,
        TooltipPositionPreset.Right,
        TooltipPositionPreset.Left,
    };

    private static readonly IReadOnlyDictionary<TooltipPositionPreset, LocalizedTextSet> PresetLabels =
        new Dictionary<TooltipPositionPreset, LocalizedTextSet>
        {
            [TooltipPositionPreset.Auto] = new(
                "Auto (left when covering)",
                "智能（挡住就换左侧）",
                "智能（擋住就換左側）"
            ),
            [TooltipPositionPreset.Right] = new("Right (default)", "右侧（默认）", "右側（預設）"),
            [TooltipPositionPreset.Left] = new("Always left", "始终左侧", "始終左側"),
        };

    public static ISetting<TooltipPositionPreset> Bind(IBppSettingsStore store) =>
        (store ?? throw new ArgumentNullException(nameof(store))).Bind(
            "Touch",
            "TooltipPosition",
            DefaultPreset,
            "Where the native card detail column appears on Android: the game default right edge, "
                + "always the left edge, or auto (left whenever the tapped card is on the right)."
        );

    public static CyclingSettingsDockEntry<TooltipPositionPreset> DockEntry(
        ISetting<TooltipPositionPreset> setting,
        Action<TooltipPositionPreset>? onChanged = null
    )
    {
        if (setting == null)
            throw new ArgumentNullException(nameof(setting));
        return new CyclingSettingsDockEntry<TooltipPositionPreset>(
            BppSettingsDockOrder.TooltipPosition,
            "TooltipPosition",
            languageCode => Label.Resolve(languageCode, L.CurrentMode),
            Ladder,
            _ => setting.Value,
            (_, preset) => setting.Value = preset,
            preset => preset != DefaultPreset,
            (preset, languageCode) => PresetLabels[preset].Resolve(languageCode, L.CurrentMode),
            onChanged
        );
    }

    /// <summary>
    /// Decides whether the panel must move to the left edge. Pure so the rule stays testable
    /// without a Unity scene:
    /// <paramref name="anchorCenterX"/> is the horizontal centre of the tapped card in screen
    /// pixels, <paramref name="screenWidth"/> the screen width in the same units, and
    /// <paramref name="overlapsAnchor"/> whether the panel as the game placed it already covers
    /// the tapped card. A negative or NaN centre means the tapped card could not be located.
    /// </summary>
    public static bool DocksLeft(
        TooltipPositionPreset preset,
        double anchorCenterX,
        double screenWidth,
        bool overlapsAnchor
    )
    {
        // An explicit preset always wins; only Auto looks at the tapped card.
        if (preset == TooltipPositionPreset.Left)
            return true;
        if (preset != TooltipPositionPreset.Auto)
            return false;
        if (screenWidth <= 0
            || double.IsNaN(anchorCenterX)
            || double.IsInfinity(anchorCenterX)
            || anchorCenterX < 0)
            return false;
        return overlapsAnchor || anchorCenterX >= screenWidth * RightHalfFraction;
    }

    /// <summary>
    /// The horizontal pixel offset that mirrors a rect pinned to the right edge onto the left edge,
    /// keeping the same margin. Pure so the arithmetic stays testable without a Unity scene:
    /// <paramref name="rectMinX"/> and <paramref name="rectMaxX"/> are the column's screen edges and
    /// <paramref name="screenWidth"/> the screen width in the same units. Returns 0 when there is
    /// nothing to do, so an already mirrored column can never be moved twice.
    /// </summary>
    public static double MirrorDelta(double screenWidth, double rectMinX, double rectMaxX)
    {
        if (screenWidth <= 0
            || double.IsNaN(rectMinX)
            || double.IsNaN(rectMaxX)
            || double.IsInfinity(rectMinX)
            || double.IsInfinity(rectMaxX)
            || rectMaxX <= rectMinX)
            return 0;
        // Already on the left half: the game placed it there itself.
        if ((rectMinX + rectMaxX) * 0.5 <= screenWidth * 0.5)
            return 0;
        // Mirror the right margin the game used: that becomes the left margin.
        var margin = Math.Max(0, screenWidth - rectMaxX);
        var delta = margin - rectMinX;
        return Math.Abs(delta) < 1 ? 0 : delta;
    }

    /// <summary>
    /// The two probe factors that add up to a requested screen shift. Each probe is a fixed local
    /// displacement written into the column; the pair below is how far the column's centre actually
    /// travelled on screen in pixels for that probe. Solving the 2x2 system keeps the vertical
    /// response at exactly zero, which is what stops the mirrored column from sliding diagonally
    /// when its plane is not the screen plane.
    /// </summary>
    /// <returns>
    /// How many multiples of the first and second probe to add. When the two probes moved the
    /// column along the same screen direction the system is singular, and the probe that moves it
    /// horizontally is used alone instead of returning a meaningless pair.
    /// </returns>
    public static (double A, double B) SolveProbes(
        double probeAX,
        double probeAY,
        double probeBX,
        double probeBY,
        double targetX
    )
    {
        if (!Finite(probeAX) || !Finite(probeAY) || !Finite(probeBX) || !Finite(probeBY) || !Finite(targetX))
            return (0, 0);

        var determinant = probeAX * probeBY - probeBX * probeAY;
        var scale = Math.Abs(probeAX * probeBY) + Math.Abs(probeBX * probeAY) + 1;
        if (Math.Abs(determinant) > 1e-6 * scale)
        {
            // Only the horizontal target is wanted, so the vertical solution is exactly zero.
            return (targetX * probeBY / determinant, -targetX * probeAY / determinant);
        }

        // Degenerate response: whichever probe moves the column sideways carries the whole shift.
        if (Math.Abs(probeAX) >= Math.Abs(probeBX))
            return Math.Abs(probeAX) > 1e-6 ? (targetX / probeAX, 0) : (0, 0);
        return Math.Abs(probeBX) > 1e-6 ? (0, targetX / probeBX) : (0, 0);
    }

    private static bool Finite(double value) => !double.IsNaN(value) && !double.IsInfinity(value);

    /// <summary>
    /// How far a mirrored column has to be pushed back towards the middle so none of its own
    /// drawing is cut off by the left border. The mirrored margin is the native one, which is often
    /// zero, and the panel draws a little past its own frame -- the item cooldown ring and the frame
    /// edge stick out to the left -- so a strictly flush column loses that part of the card.
    /// </summary>
    /// <param name="overflowPixels">
    /// How many pixels of the column currently sit left of the screen edge, in screen pixels.
    /// </param>
    /// <param name="screenWidth">Screen width in the same pixels.</param>
    /// <param name="maxFraction">
    /// The most the column may be pushed, as a fraction of the screen width: an unrelated graphic
    /// that hangs far outside the column must not drag the whole panel into the middle.
    /// </param>
    public static double VisibleInset(
        double overflowPixels,
        double screenWidth,
        double maxFraction
    )
    {
        if (!Finite(overflowPixels) || !Finite(screenWidth) || !Finite(maxFraction))
            return 0;
        if (screenWidth <= 0 || maxFraction <= 0 || overflowPixels <= 0.5)
            return 0;
        return Math.Min(overflowPixels, screenWidth * maxFraction);
    }

    /// <summary>
    /// How far a mirrored column is pushed back inside the left border.
    /// </summary>
    /// <remarks>
    /// The measured overhang is the honest part: the column draws past its own frame (the item
    /// cooldown ring, the frame edge) and that much has to come back or it is cut in half by the
    /// screen edge. The floor exists because the measurement can under-report while the content is
    /// still being laid out, and a flush column is the one position where any under-report is
    /// visible. The ceiling keeps one unrelated graphic from dragging the panel into the middle.
    /// </remarks>
    /// <param name="overflowPixels">Pixels of the column currently left of the screen edge, or the
    /// amount already given back.</param>
    /// <param name="screenWidth">Screen width in the same pixels.</param>
    /// <param name="minFraction">Never sit closer to the border than this share of the screen.</param>
    /// <param name="maxFraction">Never push further in than this share of the screen.</param>
    public static double DockInsetPixels(
        double overflowPixels,
        double screenWidth,
        double minFraction,
        double maxFraction
    )
    {
        if (!Finite(overflowPixels) || !Finite(screenWidth) || !Finite(minFraction) || !Finite(maxFraction))
            return 0;
        if (screenWidth <= 0)
            return 0;
        var floor = Math.Max(0, Math.Min(minFraction, maxFraction)) * screenWidth;
        var measured = overflowPixels > 0.5 ? overflowPixels : 0;
        var ceiling = Math.Max(floor, Math.Max(0, maxFraction) * screenWidth);
        return Math.Min(Math.Max(measured, floor), ceiling);
    }
}
