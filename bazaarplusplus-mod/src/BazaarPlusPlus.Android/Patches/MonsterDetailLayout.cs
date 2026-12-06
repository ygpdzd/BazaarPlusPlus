#nullable enable
using System.Globalization;
using System.Text;
using BazaarPlusPlus.Mobile.Previews;
using Il2CppTheBazaar.UI;
using Il2CppTheBazaar.UI.Tooltips;
using UnityEngine;
using UnityEngine.UI;

namespace BazaarPlusPlus.Android.Patches;

/// <summary>
/// Rebalances the monster ("野怪") detail view once the detail column is mirrored to the left edge.
/// </summary>
/// <remarks>
/// The game lays an encounter out for the native right-hand column: the portrait takes most of the
/// card and the item board below it is fitted to a narrow strip, anchored hard to the left. With the
/// column on the right that reads fine; mirrored to the left, the art and the board are the first
/// things the screen border cuts, and the board stays small while the portrait keeps its height.
/// So while the column is drawn on the left: the portrait of the raised encounter is scaled back, the
/// item board is grown until it fills the column, and both are pushed back inside the left border by
/// the overhang that was measured, not by a guessed constant.
/// </remarks>
internal static class MonsterDetailLayout
{
    private const float ScanInterval = 1f / 6f;
    private const float SafeMarginFraction = 0.008f;
    private const float MaxShiftFraction = 0.30f;
    private const float MinUsefulPixels = 1f;
    private const int MaxFixups = 10;
    private const int MaxTreeNodes = 24;

    private sealed class Tracked
    {
        public RectTransform Node = null!;
        public Vector3 ScaleHome;
        public Vector3 PositionHome;
        public float Offset;
        public int Fixups;
    }

    private static readonly Dictionary<IntPtr, Tracked> Boards = new();
    private static readonly Dictionary<IntPtr, Tracked> Portraits = new();
    private static readonly HashSet<IntPtr> Dumped = new();
    private static readonly HashSet<IntPtr> Trees = new();
    private static readonly HashSet<string> Stages = new();

    private static float _nextScan;
    private static int _errorReports;

    /// <summary>
    /// Called from the tooltip late pass: after the game has laid the column out for this frame.
    /// </summary>
    public static void Tick()
    {
        try
        {
            var now = Time.unscaledTime;
            if (now < _nextScan)
                return;
            _nextScan = now + ScanInterval;

            if (!FindDockedLeft(out var controller, out var column))
            {
                RestoreAll();
                return;
            }

            // The board and the portrait are discovered separately and applied separately: a missing
            // board must not stop the portrait from shrinking, and vice versa.
            var board = controller._monsterBoardTooltip;
            if (board != null && board.gameObject.activeInHierarchy)
                ApplyBoard(board, column);
            else
                Restore(Boards);

            if (Locked(controller))
                ApplyPortrait(controller);
            else
                Restore(Portraits);
        }
        catch (System.Exception exception)
        {
            if (System.Threading.Interlocked.Increment(ref _errorReports) <= 5)
                AndroidPatchHost.ReportProbeError("monster_detail_layout", exception);
        }
    }

    /// <summary>Puts every scaled and shifted node back where the game left it.</summary>
    public static void RestoreAll()
    {
        Restore(Boards);
        Restore(Portraits);
    }

    private static void Restore(Dictionary<IntPtr, Tracked> tracked)
    {
        foreach (var state in tracked.Values)
        {
            try
            {
                if (state.Node == null)
                    continue;
                state.Node.localScale = state.ScaleHome;
                state.Node.localPosition = state.PositionHome;
                state.Offset = 0;
                state.Fixups = 0;
            }
            catch (System.Exception)
            {
                // A node destroyed with its tooltip has nothing left to restore.
            }
        }
        tracked.Clear();
    }

