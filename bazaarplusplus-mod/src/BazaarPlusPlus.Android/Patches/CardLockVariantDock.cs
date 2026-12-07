#nullable enable
using System.Globalization;
using System.Text;
using BazaarPlusPlus.Mobile.Previews;
using Il2CppTheBazaar.UI.Tooltips;
using UnityEngine;
using UnityEngine.UI;

namespace BazaarPlusPlus.Android.Patches;

/// <summary>
/// Keeps the card lock panel (the level and enchantment pickers) out from under the detail column.
/// </summary>
/// <remarks>
/// A long press raises the card and opens the detail column plus <see cref="CardLockVariantPanel"/>.
/// The game puts that panel on the left, which is free space while the column is on the right; once
/// BPP mirrors the column to the left edge the two stack on top of each other and the pickers cannot
/// be tapped. The panel is moved to the clear side of the column, kept inside the screen border, and
/// pushed off BPP's own touch icons when it would otherwise cover them.
/// Every write is absolute from the position the panel had when it opened, and it is restored as soon
/// as the column is no longer on the left.
/// </remarks>
internal static class CardLockVariantDock
{
    private const float ScanInterval = 1f / 8f;
    private const float MinUsefulPixels = 1.5f;
    private const float MinIconPixels = 6f;
    private const int MaxIcons = 12;

    private sealed class Tracked
    {
        public RectTransform Node = null!;
        public Vector3 Home;
    }

    private static readonly Dictionary<IntPtr, Tracked> _tracked = new();
    private static readonly HashSet<string> _stages = new();
    private static readonly Dictionary<IntPtr, float> _dumped = new();
    private static float _nextScan;
    private static int _errors;

    /// <summary>Called from the tooltip late pass, after the game has placed both the card and the panel.</summary>
    public static void Tick()
    {
        try
        {
            var now = Time.unscaledTime;
            if (now < _nextScan)
                return;
            _nextScan = now + ScanInterval;

            var panel = CardLockVariantPanel.Active;
            var root = panel != null ? panel._panelRoot : null;
            if (root == null || !root.gameObject.activeInHierarchy)
            {
                RestoreAll();
                return;
            }
            if (!ColumnOnLeft(out var columnRect))
            {
                RestoreAll();
                return;
            }
            Apply(root, columnRect);
        }
        catch (System.Exception exception)
        {
            if (System.Threading.Interlocked.Increment(ref _errors) <= 5)
                AndroidPatchHost.ReportProbeError("lock_variant_layout", exception);
        }
    }

    /// <summary>Puts the panel back where the game had it.</summary>
    public static void RestoreAll()
    {
        foreach (var state in _tracked.Values)
        {
            try
            {
                if (state.Node != null)
                    state.Node.localPosition = state.Home;
            }
            catch (System.Exception)
            {
                // The panel went away with its tooltip.
            }
        }
        _tracked.Clear();
    }

