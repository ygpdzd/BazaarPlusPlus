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
/// <remarks>
/// The board is found twice over, on purpose. The owning <see cref="CardTooltipController"/> is the
/// precise answer, but which controller instance draws the raised encounter is a runtime detail: it
/// depends on whether the long press uses the primary or the secondary column, and on whether the
/// controller has been rebuilt since. A build that only recognises the controller route silently
/// does nothing when that guess is wrong, which is indistinguishable from a patch that never loaded.
/// So when no controller names a column on the left half, the monster board is looked for directly:
/// an active <see cref="MonsterBoardTooltip"/> drawn on the left half *is* the mirrored encounter,
/// whatever instance owns it.
/// </remarks>
internal static class MonsterDetailLayout
{
    private const float ScanInterval = 1f / 6f;
    private const float SafeMarginFraction = 0.008f;
    private const float MaxShiftFraction = 0.30f;
    private const float MinUsefulPixels = 1f;
    private const int MaxFixups = 10;
    private const int MaxTreeNodes = 24;

    /// <summary>
    /// A board the game already fitted to the column would come back as "grow 1" and look unchanged.
    /// The request is a bigger board, so a board that is already at the measured fill still gains a
    /// little; 6% keeps it inside the column it just filled.
    /// </summary>
    private const float MinVisibleGrow = 1.06f;

    /// <summary>The portrait is only shrunk when it is big enough to be the raised encounter's art.</summary>
    private const float MinPortraitWidthFraction = 0.22f;
    private const float MinPortraitHeightFraction = 0.20f;

    private sealed class Tracked
    {
        public RectTransform Node = null!;
        public Vector3 ScaleHome;
        public Vector3 PositionHome;

        // What this pass last wrote. A node whose current value differs from it was moved by the
        // game since (the column was re-laid out), so that value becomes the new rest position
        // instead of being treated as our own offset.
        public Vector3 AppliedScale;
        public Vector3 AppliedPosition;
        public bool Applied;
        public int Fixups;
    }

    private static readonly Dictionary<IntPtr, Tracked> Boards = new();
    private static readonly Dictionary<IntPtr, Tracked> Portraits = new();
    private static readonly Dictionary<IntPtr, float> _dumpedAt = new();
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

            if (!FindDockedLeft(out var controller, out var column, out var board))
            {
                RestoreAll();
                return;
            }

