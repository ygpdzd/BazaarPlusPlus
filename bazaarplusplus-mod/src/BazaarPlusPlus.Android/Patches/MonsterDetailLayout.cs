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
    private const float MinUsefulPixels = 1f;
    private const int MaxTreeNodes = 24;

    /// <summary>
    /// How long the docked detail may go missing before the layout is restored. The tooltip animates
    /// and the controller re-links its board across a long press, so a single frame (or a couple of
    /// scans) where FindDockedLeft comes up empty is normal. Restoring on that instant was the
    /// "board flashes back to its old place for a frame" the player saw; only a persistent miss means
    /// the detail actually closed.
    /// </summary>
    private const float RestoreGraceSeconds = 0.6f;

    /// <summary>Clear space left between the board's left edge and the detail column's right edge.</summary>
    private const float ColumnClearGapPixels = 12f;

    /// <summary>The portrait is only shrunk when it is big enough to be the raised encounter's art.</summary>
    private const float MinPortraitWidthFraction = 0.22f;
    private const float MinPortraitHeightFraction = 0.20f;

    /// <summary>
    /// The monster portrait ("头像") node keeps this share of its native scale. The game draws it at
    /// scale 2 (100px on screen); the player asked for a smaller portrait, so it is drawn at 0.7 of
    /// that (scale 1.4, 70px). Applied around the node's own pivot, so its centre stays put.
    /// </summary>
    private const float PortraitTargetScale = 0.7f;

    /// <summary>
    /// The roster ("阵容") node grows by this multiple of its native scale. The carpet carries the ten
    /// item sockets; scaling the carpet scales its children too, so the whole grid grows together.
    /// </summary>
    private const float RosterTargetScale = 1.25f;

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
    private static readonly Dictionary<IntPtr, Tracked> Scalings = new();
    private static readonly Dictionary<IntPtr, float> _dumpedAt = new();
    private static readonly HashSet<IntPtr> Trees = new();
    private static readonly HashSet<string> Stages = new();

    private static float _nextScan;
    private static int _errorReports;
    private static float _lastDockedAt;
    private static float _lastRestoreReport;
    private static int _restoreCount;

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
                // A one- or two-frame miss while the tooltip animates is not a close: hold the layout
                // and only restore once the detail has stayed gone for the grace window.
                if (now - _lastDockedAt > RestoreGraceSeconds)
                    RestoreAll();
                return;
            }

            _lastDockedAt = now;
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
        _restoreCount++;
        var now = Time.unscaledTime;
        // Report the restore rate so the next build can tell a real close from a flicker: with the
        // grace window in place the count should only rise when the detail actually closes.
        if (now - _lastRestoreReport > 3f)
        {
            _lastRestoreReport = now;
            AndroidPatchHost.ReportProbeError(
                "monster_restore",
                new System.InvalidOperationException(
                    "restoreCount="
                    + _restoreCount.ToString(CultureInfo.InvariantCulture)
                    + " t="
                    + now.ToString("0.0", CultureInfo.InvariantCulture)
                )
            );
        }
        Restore(Boards);
        Restore(Portraits);
        Restore(Scalings);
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
                // The board is full-screen, so its centre is always at (or past) the midline and a
                // centre test would never match it once it has been nudged right. Its left edge is
                // what places the content on the mirrored side, so that edge is the test.
                if (bounds.xMin >= screenWidth * 0.5f)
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
        var boardNode = board.transform.TryCast<RectTransform>();
        if (boardNode == null)
        {
            Probe("monster_no_board_rect");
            return;
        }
        var canvas = TooltipPositionPatch.CanvasOf(boardNode.transform);
        if (!TooltipPositionPatch.TryScreenRect(boardNode, canvas, out var boardRect))
        {
            Probe("monster_no_board_measure");
            return;
        }

        // The board root is full-screen (its own edge is off-screen and its anchors stretch it), so
        // moving it never moves the art inside. The content the player sees (portrait + sockets +
        // health) hangs under a single "MainSize" node; move that instead, so the whole monster view
        // comes along.
        var content = ContentRoot(board, boardNode);
        if (content == null)
        {
            Probe("monster_no_content_root");
            return;
        }

        var state = Track(Boards, content);
        // Scale the portrait down and the roster up before measuring, so the move below solves against
        // the scaled content (a grown carpet shifts the left edge and the move re-corrects it).
        ApplyScaling(board, content, canvas);
        // Measure the content's left edge (sockets / carpet), not the full-screen root's, then move
        // the content by exactly the amount that puts that edge clear of the column. Incremental and
        // self-stabilising: once the content clears the column the delta is zero and the write stops,
        // and if the game snaps the content back the next pass re-measures and corrects again.
        var contentMinX = ContentMinX(board, canvas, boardRect.xMin);
        var targetMinX = column.xMax + ColumnClearGapPixels;
        var delta = targetMinX - contentMinX;
        if (Mathf.Abs(delta) > MinUsefulPixels)
        {
            state.Fixups++;
            ShiftBy(content, state, delta);
            state.Applied = true;
        }

        if (DumpNow(boardNode.Pointer))
        {
            DumpBoardHierarchy(board);
            AndroidPatchHost.ReportProbeError(
                "monster_detail",
                new System.InvalidOperationException(
                    "board="
                        + Describe(boardRect)
                        + " column="
                        + Describe(column)
                        + " delta="
                        + delta.ToString("0", CultureInfo.InvariantCulture)
                        + " contentMinX="
                        + contentMinX.ToString("0", CultureInfo.InvariantCulture)
                        + " contentPath="
                        + Path(content)
                        + " fixups="
                        + state.Fixups.ToString(CultureInfo.InvariantCulture)
                        + " canvas="
                        + (canvas != null ? canvas.name : "none")
                        + " path="
                        + Path(boardNode)
                        + SocketsDescribe(board)
                )
            );
        }
    }

    /// <summary>
    /// The leftmost screen edge of the content the player calls the "阵容": the sockets and the
    /// carpet they sit on. The board root itself is full-screen and its edge is off-screen, so the
    /// shift must be solved against this content, not the root.
    /// </summary>
    private static float ContentMinX(MonsterBoardTooltip board, Canvas? canvas, float fallback)
    {
        // The board root is full-screen with an off-screen left edge, so it must not seed the minimum:
        // seeded with the root's edge, every socket and the carpet read larger and the content edge is
        // never returned. Seed with +inf so the first real measurement wins, and only fall back when
        // nothing measured at all.
        var min = float.MaxValue;
        var found = false;
        try
        {
            var sockets = board._sockets;
            if (sockets != null)
            {
                foreach (var socket in sockets)
                {
                    if (socket == null)
                        continue;
                    if (TooltipPositionPatch.TryScreenRect(socket, canvas, out var r))
                    {
                        min = Mathf.Min(min, r.xMin);
                        found = true;
                    }
                }
            }
            var carpet = board._carpetImage;
            if (carpet != null && carpet.rectTransform != null)
            {
                if (TooltipPositionPatch.TryScreenRect(carpet.rectTransform, canvas, out var cr))
                {
                    min = Mathf.Min(min, cr.xMin);
                    found = true;
                }
            }
        }
        catch (System.Exception)
        {
            // An unreadable part falls back to the board edge.
        }
        return found ? min : fallback;
    }

    /// <summary>
    /// The single node under the full-screen board root that carries the visible content (the portrait,
    /// the sockets, the health bar). Moving the board root itself does nothing because it is a
    /// full-screen stretch anchor; moving this node carries the whole monster view.
    /// </summary>
    private static RectTransform? ContentRoot(MonsterBoardTooltip board, RectTransform boardNode)
    {
        try
        {
            var carpet = board._carpetImage;
            if (carpet != null && carpet.rectTransform != null && carpet.rectTransform.parent != null)
            {
                var parent = carpet.rectTransform.parent.TryCast<RectTransform>();
                if (parent != null)
                    return parent;
            }
            foreach (var node in boardNode.GetComponentsInChildren<RectTransform>(true))
            {
                if (node != null && node.name == "MainSize")
                    return node;
            }
        }
        catch (System.Exception)
        {
            // An unreadable board keeps whatever the caller measured.
        }
        return null;
    }

    /// <summary>
    /// Scales the portrait down and the roster up. Both are absolute writes (home scale times a fixed
    /// factor) so they hold steady across frames, unlike the incremental position shift; the game's
    /// own re-layout is detected by <see cref="Track"/> and re-applied on top of it.
    /// </summary>
    private static void ApplyScaling(MonsterBoardTooltip board, RectTransform content, Canvas? canvas)
    {
        // The portrait. It lives under MainSize as a "CardPosition" node; the interop surface does not
        // expose a portrait field, so it is found by name.
        var portrait = FindChild(content, "CardPosition");
        if (portrait != null)
        {
            var state = Track(Scalings, portrait);
            portrait.localScale = state.ScaleHome * PortraitTargetScale;
            state.AppliedScale = portrait.localScale;
            state.Applied = true;
        }
        else
        {
            Probe("monster_no_portrait_node");
        }

        // The roster. Scaling the carpet scales its socket children too, so the whole grid grows.
        var carpet = board._carpetImage;
        if (carpet != null && carpet.rectTransform != null)
        {
            var node = carpet.rectTransform;
            var state = Track(Scalings, node);
            node.localScale = state.ScaleHome * RosterTargetScale;
            state.AppliedScale = node.localScale;
            state.Applied = true;
        }

        if (DumpNow(content.Pointer))
        {
            var text = new StringBuilder("monster_scale");
            if (portrait != null)
                text.Append(" portrait=").Append(ScaleLine(portrait, canvas));
            if (carpet != null && carpet.rectTransform != null)
                text.Append(" carpet=").Append(ScaleLine(carpet.rectTransform, canvas));
            AndroidPatchHost.ReportProbeError(
                "monster_scale",
                new System.InvalidOperationException(text.ToString())
            );
        }
    }

    private static string ScaleLine(RectTransform node, Canvas? canvas)
    {
        var text = new StringBuilder(Path(node));
        text.Append(" s=").Append(node.localScale.x.ToString("0.##", CultureInfo.InvariantCulture));
        if (TooltipPositionPatch.TryScreenRect(node, canvas, out var rect))
            text.Append(' ').Append(Describe(rect));
        return text.ToString();
    }

    private static RectTransform? FindChild(RectTransform root, string name)
    {
        try
        {
            foreach (var node in root.GetComponentsInChildren<RectTransform>(true))
            {
                if (node != null && node.name == name)
                    return node;
            }
        }
        catch (System.Exception)
        {
            // An unreadable tree keeps the portrait unfound this frame.
        }
        return null;
    }

    /// <summary>
    /// Lists the board's own node tree once, so the portrait (the large art the player wants smaller)
    /// and the roster (the sockets/carpet/skill/health the player wants bigger) can be found by name
    /// on the next build instead of guessed from screen geometry.
    /// </summary>
    private static void DumpBoardHierarchy(MonsterBoardTooltip board)
    {
        try
        {
            var canvas = TooltipPositionPatch.CanvasOf(board.transform);
            var text = new StringBuilder("monster_board_nodes root=").Append(board.name);
            var root = board.transform.TryCast<RectTransform>();
            if (root != null)
                text.Append('\n').Append(NodeLine(root, canvas, "root"));
            var count = 0;
            foreach (var node in board.GetComponentsInChildren<RectTransform>(true))
            {
                if (node == null || !node.gameObject.activeInHierarchy)
                    continue;
                if (count++ >= 48)
                    break;
                text.Append('\n').Append(NodeLine(node, canvas, null));
            }
            AndroidPatchHost.ReportProbeError(
                "monster_board_nodes",
                new System.InvalidOperationException(text.ToString())
            );
        }
        catch (System.Exception)
        {
            // A hierarchy dump that fails is not worth reporting over the layout itself.
        }
    }

    private static string NodeLine(RectTransform node, Canvas? canvas, string? tag)
    {
        var text = new StringBuilder();
        if (tag != null)
            text.Append('[').Append(tag).Append("] ");
        text.Append(Path(node));
        if (TooltipPositionPatch.TryScreenRect(node, canvas, out var rect))
            text.Append(' ').Append(Describe(rect));
        else
            text.Append(" (no-rect)");
        text.Append(" s=").Append(node.localScale.x.ToString("0.##", CultureInfo.InvariantCulture));
        text.Append(" pos=")
            .Append(node.localPosition.x.ToString("0", CultureInfo.InvariantCulture))
            .Append(',')
            .Append(node.localPosition.y.ToString("0", CultureInfo.InvariantCulture));
        text.Append(" anchor=")
            .Append(node.anchorMin.x.ToString("0.##", CultureInfo.InvariantCulture))
            .Append(',')
            .Append(node.anchorMax.x.ToString("0.##", CultureInfo.InvariantCulture));
        var image = node.GetComponent<Image>();
        if (image != null)
        {
            text.Append(" img=").Append(image.sprite != null ? image.sprite.name : "no-sprite");
            text.Append(" color=").Append(image.color.ToString());
        }
        var rawImage = node.GetComponent<RawImage>();
        if (rawImage != null)
            text.Append(" rawimg=yes");
        var canvasGroup = node.GetComponent<CanvasGroup>();
        if (canvasGroup != null)
            text.Append(" cg=")
                .Append(canvasGroup.alpha.ToString("0.##", CultureInfo.InvariantCulture));
        return text.ToString();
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

    private static void ShiftBy(RectTransform node, Tracked state, float pixels)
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
        node.localPosition += Vector3.right * (pixels / scale);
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