    /// <summary>
    /// Finds the open detail column while it is drawn on the left half of the screen, and the
    /// controller that owns it.
    /// </summary>
    /// <remarks>
    /// The dock's own bookkeeping is deliberately not consulted: what matters here is where the column
    /// actually is this frame, because the game re-places the tooltip on a long press.
    /// </remarks>
    private static bool FindDockedLeft(out CardTooltipController controller, out Rect column)
    {
        controller = null!;
        column = default;
        var screenWidth = (float)Screen.width;
        foreach (var candidate in Controllers())
        {
            try
            {
                var rect = candidate != null ? candidate.rectTransform : null;
                if (rect == null || !rect.gameObject.activeInHierarchy)
                    continue;
                var canvas = TooltipPositionPatch.CanvasOf(rect.transform);
                if (!TooltipPositionPatch.TryScreenRect(rect, canvas, out var bounds))
                    continue;
                // A column fills a side of the screen; a tooltip anchored on the board does not.
                if (bounds.width < screenWidth * 0.2f || bounds.width > screenWidth * 0.99f)
                    continue;
                if (bounds.center.x >= screenWidth * 0.5f)
                    continue;
                controller = candidate!;
                column = bounds;
                return true;
            }
            catch (System.Exception)
            {
                // A controller torn down between frames is simply not the open one.
            }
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
            foreach (var candidate in all)
                if (candidate != null && !list.Contains(candidate))
                    list.Add(candidate);
        }
        catch (System.Exception)
        {
            // Older runtimes without FindObjectsByType keep the host-only list.
        }
        return list;
    }

    private static void ApplyBoard(MonsterBoardTooltip board, Rect column)
    {
        var node = board.transform.TryCast<RectTransform>();
        if (node == null)
        {
            Probe("monster_no_board_rect");
            return;
        }
        var canvas = TooltipPositionPatch.CanvasOf(node.transform);
        if (!TooltipPositionPatch.TryScreenRect(node, canvas, out var boardRect))
        {
            Probe("monster_no_board_measure");
            return;
        }

        var state = Track(Boards, node);
        // Grown against the column as measured on screen, so the ratio holds whatever local units the
        // board's parent happens to use. A board the game already fitted comes back as 1 and stays.
        var grow = MonsterDetailMetrics.BoardGrow(boardRect.width, column.width);
        node.localScale = state.ScaleHome * grow;

        // Scaling changes the board's own footprint, so measure again before deciding the overhang.
        if (grow > 1.0001f && !TooltipPositionPatch.TryScreenRect(node, canvas, out boardRect))
        {
            Probe("monster_no_board_measure");
            return;
        }

        var minX = boardRect.xMin;
        var maxX = boardRect.xMax;
        // Only the graphics this board actually draws decide the overhang: the carpet carries the
        // item sockets, and the health number sits beside it.
        var carpet = board._carpetImage;
        if (carpet != null && TooltipPositionPatch.TryScreenRect(carpet.rectTransform, canvas, out var carpetRect))
        {
            minX = Mathf.Min(minX, carpetRect.xMin);
            maxX = Mathf.Max(maxX, carpetRect.xMax);
        }
        var health = board._healthText;
        if (health != null && TooltipPositionPatch.TryScreenRect(health.rectTransform, canvas, out var healthRect))
        {
            minX = Mathf.Min(minX, healthRect.xMin);
            maxX = Mathf.Max(maxX, healthRect.xMax);
        }

        var safeMin = Screen.width * SafeMarginFraction;
        var needed = (float)MonsterDetailMetrics.ShiftIntoView(
            minX,
            maxX,
            safeMin,
            Screen.width - safeMin
        );
        // The shift is capped against the column: one stray graphic hanging far outside the board
        // must not drag the whole board across the panel.
        var cap = Mathf.Max(0f, column.width * MaxShiftFraction);
        var wanted = Mathf.Min(needed, cap);
        if (wanted > state.Offset + MinUsefulPixels && state.Fixups < MaxFixups)
        {
            state.Offset = wanted;
            state.Fixups++;
            ShiftRight(node, state, wanted);
        }

        if (Dumped.Add(node.Pointer))
        {
            AndroidPatchHost.ReportProbeError(
                "monster_detail",
                new System.InvalidOperationException(
                    "grow="
                        + grow.ToString("0.###", CultureInfo.InvariantCulture)
                        + " board="
                        + Describe(boardRect)
                        + " column="
                        + Describe(column)
                        + " shift="
                        + state.Offset.ToString("0.#", CultureInfo.InvariantCulture)
                        + " canvas="
                        + (canvas != null ? canvas.name : "none")
                        + " path="
                        + Path(node)
                )
            );
        }
    }

