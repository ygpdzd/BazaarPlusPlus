#nullable enable
namespace BazaarPlusPlus.Mobile.Previews;

/// <summary>A screen rectangle in Unity screen pixels: y grows upwards, origin at the bottom left.</summary>
internal readonly record struct MetricsRect(double MinX, double MinY, double MaxX, double MaxY)
{
    public double Width => MaxX - MinX;

    public double Height => MaxY - MinY;

    public bool IsFinite =>
        double.IsFinite(MinX)
        && double.IsFinite(MinY)
        && double.IsFinite(MaxX)
        && double.IsFinite(MaxY)
        && MaxX > MinX
        && MaxY > MinY;

    public MetricsRect Shift(double dx, double dy) =>
        new(MinX + dx, MinY + dy, MaxX + dx, MaxY + dy);
}

/// <summary>
/// The arithmetic behind moving the card lock panel (the level / enchantment pickers) out from under
/// the detail column.
/// </summary>
/// <remarks>
/// A long press raises the card and opens two things at once: the detail column, which BPP mirrors to
/// the left edge, and the lock variant panel, which the game puts on the left as well. With the
/// column on the right the panel had empty space; with the column on the left the panel sits under
/// it and the level / enchantment pickers cannot be reached.
/// So the panel is pushed to the clear side of the column, then inside the screen border, then -- if
/// it lands on BPP's own touch icons -- moved vertically until it no longer covers them. Everything
/// works in screen pixels so the caller can verify the result by measuring again.
/// </remarks>
internal static class LockVariantMetrics
{
    /// <summary>The panel never touches the column: this much clear space is left between them.</summary>
    public const double Gap = 10.0;

    /// <summary>The panel keeps this share of the screen width clear of the screen borders.</summary>
    public const double EdgeInsetFraction = 0.02;

    /// <summary>True when the two rectangles share any pixel.</summary>
    public static bool Overlaps(MetricsRect a, MetricsRect b) =>
        a.IsFinite
        && b.IsFinite
        && a.MinX < b.MaxX
        && b.MinX < a.MaxX
        && a.MinY < b.MaxY
        && b.MinY < a.MaxY;

    /// <summary>
    /// How far the panel has to move, in screen pixels, so it neither sits under the detail column nor
    /// covers any of the occupied rectangles, and stays inside the screen border.
    /// </summary>
    /// <param name="panel">The panel's current screen rectangle.</param>
    /// <param name="blocker">The detail column's screen rectangle.</param>
    /// <param name="occupied">Other rectangles the panel may not cover (BPP's own touch icons).</param>
    /// <param name="screenWidth">Screen width in pixels.</param>
    /// <param name="screenHeight">Screen height in pixels.</param>
    /// <param name="gap">Clear space to leave between the panel and anything it moves away from.</param>
    /// <param name="edgeInset">Pixels the panel keeps clear of every screen border.</param>
    /// <returns>The horizontal and vertical shift; (0, 0) when the panel is already clear.</returns>
    public static (double X, double Y) Place(
        MetricsRect panel,
        MetricsRect blocker,
        IReadOnlyList<MetricsRect>? occupied,
        double screenWidth,
        double screenHeight,
        double gap,
        double edgeInset
    )
    {
        if (!panel.IsFinite || !blocker.IsFinite)
            return (0, 0);
        if (!double.IsFinite(screenWidth) || !double.IsFinite(screenHeight))
            return (0, 0);
        if (screenWidth <= 0 || screenHeight <= 0)
            return (0, 0);

        var dx = 0.0;
        // The panel belongs on the clear side of the column. Only a panel that still reaches into the
        // column moves; one that already sits to its right is left alone.
        if (panel.MinX < blocker.MaxX + gap && panel.MaxX > blocker.MinX)
            dx = blocker.MaxX + gap - panel.MinX;

        var safeMaxX = screenWidth - edgeInset;
        var safeMinX = edgeInset;
        if (safeMaxX <= safeMinX)
            return (0, 0);
        // A column wider than the screen would push the panel off the far edge; the border wins,
        // because a panel outside the screen cannot be tapped at all.
        if (panel.MaxX + dx > safeMaxX)
            dx = safeMaxX - panel.MaxX;
        if (panel.MinX + dx < safeMinX)
            dx = safeMinX - panel.MinX;

        var dy = 0.0;
        if (occupied == null || occupied.Count == 0)
            return (dx, dy);

        // Dodging one icon can land the panel on the next one, so the candidates are all evaluated
        // against every icon at once and the shortest clear move wins.
        var placed = panel.Shift(dx, 0);
        var best = 0.0;
        var bestDistance = double.MaxValue;
        var found = false;
        foreach (var icon in occupied)
        {
            if (!icon.IsFinite)
                continue;
            // Below the icon, then above it: the panel lands just clear of that edge.
            Evaluate(icon.MinY - gap - placed.MaxY);
            Evaluate(icon.MaxY + gap - placed.MinY);
        }
        if (found)
            dy = best;
        return (dx, dy);

        void Evaluate(double wanted)
        {
            var low = edgeInset - panel.MinY;
            var high = screenHeight - edgeInset - panel.MaxY;
            if (low > high)
                return;
            var total = Math.Clamp(wanted, low, high);
            // A clamped move that ends where it started cannot have helped.
            if (Math.Abs(total) < 1e-6)
                return;
            var candidate = panel.Shift(dx, total);
            foreach (var other in occupied)
                if (other.IsFinite && Overlaps(candidate, other))
                    return;
            var distance = Math.Abs(total);
            if (distance >= bestDistance)
                return;
            best = total;
            bestDistance = distance;
            found = true;
        }
    }

    /// <summary>
    /// The leftover overlap between a placed panel and the rectangles it must not cover: positive
    /// when the correction above was not enough (a clamped move), so the caller can measure again and
    /// push the rest.
    /// </summary>
    public static double ResidualOverlap(MetricsRect placed, MetricsRect blocker, double gap)
    {
        if (!placed.IsFinite || !blocker.IsFinite)
            return 0;
        if (placed.MaxX <= blocker.MinX)
            return 0;
        // A panel already clear reports nothing instead of a negative demand.
        return Math.Max(0, blocker.MaxX + gap - placed.MinX);
    }
}
