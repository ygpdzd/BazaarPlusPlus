#nullable enable
using System.Globalization;
using BazaarPlusPlus.Mobile.Previews;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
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
/// So while the column is docked left: the portrait of the raised encounter is scaled back, the item
/// board is grown until it fills the column, and both are pushed back inside the left border by the
/// overhang that was measured, not by a guessed constant.
/// </remarks>
internal static class MonsterDetailLayout
{
    private const float ScanInterval = 1f / 6f;
    private const float SafeMarginFraction = 0.008f;
    private const float ShiftCapFraction = 0.10f;
    private const float MinUsefulPixels = 1f;
    private const int MaxFixups = 10;

    private sealed class Tracked
    {
        public RectTransform Node = null!;
        public Vector3 ScaleHome;
        public Vector3 PositionHome;
        public bool Known;
        public float Offset;
        public int Fixups;
    }

    private static readonly Dictionary<IntPtr, Tracked> Boards = new();
    private static readonly Dictionary<IntPtr, Tracked> Portraits = new();
    private static readonly HashSet<IntPtr> Dumped = new();
    private static readonly HashSet<string> Stages = new();

    private static Il2CppStructArray<Vector3>? _corners;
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

            var controller = Il2CppTheBazaar.Data.TooltipParentComponent?.CardTooltipController;
            var board = controller?._monsterBoardTooltip;
            if (controller == null || board == null || !board.gameObject.activeInHierarchy)
            {
                RestoreAll();
                return;
            }
            // The native right column already reads correctly: nothing to rebalance there.
            if (!TooltipPositionPatch.AnyDockedLeft())
            {
                RestoreAll();
                return;
            }

            ApplyBoard(controller, board);
            // The portrait only belongs to the raised card: once the lock is released the preview
            // the game animates must go back to its own size, even though the column stays left.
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
                if (state.Known)
                {
                    state.Node.localScale = state.ScaleHome;
                    state.Node.localPosition = state.PositionHome;
                }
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

    private static void ApplyBoard(CardTooltipController controller, MonsterBoardTooltip board)
    {
        var node = board.transform.TryCast<RectTransform>();
        if (node == null)
        {
            Probe("monster_no_board_rect");
            return;
        }
        var viewport = controller._mobileSecondaryTooltipScrollRect?.viewport;
        var viewportWidth = viewport != null ? viewport.rect.width : 0f;
        var state = Track(Boards, node);

        // The board is grown to fill the column it sits in; a board the game already fitted stays as
        // it is, so this can only ever add room for the item cards.
        var grow = MonsterDetailMetrics.BoardGrow(node.rect.width, viewportWidth);
        node.localScale = state.ScaleHome * grow;

        var canvas = CanvasOf(node);
        if (!ScreenRect(node, canvas, out var boardRect) || viewport == null
            || !ScreenRect(viewport, canvas, out var viewportRect))
        {
            Probe("monster_no_board_measure");
            return;
        }
        // Only the graphics this board actually draws decide the overhang: the carpet carries the
        // item sockets, and the health number sits beside it.
        var minX = boardRect.xMin;
        var maxX = boardRect.xMax;
        var carpet = board._carpetImage;
        if (carpet != null && ScreenRect(carpet.rectTransform, canvas, out var carpetRect))
        {
            minX = Mathf.Min(minX, carpetRect.xMin);
            maxX = Mathf.Max(maxX, carpetRect.xMax);
        }
        var health = board._healthText;
        if (health != null && ScreenRect(health.rectTransform, canvas, out var healthRect))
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
        var cap = Mathf.Max(0f, (float)viewportRect.width * MonsterDetailMetrics.MaxShiftFraction);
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
                        + " viewport="
                        + Describe(viewportRect)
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
        if (!Locked(controller))
            return;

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
            return;
        }
        if (previews == null || previews.Length == 0)
        {
            Probe("monster_no_preview");
            return;
        }

        foreach (var preview in previews)
        {
            if (preview == null || preview._portraitImage == null)
                continue;
            var node = preview._rectTransform;
            if (node == null || !node.gameObject.activeInHierarchy)
                continue;
            var state = Track(Portraits, node);
            node.localScale = state.ScaleHome * MonsterDetailMetrics.PortraitScale;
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
                Known = true,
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

    private static Canvas? CanvasOf(RectTransform node)
    {
        try
        {
            var canvas = node.GetComponentInParent<Canvas>();
            return canvas;
        }
        catch (System.Exception)
        {
            return null;
        }
    }

    private static bool ScreenRect(RectTransform rect, Canvas? canvas, out Rect result)
    {
        result = default;
        try
        {
            var corners = _corners ??= new Il2CppStructArray<Vector3>(4L);
            rect.GetWorldCorners(corners);
            var camera =
                canvas == null || canvas.renderMode == RenderMode.ScreenSpaceOverlay
                    ? null
                    : canvas.worldCamera;
            var bottomLeft = RectTransformUtility.WorldToScreenPoint(camera, corners[0]);
            var topRight = RectTransformUtility.WorldToScreenPoint(camera, corners[2]);
            result = Rect.MinMaxRect(
                bottomLeft.x,
                bottomLeft.y,
                topRight.x,
                topRight.y
            );
            return result.width > 0.5f && result.height > 0.5f;
        }
        catch (System.Exception)
        {
            return false;
        }
    }

    private static string Describe(Rect rect) =>
        "(" + rect.xMin.ToString("0", CultureInfo.InvariantCulture) + "," + rect.yMin.ToString("0", CultureInfo.InvariantCulture) + " "
        + rect.width.ToString("0", CultureInfo.InvariantCulture) + "x" + rect.height.ToString("0", CultureInfo.InvariantCulture) + ")";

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