    private static void Apply(RectTransform root, Rect columnRect)
    {
        var canvas = TooltipPositionPatch.CanvasOf(root.transform);
        // The panel root is full-screen, so moving it never moves the picker buttons inside. The
        // level / enchantment pickers are the concrete Selectable controls under the root; collect
        // them and move those, not the root.
        var controls = CollectControls(root);
        if (controls.Count == 0)
        {
            Probe("lock_variant_no_controls");
            return;
        }

        MetricsRect? bounds = null;
        foreach (var rt in controls)
        {
            if (!TooltipPositionPatch.TryScreenRect(rt, canvas, out var r))
                continue;
            var m = ToRect(r);
            if (!m.IsFinite)
                continue;
            bounds = bounds.HasValue ? Union(bounds.Value, m) : m;
        }
        if (!bounds.HasValue)
        {
            Probe("lock_variant_no_controls");
            return;
        }

        var screenWidth = (double)Screen.width;
        var screenHeight = (double)Screen.height;
        var edge = screenWidth * LockVariantMetrics.EdgeInsetFraction;

        var (dx, dy) = LockVariantMetrics.Place(
            bounds.Value,
            ToRect(columnRect),
            IconRects(),
            screenWidth,
            screenHeight,
            LockVariantMetrics.Gap,
            edge
        );

        if (Math.Abs(dx) < MinUsefulPixels && Math.Abs(dy) < MinUsefulPixels)
            return;

        foreach (var rt in controls)
            ShiftNode(rt, (float)dx, (float)dy);

        if (DumpNow(root.Pointer))
        {
            DumpPanelHierarchy(root);
            AndroidPatchHost.ReportProbeError(
                "lock_variant_dock",
                new System.InvalidOperationException(
                    "bounds="
                        + DescribeBounds(bounds.Value)
                        + " column="
                        + Describe(columnRect)
                        + " shift="
                        + dx.ToString("0.#", CultureInfo.InvariantCulture)
                        + ","
                        + dy.ToString("0.#", CultureInfo.InvariantCulture)
                        + " controls="
                        + controls.Count.ToString(CultureInfo.InvariantCulture)
                        + " icons="
                        + IconRects().Count.ToString(CultureInfo.InvariantCulture)
                        + " path="
                        + Path(root)
                )
            );
        }
    }

    /// <summary>
    /// The concrete picker controls under the panel root: buttons, dropdowns and other Selectables.
    /// These are what the player taps, so these are what have to move.
    /// </summary>
    private static List<RectTransform> CollectControls(RectTransform root)
    {
        var result = new List<RectTransform>(8);
        try
        {
            var selectables = root.GetComponentsInChildren<Selectable>(true);
            foreach (var selectable in selectables)
            {
                if (selectable == null || !selectable.gameObject.activeInHierarchy)
                    continue;
                var rt = selectable.GetComponent<RectTransform>();
                if (rt == null)
                    continue;
                result.Add(rt);
            }
        }
        catch (System.Exception)
        {
            // No controls this frame: the list stays empty and the caller reports it once.
        }
        return result;
    }

    /// <summary>
    /// Lists the panel's own node tree once, so the concrete picker row (the level / enchantment
    /// buttons) can be found by name and anchor on the next build. The panel root itself measures
    /// full-screen, so it is the inner selectables that have to move, not the root.
    /// </summary>
    private static void DumpPanelHierarchy(RectTransform root)
    {
        try
        {
            var canvas = TooltipPositionPatch.CanvasOf(root.transform);
            var text = new StringBuilder("lock_variant_nodes root=").Append(root.name);
            text.Append('\n').Append(PanelNodeLine(root, canvas));
            var count = 0;
            foreach (var node in root.GetComponentsInChildren<RectTransform>(true))
            {
                if (node == null || !node.gameObject.activeInHierarchy)
                    continue;
                if (count++ >= 48)
                    break;
                text.Append('\n').Append(PanelNodeLine(node, canvas));
            }
            AndroidPatchHost.ReportProbeError(
                "lock_variant_nodes",
                new System.InvalidOperationException(text.ToString())
            );
        }
        catch (System.Exception)
        {
            // A hierarchy dump that fails is not worth reporting over the layout itself.
        }
    }

