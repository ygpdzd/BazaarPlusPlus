#nullable enable
namespace BazaarPlusPlus.Mobile.Previews;

/// <summary>
/// The arithmetic behind the Android monster ("野怪") detail view. The game lays the raised encounter
/// card out for a portrait phone with the detail column on the right: the monster art takes most of
/// the height and the item board is fitted to a narrow strip, and everything anchors hard to the
/// left of that column. Mirrored to the left edge, the art and the board hang off the screen border.
/// These helpers say how much the board may grow and how far the content has to come back; they are
/// pure so the rules stay testable without a Unity scene.
/// </summary>
internal static class MonsterDetailMetrics
{
    /// <summary>
    /// The monster portrait of a raised encounter keeps this share of its native size, so the item
    /// board below it gets the height the portrait gives up.
    /// </summary>
    public const float PortraitScale = 0.8f;

    /// <summary>The board is grown until it fills this share of the column's viewport width.</summary>
    public const float BoardFillFraction = 0.94f;

    /// <summary>
    /// The board never grows past this multiple of its native size: a board the game already sized to
    /// the column would otherwise be blown up until the item cards lose their frames.
    /// </summary>
    public const float MaxBoardGrow = 1.18f;

    /// <summary>
    /// How much of the column's width a mirrored detail may be pushed back inside the screen border,
    /// as a share of that width. Beyond this the request is a layout bug, not an overhang.
    /// </summary>
    public const float MaxShiftFraction = 0.30f;

    /// <summary>
    /// The factor to multiply the board's native scale by so it fills the column viewport. A board
    /// that already fills it (or is wider) comes back as 1: this only ever grows the board, never
    /// shrinks the one the game fitted, and a measurement of zero while the content is still being
    /// laid out is not allowed to collapse it either.
    /// </summary>
    /// <param name="boardWidth">The board's current width, in the column's local units.</param>
    /// <param name="viewportWidth">The column viewport's width, in the same units.</param>
    public static float BoardGrow(float boardWidth, float viewportWidth)
    {
        if (!Finite(boardWidth) || !Finite(viewportWidth) || boardWidth <= 1 || viewportWidth <= 1)
            return 1f;
        var wanted = viewportWidth * BoardFillFraction / boardWidth;
        if (!Finite(wanted))
            return 1f;
        return Math.Clamp(wanted, 1f, MaxBoardGrow);
    }

    /// <summary>
    /// How far a mirrored rect has to move right so none of it sits outside the safe area. Only a
    /// rect hanging over the left border moves; one that already fits returns 0, and one that hangs
    /// over the right border is left alone because pushing it further right would only cut it there.
    /// </summary>
    /// <param name="minX">The rect's left edge, in screen pixels.</param>
    /// <param name="maxX">The rect's right edge, in the same pixels.</param>
    /// <param name="safeMinX">The left edge the rect may not cross.</param>
    /// <param name="safeMaxX">The right edge the rect may not cross.</param>
    public static double ShiftIntoView(double minX, double maxX, double safeMinX, double safeMaxX)
    {
        if (!Finite(minX) || !Finite(maxX) || !Finite(safeMinX) || !Finite(safeMaxX))
            return 0;
        if (maxX <= minX)
            return 0;
        if (minX >= safeMinX)
            return 0;
        var needed = safeMinX - minX;
        // Never push the other edge out of the safe area to fix the left one.
        var room = safeMaxX - maxX;
        if (room <= 0)
            return 0;
        return Math.Min(needed, room);
    }

    /// <summary>
    /// How far a mirrored board has to move right so its left edge sits just clear of the detail
    /// column, even when the board is wider than the screen. A board that already clears the column
    /// reports zero, and one that overlaps it by a huge margin still gets the full positive shift:
    /// "move the monster view right" is the request, not "only move it when it fits".
    /// </summary>
    /// <param name="boardMinX">The board's current left edge, in screen pixels.</param>
    /// <param name="columnMaxX">The detail column's right edge, in the same pixels.</param>
    /// <param name="gap">Clear space to leave between the board and the column.</param>
    public static double ShiftToClearColumn(double boardMinX, double columnMaxX, double gap)
    {
        if (!Finite(boardMinX) || !Finite(columnMaxX) || !Finite(gap))
            return 0;
        var wanted = columnMaxX + gap - boardMinX;
        return wanted > 0 ? wanted : 0;
    }

    private static bool Finite(double value) => !double.IsNaN(value) && !double.IsInfinity(value);
}