            ApplyBoard(board, column);
            // The portrait is shrunk on its own evidence: while the detail column is on the left, the
            // raised encounter's art is the block that eats the height the item board needs. It does
            // not depend on the controller's lock flag, which is a state of the tooltip rather than
            // of this layout and is exactly the kind of extra condition that makes a fix look dead.
            ApplyPortrait(controller);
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
                state.Applied = false;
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
    /// Finds the open monster detail while it is drawn on the left half of the screen.
    /// </summary>
    /// <remarks>
    /// The dock's own bookkeeping is deliberately not consulted: what matters here is where the
    /// column actually is this frame, because the game re-places the tooltip on a long press.
    /// </remarks>
    private static bool FindDockedLeft(
        out CardTooltipController? controller,
        out Rect column,
        out MonsterBoardTooltip board
    )
    {
        controller = null;
        column = default;
        board = null!;
        var screenWidth = (float)Screen.width;

        // Route one: the controller that owns a column on the left half, and the board it names.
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
                var owned = candidate!._monsterBoardTooltip;
                if (owned == null || !owned.gameObject.activeInHierarchy)
                    continue;
                controller = candidate;
                column = bounds;
                board = owned;
                return true;
            }
            catch (System.Exception)
            {
                // A controller torn down between frames is simply not the open one.
            }
        }

        // Route two: no controller matched, but a monster board is drawn on the left half. Its own
        // parent is the column it has to fit, so the growth and the border correction still measure
        // against something real instead of a guessed screen fraction.
        foreach (var candidate in BoardsInScene())
        {
            try
            {
                var node = candidate.transform.TryCast<RectTransform>();
                if (node == null || !node.gameObject.activeInHierarchy)
                    continue;
                var canvas = TooltipPositionPatch.CanvasOf(node);
                if (!TooltipPositionPatch.TryScreenRect(node, canvas, out var bounds))
                    continue;
                if (bounds.center.x >= screenWidth * 0.5f)
                    continue;
                if (bounds.width < screenWidth * 0.05f)
                    continue;
                column = ColumnOf(node, bounds);
                board = candidate;
                Probe("monster_route_live_board");
                return true;
            }
            catch (System.Exception)
            {
                // A board torn down between frames is not the open one.
            }
        }
        return false;
    }

    /// <summary>The rect the board has to fit, measured from its parent when that parent is bigger.</summary>
    private static Rect ColumnOf(RectTransform node, Rect board)
    {
        try
        {
            var parent = node.parent;
            var rect = parent != null ? parent.TryCast<RectTransform>() : null;
            if (rect != null)
            {
                var canvas = TooltipPositionPatch.CanvasOf(rect.transform);
                if (
                    TooltipPositionPatch.TryScreenRect(rect, canvas, out var bounds)
                    && bounds.width > board.width
                    && bounds.width <= Screen.width * 0.99f
                )
                    return bounds;
            }
        }
        catch (System.Exception)
        {
            // An unreadable parent falls through to the screen-fraction column.
        }
        return new Rect(0f, 0f, Screen.width * 0.45f, Screen.height);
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

    private static List<MonsterBoardTooltip> BoardsInScene()
    {
        var list = new List<MonsterBoardTooltip>(2);
        try
        {
            var all = UnityEngine.Object.FindObjectsByType<MonsterBoardTooltip>(
                FindObjectsInactive.Exclude,
                FindObjectsSortMode.None
            );
            foreach (var candidate in all)
                if (candidate != null)
                    list.Add(candidate);
        }
        catch (System.Exception)
        {
            // A runtime without the enum scan has the controller route only.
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
        // board's parent happens to use. A board the game already fitted comes back as 1 and gains
        // the minimum step instead, because "already as wide as the column" still reads as "did not
        // change" to the player who asked for a bigger board.
        var grow = MonsterDetailMetrics.BoardGrow(boardRect.width, column.width);
        if (grow <= 1.0001f && boardRect.width > Screen.width * 0.06f)
            grow = MinVisibleGrow;
        node.localScale = state.ScaleHome * grow;
        state.AppliedScale = node.localScale;
        state.Applied = true;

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
        if (wanted > MinUsefulPixels && state.Fixups < MaxFixups)
        {
            state.Fixups++;
            ShiftRight(node, state, wanted);
        }

        if (DumpNow(node.Pointer))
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
                        + state.Fixups.ToString(CultureInfo.InvariantCulture)
                        + " canvas="
                        + (canvas != null ? canvas.name : "none")
                        + " path="
                        + Path(node)
                        + SocketsDescribe(board)
                )
            );
        }
    }

    /// <summary>
    /// Grows the raised encounter's portrait down: it is the block that eats the height the item
    /// board needs, and it only exists while the card is held up.
    /// </summary>
    private static void ApplyPortrait(CardTooltipController? controller)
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
            if (controller != null)
                DumpTree(controller);
            return;
        }
        if (previews == null || previews.Length == 0)
        {
            Probe("monster_no_preview");
            if (controller != null)
                DumpTree(controller);
            return;
        }

        var applied = false;
        foreach (var preview in previews)
        {
            try
            {
                if (preview == null || preview._portraitImage == null)
                    continue;
                var node = preview._rectTransform;
                if (node == null || !node.gameObject.activeInHierarchy)
                    continue;
                var canvas = TooltipPositionPatch.CanvasOf(node.transform);
                if (!TooltipPositionPatch.TryScreenRect(node, canvas, out var rect))
                    continue;
                // Only the raised encounter's art is that big; card thumbnails in a hand or a shelf
                // are not, and shrinking those would be a different, unwanted change.
                if (rect.width < Screen.width * MinPortraitWidthFraction)
                    continue;
                if (rect.height < Screen.height * MinPortraitHeightFraction)
                    continue;
                var state = Track(Portraits, node);
                node.localScale = state.ScaleHome * MonsterDetailMetrics.PortraitScale;
                state.AppliedScale = node.localScale;
                state.Applied = true;
                applied = true;
                if (DumpNow(node.Pointer))
                {
                    var portraitImage = preview._portraitImage;
                    var portraitRect = "none";
                    if (portraitImage != null && portraitImage.rectTransform != null)
                    {
                        if (TooltipPositionPatch.TryScreenRect(portraitImage.rectTransform, canvas, out var pr))
                            portraitRect = Describe(pr)
                                + "s="
                                + portraitImage.rectTransform.localScale.x.ToString(
                                    "0.##",
                                    CultureInfo.InvariantCulture
                                );
                    }
                    AndroidPatchHost.ReportProbeError(
                        "monster_portrait",
                        new System.InvalidOperationException(
                            "scale="
                                + MonsterDetailMetrics.PortraitScale.ToString("0.###", CultureInfo.InvariantCulture)
                                + " preview="
                                + Describe(rect)
                                + " portrait="
                                + portraitRect
                                + " path="
                                + Path(node)
                        )
                    );
                }
            }
            catch (System.Exception)
            {
                // A preview torn down between frames is not the raised one.
            }
        }
        if (!applied)
        {
            Probe("monster_no_preview");
            if (controller != null)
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
                AppliedScale = node.localScale,
                AppliedPosition = node.localPosition,
            };
            tracked[node.Pointer] = state;
            return state;
        }
        // The game re-lays the column out on every long press; when it does, the node lands somewhere
        // this pass did not put it. That position is the new native rest, not a stale offset.
        try
        {
            if (state.Applied && (node.localPosition - state.AppliedPosition).sqrMagnitude > 1e-4f)
            {
                state.PositionHome = node.localPosition;
                state.AppliedPosition = node.localPosition;
            }
            if (state.Applied && (node.localScale - state.AppliedScale).sqrMagnitude > 1e-6f)
            {
                state.ScaleHome = node.localScale;
                state.AppliedScale = node.localScale;
            }
        }
        catch (System.Exception)
        {
            // A node torn down between frames keeps whatever rest position it had.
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
        state.AppliedPosition = node.localPosition;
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

    /// <summary>
    /// Probes again a few seconds after the last report, so a re-opened tooltip (a fresh long press in
    /// a run, not the preloaded one in the menu) also reports its real geometry instead of being
    /// swallowed by a one-shot flag.
    /// </summary>
    private static bool DumpNow(IntPtr pointer)
    {
        var now = Time.unscaledTime;
        if (_dumpedAt.TryGetValue(pointer, out var last) && now - last < 3f)
            return false;
        _dumpedAt[pointer] = now;
        return true;
    }

    /// <summary>
    /// Names and measures the parts of the board the player calls the "阵容": the item sockets, the
    /// carpet they sit on, the skill row and the health readout. Their screen rectangles are what the
    /// growth and shift have to be solved against.
    /// </summary>
    private static string SocketsDescribe(MonsterBoardTooltip board)
    {
        try
        {
            var canvas = TooltipPositionPatch.CanvasOf(board.transform);
            var text = new StringBuilder();
            var sockets = board._sockets;
            if (sockets != null)
            {
                text.Append(" sockets=").Append(sockets.Length);
                for (var i = 0; i < sockets.Length && i < 10; i++)
                {
                    var socket = sockets[i];
                    if (socket == null)
                    {
                        text.Append(" null");
                        continue;
                    }
                    if (TooltipPositionPatch.TryScreenRect(socket, canvas, out var r))
                        text.Append(' ')
                            .Append(i)
                            .Append(':')
                            .Append(Describe(r))
                            .Append("s=")
                            .Append(socket.localScale.x.ToString("0.##", CultureInfo.InvariantCulture));
                    else
                        text.Append(' ').Append(i).Append(":norect");
                }
            }
            else
            {
                text.Append(" sockets=null");
            }
            var carpet = board._carpetImage;
            if (carpet != null && carpet.rectTransform != null)
            {
                if (TooltipPositionPatch.TryScreenRect(carpet.rectTransform, canvas, out var cr))
                    text.Append(" carpet=").Append(Describe(cr));
            }
            var skill = board._skillParent;
            if (skill != null && TooltipPositionPatch.TryScreenRect(skill, canvas, out var sr))
                text.Append(" skill=")
                    .Append(Describe(sr))
                    .Append("s=")
                    .Append(skill.localScale.x.ToString("0.##", CultureInfo.InvariantCulture));
            var health = board._healthText;
            if (health != null && health.rectTransform != null)
            {
                if (TooltipPositionPatch.TryScreenRect(health.rectTransform, canvas, out var hr))
                    text.Append(" health=").Append(Describe(hr));
            }
            return text.ToString();
        }
        catch (System.Exception)
        {
            return " sockets:error";
        }
    }
}