    private static string PanelNodeLine(RectTransform node, Canvas? canvas)
    {
        var text = new StringBuilder(Path(node));
        if (TooltipPositionPatch.TryScreenRect(node, canvas, out var rect))
            text.Append(' ').Append(Describe(rect));
        else
            text.Append(" (no-rect)");
        text.Append(" anchor=")
            .Append(node.anchorMin.x.ToString("0.##", CultureInfo.InvariantCulture))
            .Append(',')
            .Append(node.anchorMin.y.ToString("0.##", CultureInfo.InvariantCulture))
            .Append('~')
            .Append(node.anchorMax.x.ToString("0.##", CultureInfo.InvariantCulture))
            .Append(',')
            .Append(node.anchorMax.y.ToString("0.##", CultureInfo.InvariantCulture));
        text.Append(" pivot=")
            .Append(node.pivot.x.ToString("0.##", CultureInfo.InvariantCulture))
            .Append(',')
            .Append(node.pivot.y.ToString("0.##", CultureInfo.InvariantCulture));
        text.Append(" pos=")
            .Append(node.localPosition.x.ToString("0", CultureInfo.InvariantCulture))
            .Append(',')
            .Append(node.localPosition.y.ToString("0", CultureInfo.InvariantCulture));
        var selectable = node.GetComponent<Selectable>();
        if (selectable != null)
            text.Append(" selectable=").Append(selectable.GetIl2CppType().Name);
        var button = node.GetComponent<Button>();
        if (button != null)
            text.Append(" button=yes");
        var dropdown = node.GetComponent<TMP_Dropdown>();
        if (dropdown != null)
            text.Append(" dropdown=yes");
        var image = node.GetComponent<Image>();
        if (image != null)
            text.Append(" img=").Append(image.sprite != null ? image.sprite.name : "no-sprite");
        return text.ToString();
    }

    private static void ShiftNode(RectTransform node, float dx, float dy)
    {
        TrackControl(node);
        var parent = node.parent;
        var scale = parent != null ? parent.lossyScale : Vector3.one;
        var sx = Mathf.Abs(scale.x) > 1e-5f ? scale.x : 1f;
        var sy = Mathf.Abs(scale.y) > 1e-5f ? scale.y : 1f;
        node.localPosition += new Vector3(dx / sx, dy / sy, 0f);
    }

    private static Tracked TrackControl(RectTransform node)
    {
        if (!_tracked.TryGetValue(node.Pointer, out var state))
        {
            state = new Tracked { Node = node, Home = node.localPosition };
            _tracked[node.Pointer] = state;
        }
        return state;
    }

    private static MetricsRect Union(MetricsRect a, MetricsRect b) =>
        new(
            Math.Min(a.MinX, b.MinX),
            Math.Min(a.MinY, b.MinY),
            Math.Max(a.MaxX, b.MaxX),
            Math.Max(a.MaxY, b.MaxY)
        );

    private static string DescribeBounds(MetricsRect rect) =>
        "("
        + rect.MinX.ToString("0", CultureInfo.InvariantCulture)
        + ","
        + rect.MinY.ToString("0", CultureInfo.InvariantCulture)
        + " "
        + rect.Width.ToString("0", CultureInfo.InvariantCulture)
        + "x"
        + rect.Height.ToString("0", CultureInfo.InvariantCulture)
        + ")";

    /// <summary>
    /// True while a detail column is drawn on the left half of the screen. Measured, not read from the
    /// dock's bookkeeping: the panel has to move whenever the column is on the left, whatever put it
    /// there.
    /// </summary>
    /// <remarks>
    /// The width test is a preference, not a requirement. A controller rect that is already on the
    /// left half is the column even when it measures narrower than a column usually does: this runs
    /// for every card, not just encounters, and a rect that fails the width test while sitting on the
    /// left is far more likely to be a differently layered column than a tooltip anchored on a card.
    /// Requiring the width is what makes a build do nothing at all on a layout it did not predict.
    /// </remarks>
    private static bool ColumnOnLeft(out Rect column)
    {
        column = default;
        Rect narrow = default;
        var hasNarrow = false;
        foreach (var controller in Controllers())
        {
            try
            {
                var rect = controller != null ? controller.rectTransform : null;
                if (rect == null || !rect.gameObject.activeInHierarchy)
                    continue;
                var canvas = TooltipPositionPatch.CanvasOf(rect.transform);
                if (!TooltipPositionPatch.TryScreenRect(rect, canvas, out var bounds))
                    continue;
                if (bounds.width > Screen.width * 0.99f)
                    continue;
                if (bounds.center.x >= Screen.width * 0.5f)
                    continue;
                if (bounds.width >= Screen.width * 0.12f)
                {
                    column = bounds;
                    return true;
                }
                if (!hasNarrow)
                {
                    narrow = bounds;
                    hasNarrow = true;
                }
            }
            catch (System.Exception)
            {
                // A controller torn down between frames is simply not the open one.
            }
        }
        if (hasNarrow)
        {
            column = narrow;
            return true;
        }
        return false;
    }