    /// <summary>
    /// Grows the raised encounter's portrait down: it is the block that eats the height the item
    /// board needs, and it only exists while the card is held up.
    /// </summary>
    private static void ApplyPortrait(CardTooltipController controller)
    {
        CardPreviewEncounter[]? previews;
        try
        {
            previews = UnityEngine.Object.FindObjectsByType<CardPreviewEncounter>(
                FindObjectsInactive.Exclude,
                FindObjectsSortMode.None
            );
        }
        catch (System.Exception)
        {
            Probe("monster_no_preview_api");
            DumpTree(controller);
            return;
        }
        if (previews == null || previews.Length == 0)
        {
            Probe("monster_no_preview");
            DumpTree(controller);
            return;
        }

        var applied = false;
        foreach (var preview in previews)
        {
            if (preview == null || preview._portraitImage == null)
                continue;
            var node = preview._rectTransform;
            if (node == null || !node.gameObject.activeInHierarchy)
                continue;
            var state = Track(Portraits, node);
            node.localScale = state.ScaleHome * MonsterDetailMetrics.PortraitScale;
            applied = true;
            if (Dumped.Add(node.Pointer))
            {
                AndroidPatchHost.ReportProbeError(
                    "monster_portrait",
                    new System.InvalidOperationException(
                        "scale="
                            + MonsterDetailMetrics.PortraitScale.ToString("0.###", CultureInfo.InvariantCulture)
                            + " rect="
                            + node.rect.width.ToString("0.#", CultureInfo.InvariantCulture)
                            + "x"
                            + node.rect.height.ToString("0.#", CultureInfo.InvariantCulture)
                            + " path="
                            + Path(node)
                    )
                );
            }
        }
        if (!applied)
        {
            Probe("monster_no_preview");
            DumpTree(controller);
        }
    }

    /// <summary>
    /// Lists the large nodes of the open column once per column. This is what says where the portrait
    /// and the board really live when the names above do not match this build.
    /// </summary>
    private static void DumpTree(CardTooltipController controller)
    {
        try
        {
            var root = controller.rectTransform;
            if (root == null || !Trees.Add(root.Pointer))
                return;
            var canvas = TooltipPositionPatch.CanvasOf(root.transform);
            var text = new StringBuilder("monster_tree root=").Append(root.name);
            var count = 0;
            foreach (var node in root.GetComponentsInChildren<RectTransform>(true))
            {
                if (node == null || !node.gameObject.activeInHierarchy)
                    continue;
                if (!TooltipPositionPatch.TryScreenRect(node, canvas, out var rect))
                    continue;
                if (rect.width < Screen.width * 0.08f)
                    continue;
                text.Append("\n ")
                    .Append(Path(node))
                    .Append(' ')
                    .Append(Describe(rect))
                    .Append(" s=")
                    .Append(node.localScale.x.ToString("0.##", CultureInfo.InvariantCulture));
                if (++count >= MaxTreeNodes)
                    break;
            }
            AndroidPatchHost.ReportProbeError(
                "monster_tree",
                new System.InvalidOperationException(text.ToString())
            );
        }
        catch (System.Exception)
        {
            // A dump that fails is not worth reporting over the layout itself.
        }
    }

    private static Tracked Track(Dictionary<IntPtr, Tracked> tracked, RectTransform node)
    {
        if (!tracked.TryGetValue(node.Pointer, out var state))
        {
            state = new Tracked
            {
                Node = node,
                ScaleHome = node.localScale,
                PositionHome = node.localPosition,
            };
            tracked[node.Pointer] = state;
        }
        return state;
    }

    private static void ShiftRight(RectTransform node, Tracked state, float pixels)
    {
        // A layout group would overwrite the position on its next rebuild, so the shift is skipped
        // there instead of being applied for one frame and lost.
        var parent = node.parent;
        if (parent != null && parent.GetComponent<LayoutGroup>() != null)
        {
            Probe("monster_board_in_layout");
            return;
        }
        var scale = parent != null ? parent.lossyScale.x : 0f;
        if (Mathf.Abs(scale) < 1e-5f)
            return;
        node.localPosition = state.PositionHome + Vector3.right * (pixels / scale);
    }

    private static bool Locked(CardTooltipController controller)
    {
        try
        {
            return controller.IsLocked;
        }
        catch (System.Exception)
        {
            return false;
        }
    }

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
        if (Stages.Add(stage))
            AndroidPatchHost.ReportProbeError(
                "monster_detail_stage",
                new System.InvalidOperationException(stage)
            );
    }
}