    private static List<CardTooltipController> Controllers()
    {
        var list = new List<CardTooltipController>(4);
        try
        {
            var host = Il2CppTheBazaar.Data.TooltipParentComponent;
            if (host != null)
            {
                if (host.CardTooltipController != null)
                    list.Add(host.CardTooltipController);
                if (host.SecondaryCardTooltipController != null)
                    list.Add(host.SecondaryCardTooltipController);
            }
        }
        catch (System.Exception)
        {
            // The host is not up yet; the scene scan below still covers the open controller.
        }
        try
        {
            var all = UnityEngine.Object.FindObjectsByType<CardTooltipController>(
                FindObjectsInactive.Exclude,
                FindObjectsSortMode.None
            );
            foreach (var controller in all)
                if (controller != null && !list.Contains(controller))
                    list.Add(controller);
        }
        catch (System.Exception)
        {
            // Older runtimes without FindObjectsByType keep the host-only list.
        }
        return list;
    }

    /// <summary>
    /// BPP's own touch icons live on their own overlay canvas above the game's UI, so the panel would
    /// cover them even when it clears the column.
    /// </summary>
    private static List<MetricsRect> IconRects()
    {
        var result = new List<MetricsRect>(MaxIcons);
        try
        {
            var canvases = UnityEngine.Object.FindObjectsByType<Canvas>(
                FindObjectsInactive.Exclude,
                FindObjectsSortMode.None
            );
            foreach (var canvas in canvases)
            {
                if (canvas == null || !canvas.name.StartsWith("BPP.TouchHud", StringComparison.Ordinal))
                    continue;
                var rects = canvas.GetComponentsInChildren<RectTransform>(true);
                foreach (var rect in rects)
                {
                    if (rect == null || !rect.gameObject.activeInHierarchy)
                        continue;
                    if (!TooltipPositionPatch.TryScreenRect(rect, canvas, out var bounds))
                        continue;
                    if (bounds.width < MinIconPixels || bounds.height < MinIconPixels)
                        continue;
                    result.Add(ToRect(bounds));
                    if (result.Count >= MaxIcons)
                        return result;
                }
            }
        }
        catch (System.Exception)
        {
            // No overlay canvas in this frame: the column shift alone still applies.
        }
        return result;
    }

    private static MetricsRect ToRect(Rect rect) =>
        new(rect.xMin, rect.yMin, rect.xMax, rect.yMax);

    private static string Describe(Rect rect) =>
        "("
        + rect.xMin.ToString("0", CultureInfo.InvariantCulture)
        + ","
        + rect.yMin.ToString("0", CultureInfo.InvariantCulture)
        + " "
        + rect.width.ToString("0", CultureInfo.InvariantCulture)
        + "x"
        + rect.height.ToString("0", CultureInfo.InvariantCulture)
        + ")";

    private static string Path(Transform? node)
    {
        var parts = new List<string>(6);
        for (var depth = 0; node != null && depth < 6; depth++)
        {
            parts.Add(node.name);
            node = node.parent;
        }
        parts.Reverse();
        return string.Join("/", parts);
    }

    private static void Probe(string stage)
    {
        if (_stages.Add(stage))
            AndroidPatchHost.ReportProbeError(
                "lock_variant_stage",
                new System.InvalidOperationException(stage)
            );
    }

    private static bool DumpNow(IntPtr pointer)
    {
        var now = Time.unscaledTime;
        if (_dumped.TryGetValue(pointer, out var last) && now - last < 3f)
            return false;
        _dumped[pointer] = now;
        return true;
    }
}
