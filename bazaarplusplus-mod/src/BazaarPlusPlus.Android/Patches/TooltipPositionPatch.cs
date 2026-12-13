#nullable enable
using BazaarPlusPlus.Android.GameInterop;
using BazaarPlusPlus.Mobile.Previews;
using HarmonyLib;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using Il2CppTheBazaar.UI.Tooltips;
using UnityEngine;
using UnityEngine.UI;

// The game has more than one CardTooltipController: the primary card panel and the
// secondary detail column. Both use the same positioning entry points.

namespace BazaarPlusPlus.Android.Patches;

/// <summary>
/// Re-docks the game-native card/event detail column. Android always pins this single-column panel
/// to the right edge, so with four or more encounter choices it covers the choices the player still
/// has to tap. When the tapped card sits on the right half of the screen (or the panel as the game
/// placed it already covers that card) the panel is mirrored to the left edge with the same margin.
/// Nothing else about the panel changes: content, clamping and dismissal stay with the game.
/// </summary>
/// <remarks>
/// The panel the player sees is <em>not</em> the controller's own rect. On mobile the column is a
/// container the controller wraps around the tooltip (<c>MobileSecondaryTooltipContainer</c>), and
/// the controller rect is only the tooltip content inside its scroll view. Moving the content is
/// what made the earlier builds look broken: the background stayed on the right while the text slid
/// out of the masked viewport. <see cref="Column"/> therefore walks up from the content to the
/// column that actually carries the background frame.
/// </remarks>
[HarmonyPatch(typeof(CardTooltipController), nameof(CardTooltipController.PositionTooltip))]
internal static class TooltipPositionPatch
{
    // One buffer for every read: main thread only, and GetWorldCorners overwrites all four.
    private static Il2CppStructArray<Vector3>? _corners;

    // The panel draws a little past its own frame -- the item cooldown ring and the frame edge hang
    // left of the column rect -- so a flush mirror loses them. The column is pushed back in by that
    // overhang, never by more than a small share of the screen, because one unrelated graphic that
    // hangs far outside the column must not drag the whole panel into the middle. The floor keeps a
    // sliver of margin even while the content is still being laid out and measuring nothing.
    private const float MaxInsetFraction = 0.12f;
    private const float MinLeftMarginFraction = 0.02f;
    private const float InsetPadding = 2f;
    private const int MaxOverflowDepth = 8;
    private const int MaxInsetFixups = 12;

    // How long the column keeps the game's own edge after a long press ends. The release does not
    // hide the panel in the same frame -- the game fades it out where it stands -- and the finger is
    // still reported at its last position, so a plain auto pass would rediscover a side and slide a
    // vanishing panel across the screen. It is a real-time bound, not a latch: it expires on its own
    // and every longer-lived state is read from the game.
    private const float ReleaseHoldSeconds = 0.35f;

    // How far outside the column's own rect a press still counts as being on the panel, in screen
    // pixels. The frame, the shadow and the padding around the scrolled content all draw beyond it.
    private const float ColumnSlackPixels = 14f;

    private static long _dockMoves;
    private static long _checkedFrames;
    private static int _errorReports;
    private static int _decisionReports;

    // The preset is cached: ISetting<T>.Value takes the store lock on every read, so reading it per
    // frame (and again per native placement) would put the config lock on the frame path. The cache
    // is refreshed when the row changes and on every slow poll.
    private static TooltipPositionPreset _preset = TooltipPositionPreset.Auto;
    private static bool _presetKnown;

    // Which frames are worth a full check. See TooltipDockPace.
    private static TooltipDockPace _pace;

    // Set by Tick, consumed by LateTick so the second pass only happens on a frame that ran at all.
    private static bool _ranThisFrame;

    // Stages that returned early are reported once each: a silent return is what makes a position
    // change look like it "did nothing", and one tap is enough to name the branch that stopped it.
    private static readonly System.Collections.Generic.HashSet<string> _probed = new();

    // Where each column rests when the game is done with it. Restoring this is what makes a switch
    // back to "right" work; keeping it also means repeated passes write the same absolute position
    // instead of accumulating offsets.
    private static readonly System.Collections.Generic.Dictionary<IntPtr, Dock> _docks = new();

    // The game may position the same rect from inside the dock's own call path; the guard keeps a
    // nested call from re-entering while a move is in flight.
    [System.ThreadStatic]
    private static bool _docking;

    /// <summary>How many times the column was actually mirrored. Exposed through the probe summary.</summary>
    public static long DockMoves => System.Threading.Interlocked.Read(ref _dockMoves);

    // Bounded so a hover test that runs every frame cannot flood the log; the first few answers are
    // enough to tell "the game asked and we corrected it" from "the game never asked".
    private static int _hoverLogged;

    /// <summary>
    /// How many frames ran a full check. Against the frame count this is the real cost of the
    /// safety net: it should stay near four per second once a panel has settled.
    /// </summary>
    public static long CheckedFrames => System.Threading.Interlocked.Read(ref _checkedFrames);

    /// <summary>Opens the per-frame follow-up window. The native detours call this on every placement.</summary>
    public static void ArmSettle() => _pace.Arm();

    /// <summary>
    /// True while any column is held on the left. The native HUD reads this: an open detail column
    /// otherwise counts as "inspecting a card", which hides BPP's touch icons and combat clock.
    /// </summary>
    internal static bool AnyDockedLeft()
    {
        try
        {
            foreach (var dock in _docks.Values)
            {
                if (dock.Left && dock.Node != null && dock.Node.gameObject.activeInHierarchy)
                    return true;
            }
        }
        catch (System.Exception)
        {
            // A column destroyed between frames is not docked any more.
        }
        return false;
    }

    /// <summary>
    /// Whether the pointer is on a mirrored column, or null when this column is not mirrored and the
    /// game's own answer therefore still holds.
    /// </summary>
    /// <remarks>
    /// The column is moved after the game placed it, so the game's hover test -- the one that decides
    /// whether a press starts a drag on the panel or dismisses it -- answers for the edge the game
    /// chose, not for where the panel is. On a mirrored column that answer is wrong, and the wrong
    /// "no" is the one the player feels: pressing the panel to scroll it closes the panel instead.
    /// Answering from the live rect is the only measurement that agrees with what is on screen.
    /// </remarks>
    internal static bool? PointerOverDockedColumn(IntPtr controllerPointer)
    {
        try
        {
            if (controllerPointer == IntPtr.Zero)
                return null;
            if (
                !_docks.TryGetValue(controllerPointer, out var dock)
                || !dock.Left
                || !dock.LiveKnown
            )
                return null;
            if (!TryPress(out var pointer))
                return null;
            var inside = HitsColumn(dock.LiveRect, pointer);
            if (inside && System.Threading.Interlocked.Increment(ref _hoverLogged) <= 8)
                AndroidPatchHost.ReportProbeError(
                    "tooltip_dock_hover",
                    new System.InvalidOperationException(
                        $"pointer={pointer.x:F0},{pointer.y:F0} "
                            + $"column={dock.LiveRect.x:F0},{dock.LiveRect.y:F0}"
                            + $",{dock.LiveRect.width:F0}x{dock.LiveRect.height:F0}"
                    )
                );
            return inside;
        }
        catch (System.Exception)
        {
            // A column torn down mid-frame has no rect to answer with; keep the game's answer.
            return null;
        }
    }

    private sealed class Dock
    {
        public RectTransform? Node;

        /// <summary>Where the column rests when the game is done with it, in its parent's space.</summary>
        public Vector3 Home;
        public bool HomeKnown;

        /// <summary>Local offset that mirrors the column to the left, solved from measured response.</summary>
        public Vector3 Offset;
        public float SolvedFor;
        public bool Solved;
        public int Retries;

        // The measured response, kept so a later correction (the content finishing its layout, the
        // ring appearing a frame late) can be turned into local units without probing again.
        public float ProbeAX;
        public float ProbeAY;
        public float ProbeBX;
        public float ProbeBY;
        public float Step;
        public bool Probed;

        /// <summary>How many screen pixels the column was pushed back inside the left border.</summary>
        public float Inset;
        public int Fixups;

        public bool Left;
        public bool Dumped;
        public bool SolveLogged;

        /// <summary>Where this column actually was on screen on the last pass, in screen pixels.</summary>
        public Rect LiveRect;
        public bool LiveKnown;

        /// <summary>Unscaled time until which this column keeps the game's own edge after a hold.</summary>
        public float KeepRightUntil;

        /// <summary>The last decision this column reported, so a repeating stage is logged once.</summary>
        public string Decision = "";
    }

    // The postfix declares only __instance so it stays valid for every PositionTooltip overload.
    [HarmonyPostfix]
    private static void Postfix(CardTooltipController __instance) =>
        Apply(__instance, ParentOf(__instance), true);

    /// <summary>
    /// Reapplies the dock to a tooltip that is already on screen. Used by BPP paths that
    /// reposition the tooltip through KeepTooltipWithinBounds instead of PositionTooltip.
    /// </summary>
    public static void ApplyOffset(CardTooltipController? controller) =>
        Apply(controller, ParentOf(controller), false);

    /// <summary>Re-docks both tooltip columns after the setting changed while a panel is open.</summary>
    public static void Refresh()
    {
        try
        {
            // The row changed, so the cache is stale by definition; refresh it before re-reading.
            ReadPreset();
            var host = Il2CppTheBazaar.Data.TooltipParentComponent;
            if (host == null)
                return;
            Reapply(host.CardTooltipController);
            Reapply(host.SecondaryCardTooltipController);
        }
        catch (System.Exception exception)
        {
            AndroidPatchHost.ReportProbeError("tooltip_position_refresh", exception);
        }
    }

    private static void Reapply(CardTooltipController? controller)
    {
        if (controller == null)
            return;
        // The native dock is recomputed from the current card, so reset it before re-docking.
        // Without this a switch from "left" back to "right" would keep the old left position.
        try
        {
            controller.KeepTooltipWithinBounds();
        }
        catch (System.Exception)
        {
            // A hidden or mid-refresh panel has nothing to clamp; the dock below still applies.
        }
        Apply(controller, ParentOf(controller), false);
    }

    /// <summary>
    /// Update-side frame hook. The native detours already re-dock the column after the game places
    /// it, so this only follows a placement for a few frames and then drops to a slow poll; most
    /// frames leave here after one cached-enum compare, with no config lock and no native call.
    /// </summary>
    public static void Tick()
    {
        try
        {
            _ranThisFrame = false;
            if (!_pace.Advance(TooltipDockDetours.Intercepting, out var poll))
                return;

            // The slow poll also refreshes the cached preset, so an edit to BazaarPlusPlus.cfg
            // made outside the settings row still lands within a quarter of a second.
            if (poll || !_presetKnown)
            {
                if (!ReadPreset())
                    return;
            }
            if (_preset == TooltipPositionPreset.Right)
            {
                // Nothing to hold, but a panel that is already mirrored has to go back.
                RestoreAll();
                _pace.Disarm();
                return;
            }
            if (!RunPass())
            {
                _pace.Disarm();
                return;
            }
            // LateUpdate gets the last word on this frame, after the game has placed the column.
            _ranThisFrame = true;
        }
        catch (System.Exception exception)
        {
            ReportOnce("tooltip_position_tick", exception);
        }
    }

    /// <summary>
    /// LateUpdate-side hook: the same pass again, after the game's own Update has run. Writing here
    /// makes this the last writer of the frame, which is what a position override needs; doing it
    /// only from Update is the classic way a write silently loses to the game's own placement.
    /// </summary>
    public static void LateTick()
    {
        try
        {
            if (_ranThisFrame)
            {
                _ranThisFrame = false;
                RunPass();
            }
            // Runs on its own slower clock, so it does not depend on the dock pass being due: the
            // monster view is rebalanced after both the game's own layout and the column move above.
            MonsterDetailLayout.Tick();
            // The lock panel (level / enchantment pickers) is placed by the game after the column, so
            // it needs the same last word to stay out from under it.
            CardLockVariantDock.Tick();
        }
        catch (System.Exception exception)
        {
            ReportOnce("tooltip_position_late", exception);
        }
    }

    /// <summary>Docks both columns once. False when the tooltip host is not up yet.</summary>
    private static bool RunPass()
    {
        var host = Il2CppTheBazaar.Data.TooltipParentComponent;
        if (host == null)
        {
            Probe("no_host");
            return false;
        }
        System.Threading.Interlocked.Increment(ref _checkedFrames);
        var anchor = TooltipDockDetours.Anchor;
        ApplyVisible(host.CardTooltipController, anchor);
        ApplyVisible(host.SecondaryCardTooltipController, anchor);
        return true;
    }

    /// <summary>Reads the setting once and caches it. False when the feature host is not up yet.</summary>
    private static bool ReadPreset()
    {
        var features = AndroidPatchHost.Features;
        if (features == null)
            return false;
        _preset = features.TooltipPosition.Value;
        _presetKnown = true;
        return true;
    }

    private static void ApplyVisible(CardTooltipController? controller, Transform? anchor)
    {
        if (controller == null)
        {
            Probe("no_controller");
            return;
        }
        if (!controller.gameObject.activeInHierarchy)
        {
            Probe("controller_inactive");
            return;
        }
        Apply(controller, anchor, false);
    }

    /// <param name="controller">The tooltip column to dock. Null is a no-op.</param>
    /// <param name="anchor">The tapped card, or null when the caller has no card for this frame.</param>
    /// <param name="nativePlacement">
    /// True only when the game has just positioned this column. That is the one moment the column is
    /// known to be at rest on its native edge, so it is the moment a new home position is captured.
    /// </param>
    internal static void Apply(
        CardTooltipController? controller,
        Transform? anchor,
        bool nativePlacement = true
    )
    {
        if (_docking)
            return;
        _docking = true;
        try
        {
            ApplyCore(controller, anchor, nativePlacement);
        }
        catch (System.Exception exception)
        {
            ReportOnce("tooltip_position", exception);
        }
        finally
        {
            _docking = false;
        }
    }

    // A per-frame caller repeats the same failure every frame; only the first few are worth logging.
    private static void ReportOnce(string probe, System.Exception exception)
    {
        if (System.Threading.Interlocked.Increment(ref _errorReports) <= 8)
            AndroidPatchHost.ReportProbeError(probe, exception);
    }

    /// <summary>
    /// Records the stage that returned early, once per stage. These are silent returns rather than
    /// exceptions, so without this a dead patch and a working one look identical in the log.
    /// </summary>
    private static void Probe(string stage)
    {
        bool first;
        lock (_probed)
            first = _probed.Add(stage);
        if (!first)
            return;
        AndroidPatchHost.ReportProbeError(
            "tooltip_dock_stage",
            new System.InvalidOperationException(stage)
        );
    }

    /// <summary>
    /// Records the inputs of a placement that was left on the right edge. The stage names alone say
    /// which branch stopped the move; these numbers say whether the branch was right to stop it, which
    /// is the difference between a stale anchor and a panel the player can see. Capped, because this
    /// runs on every pass a panel stays open.
    /// </summary>
    private static void Decision(
        Dock dock,
        string stage,
        Rect column,
        bool anchorKnown,
        Rect anchor,
        bool inspecting,
        bool pressKnown,
        Vector2 press,
        bool cardKnown = false,
        bool locked = false
    )
    {
        // Reported on change, not once per stage: one card that opens on the right and then docks
        // left is two decisions, and only the sequence tells them apart. A stage that repeats every
        // frame says nothing new. The key is per column, so the primary and the secondary column each
        // keep their own last decision instead of overwriting each other.
        if (dock.Decision == stage)
            return;
        dock.Decision = stage;
        if (System.Threading.Interlocked.Increment(ref _decisionReports) > 48)
            return;
        AndroidPatchHost.ReportProbeError(
            "tooltip_dock_decision",
            new System.InvalidOperationException(
                $"stage={stage} preset={_preset} screen={Screen.width}x{Screen.height} "
                    + $"column={column.x:F0},{column.y:F0},{column.width:F0}x{column.height:F0} "
                    + $"anchorKnown={(anchorKnown ? 1 : 0)} "
                    + $"anchor={anchor.x:F0},{anchor.y:F0},{anchor.width:F0}x{anchor.height:F0} "
                    + $"anchorCenter={anchor.center.x:F0} card={(cardKnown ? 1 : 0)} "
                    + $"inspecting={(inspecting ? 1 : 0)} "
                    + $"locked={(locked ? 1 : 0)} "
                    + $"pressKnown={(pressKnown ? 1 : 0)} press={press.x:F0},{press.y:F0}"
            )
        );
    }

    /// <summary>
    /// Where the player's finger is, in screen pixels -- the stand-in anchor for every placement
    /// the game does not hand a card to.
    /// </summary>
    /// <remarks>
    /// <c>PositionTooltip</c> passes the tapped card, but the card-to-card transition and
    /// <c>LatePositionAdjust</c> reuse the column without one, and the remembered card expires three
    /// seconds after the last placement. With no anchor at all, the auto preset could only ever keep
    /// the panel on the right, which is what "auto never switches" looks like to the player. The
    /// finger is already on the card they pressed and stays there while they read, so it answers the
    /// same question -- does the panel cover what the player is pointing at -- without the game's help.
    /// </remarks>
    private static bool TryPress(out Vector2 position)
    {
        position = default;
        try
        {
            var pointer = UnityEngine.InputSystem.Pointer.current;
            if (pointer == null)
                return false;
            var read = pointer.position.ReadValue();
            // A point outside the screen is a stale or uninitialised device, not a press.
            if (
                float.IsNaN(read.x)
                || float.IsNaN(read.y)
                || read.x <= 0f
                || read.x >= Screen.width
            )
                return false;
            position = read;
            return true;
        }
        catch (System.Exception)
        {
            // No input device yet (the first frames of a scene load): treat it as no anchor.
            return false;
        }
    }

    /// <summary>
    /// True while a finger is physically down anywhere on the screen.
    /// </summary>
    /// <remarks>
    /// The pointer position alone cannot tell a finger resting on the panel from one that has been
    /// lifted there: the Input System keeps reporting the last position after a touch ends. That is
    /// the whole "the panel jumps back to the right after I let go" failure -- the lifted finger is
    /// still a valid position, so it was still used as the anchor, and a finger on the mirrored
    /// left edge always answers "the anchor is on the left, keep the column right".
    /// </remarks>
    private static bool PressHeld()
    {
        try
        {
            var pointer = UnityEngine.InputSystem.Pointer.current;
            if (pointer != null)
                return pointer.press?.isPressed ?? false;
            // No generic pointer on this build: fall back to the primary touch itself.
            var touch = UnityEngine.InputSystem.Touchscreen.current;
            return touch != null && touch.primaryTouch.press.isPressed;
        }
        catch (System.Exception)
        {
            // No input device yet, or one that has no primary button: nothing is being pressed.
            return false;
        }
    }

    /// <summary>
    /// True when a screen point counts as being on this column. The live rect is a little too tight
    /// to be the whole truth: the panel's frame, its shadow and the vertical padding around the
    /// content all draw past it, and a finger that lands there is still pressing the panel -- the
    /// difference decides between "starts a scroll drag" and "dismisses the tooltip".
    /// </summary>
    private static bool HitsColumn(in Rect rect, Vector2 point) =>
        point.x >= rect.xMin - ColumnSlackPixels
        && point.x <= rect.xMax + ColumnSlackPixels
        && point.y >= rect.yMin - ColumnSlackPixels
        && point.y <= rect.yMax + ColumnSlackPixels;

    /// <summary>
    /// True while a press is down on a column that the dock has mirrored.
    /// </summary>
    /// <remarks>
    /// The game hides the tooltip on a primary action it considers outside the panel, and it decides
    /// that from the edge it placed the column on. A mirrored column is no longer there, so opening a
    /// scroll or tapping a tag inside it reads as a tap outside and the panel is torn down under the
    /// finger. This is the same question the hover hook answers, exposed for the hide path, which
    /// does not ask <c>IsPointerOverTooltip</c> at all.
    /// </remarks>
    internal static bool PressOnMirroredColumn()
    {
        try
        {
            if (!PressHeld() || !TryPress(out var press))
                return false;
            foreach (var dock in _docks.Values)
            {
                if (dock.Left && dock.LiveKnown && HitsColumn(dock.LiveRect, press))
                    return true;
            }
        }
        catch (System.Exception)
        {
            // A column torn down mid-frame answers for nothing; the game's own hide goes ahead.
        }
        return false;
    }

    private static bool IsLocked(CardTooltipController controller)
    {
        try
        {
            return controller.isLocked;
        }
        catch (System.Exception)
        {
            // A controller torn down mid-frame has no lock state to read.
            return false;
        }
    }

    /// <summary>
    /// The screen rectangle of the card the panel describes, read from the card's own view.
    /// </summary>
    /// <remarks>
    /// This is the only anchor that keeps up with the game. A long press lifts the card out of the
    /// hand and parks it in the left inspect slot, while the transform handed to
    /// <c>PositionTooltip</c> and the finger still resting on the hand both keep pointing at the
    /// hand. Reading the live card is what lets the rule answer "which side is the card on now"
    /// instead of "which side was it on", and the stale answer is how a mirrored column ended up on
    /// top of the card the player had just picked up.
    /// </remarks>
    /// <remarks>
    /// A view that is switched off is not something the player can be reading, and a hidden view
    /// keeps the rect it was last laid out at. Reporting "no card" lets the game's own anchor and
    /// then the finger answer instead of a stale rectangle.
    /// </remarks>
    private static bool TryCardRect(
        CardTooltipController controller,
        Canvas? canvas,
        out Rect bounds
    )
    {
        bounds = default;
        try
        {
            var card = controller.CurrentCard;
            if (card == null)
                return false;
            var cardController = Il2CppTheBazaar.Data.CardAndSkillLookup?.GetCardController(card);
            if (cardController == null || (UnityEngine.Object)cardController == null)
                return false;
            var rect = cardController.transform.TryCast<RectTransform>();
            if (rect == null || !rect.gameObject.activeInHierarchy)
                return false;
            return TryScreenRect(rect, canvas, out bounds) && !IsParked(bounds);
        }
        catch (System.Exception)
        {
            // The card was torn down between this frame's placement and this read.
            return false;
        }
    }

    private static void ApplyCore(
        CardTooltipController? controller,
        Transform? anchor,
        bool nativePlacement
    )
    {
        if (controller == null)
            return;
        // Native placements can arrive before the first tick; read once, then reuse.
        if (!_presetKnown && !ReadPreset())
            return;

        var dock = DockOf(controller);
        var canvas = CanvasOf(controller);
        var node = Column(controller, canvas, dock);
        if (node == null)
        {
            Probe("no_panel");
            return;
        }
        if (!dock.Dumped)
        {
            dock.Dumped = true;
            AndroidPatchHost.ReportProbeError(
                "tooltip_dock_layer",
                new System.InvalidOperationException(Describe(controller, node, canvas))
            );
        }
        if (!TryScreenRect(node, canvas, out var rect))
        {
            Probe("no_panel_rect");
            return;
        }
        // The live rect is the only honest description of where this column is once it is mirrored,
        // and the game's own "is the pointer on the tooltip" answer is not: the panel is no longer
        // where the game put it. Kept on every pass so the interaction hooks can answer from it.
        dock.LiveRect = rect;
        dock.LiveKnown = true;

        if (_preset == TooltipPositionPreset.Right)
        {
            // Worth naming once: "the panel stayed on the right" is the setting itself here, not a
            // decision the dock made, and the log has to tell those two apart.
            Probe("preset_right");
            Decision(dock, "preset_right", rect, false, default, false, false, default);
            Restore(dock, node);
            return;
        }
        // The anchor is the parent the game handed to PositionTooltip: normally the tapped card, but
        // not every screen wires it that way, and the remembered one expires three seconds after the
        // last placement. So "no anchor" is a missing input, never a verdict -- treating it as
        // "keep right" used to send a docked panel back to the right edge while it was being read.
        // The card's own view is the only anchor that keeps up with the game. A long press lifts the
        // card out of the hand, while the transform the game handed to PositionTooltip and the
        // finger still resting on the hand both keep pointing at the hand. Reading the live card is
        // what lets the rule answer "which side is it on now" -- the stale answers are how a mirror
        // used to land on top of the card that had just been picked up.
        var cardKnown = TryCardRect(controller, canvas, out var cardRect);
        Rect anchorRect = default;
        var anchorKnown =
            cardKnown || (anchor != null && TryScreenRect(anchor, canvas, out anchorRect));
        if (cardKnown)
            anchorRect = cardRect;
        var anchorCenterX = anchorKnown ? anchorRect.center.x : double.NaN;
        var inspecting = AndroidNativeHud.IsInspectingCard;
        // Whether the tooltip is held open by a long press. Unlike every other input this one is a
        // rule, not a measurement: a hold moves what the player is reading to the left, so the column
        // has no side to choose and stays on the game's own right edge.
        var locked = IsLocked(controller);
        // A hold, and the fade right after it, both keep the game's edge. The window is extended
        // while the hold lasts and expires by itself once it is released.
        if (locked)
            dock.KeepRightUntil = UnityEngine.Time.unscaledTime + ReleaseHoldSeconds;
        var holding = locked || UnityEngine.Time.unscaledTime < dock.KeepRightUntil;

        // The finger is the stand-in anchor whenever neither the card nor the game handed one over.
        // It sits on the card the player pressed, so it answers the same question -- which half is
        // the player pointing at -- without the game's help.
        //
        // Only a finger that is still down can answer it. The Input System keeps reporting the last
        // position after the touch ends, so a lifted finger kept answering "left half" for every
        // pass of the rest of the session -- and on a mirrored column that is exactly the answer
        // that sends the panel back to the right edge. That is what "it will not stay where I put
        // it, and it will not scroll" looked like: the anchor outlived the gesture.
        var pressKnown = TryPress(out var press);
        var pressing = pressKnown && PressHeld();
        if (!anchorKnown && pressing)
            anchorCenterX = press.x;

        // The game parks the tooltip off-screen both while loading (the lock-mode panel is preloaded
        // around the ~90% point) and as a hide mechanism in play, and the native placement that parks
        // it also lands here. Mirroring a parked panel drags the hidden one into view -- the "card
        // info bar appears at ~90% load" bug. Scene state alone cannot catch it: the preload can land
        // after the scene already counts as settled, so decide on the position itself.
        if (IsParked(rect))
        {
            Probe("parked");
            Decision(
                dock,
                "parked",
                rect,
                anchorKnown,
                anchorRect,
                inspecting,
                pressKnown,
                press,
                cardKnown,
                locked
            );
            dock.Left = false;
            return;
        }

        // A long press is a different screen, not a different side of the same screen: the game lifts
        // the card out of the hand into the left inspect slot, and the encounter and shop screens do
        // the same to the monsters and options being compared. The left half is then occupied by
        // what the player is reading, so the column belongs on the game's own right edge for as long
        // as the hold lasts -- nothing to measure, nothing to mirror.
        //
        // Read live every pass, never cached. An earlier build stored this as a flag that only the
        // next native placement could clear, so one unreadable frame early in a press pinned the
        // column right for the rest of the hold and, because the pin sat ahead of the rule, kept auto
        // from running again at all. The hold ends the moment isLocked goes false, and the very next
        // pass is an ordinary one.
        //
        // This outranks every preset, "always left" included. A preset says where the column lives;
        // it is not a promise to cover the card the player is holding up, and the hold is the one
        // case where those two disagree. So a left column comes back for the length of the press and
        // returns to the left as soon as it is released.
        if (holding)
        {
            var holdStage = locked ? "long_press_keeps_right" : "hold_fade_keeps_right";
            Probe(holdStage);
            Decision(
                dock,
                holdStage,
                rect,
                anchorKnown,
                anchorRect,
                inspecting,
                pressKnown,
                press,
                cardKnown,
                locked
            );
            // Restore also undoes a mirror left over from the tap that started the hold: the game's
            // edge is where this column lives now, and the close animation afterwards has nothing
            // to slide back to.
            Restore(dock, node);
            return;
        }

        // A press that lands on the column is the player *using* the panel -- starting a scroll drag,
        // or tapping a tag or a keyword inside it -- and not a new anchor to decide from. Deciding
        // from that finger is what made a docked column fly back to the right the moment it was
        // touched: the finger is on the left half, every tooltip that is not a hand card has no card
        // anchor, so the finger is the anchor, and the rule reads "the card is not on the left half"
        // and writes the native edge back mid-drag. On screen the panel leaves from under the finger,
        // which reads as "it vanishes as soon as I touch it", and the gesture is left with nothing to
        // scroll because the game no longer has a panel under the pointer at all.
        // The same holds while a docked column is being dragged anywhere: a gesture that started on
        // the panel is still about the panel when the finger moves a little past its edge, and
        // re-deciding mid-drag puts the column back under the finger's start.
        // Only a column that is already mirrored needs protecting. On the game's own edge the guard
        // would be wrong: the panel opens *under* the finger when the tapped card sits below it, and a
        // guard there would keep auto from ever mirroring that card.
        //
        // A finger that is still down is enough on its own, without asking whether it is inside the
        // rect: a drag that started inside the panel ends up outside it by the time the player has
        // scrolled a line, and re-deciding then is what stops the scroll dead half way.
        //
        // The column is pinned rather than merely left alone, because a native placement can land in
        // the middle of the gesture and put the node back on the game's edge; the frame after that
        // would have no mirror left to protect. Writing home + offset is idempotent, so the frames
        // that did not move cost a single assignment.
        if (dock.Left && (pressing || (pressKnown && HitsColumn(rect, press))))
        {
            Probe("pointer_on_column");
            Decision(
                dock,
                "pointer_on_column",
                rect,
                anchorKnown,
                anchorRect,
                inspecting,
                pressKnown,
                press,
                cardKnown,
                locked
            );
            if (nativePlacement)
            {
                // The game has just placed the column, possibly for a different card or because its
                // content grew. Mirror that placement the same way an ordinary pass would: the side
                // is what the press is holding, and the position still has to follow the panel.
                DockLeft(dock, node, canvas, true);
                return;
            }
            if (dock.Solved)
                node.localPosition = dock.Home + dock.Offset;
            return;
        }

        if (!anchorKnown && !pressKnown && _preset == TooltipPositionPreset.Auto)
        {
            // Nothing to measure from: neither the card nor the finger. Keep the side the panel is
            // visibly showing instead of writing the native right edge back under the player's eyes;
            // a rect that is no longer on the left was put there by something else, and restoring is
            // then a no-op anyway.
            if (dock.Left && rect.center.x < Screen.width * 0.5f)
                return;
            Probe("no_anchor");
            Decision(
                dock,
                "no_anchor",
                rect,
                false,
                anchorRect,
                inspecting,
                false,
                press,
                false,
                locked
            );
            Restore(dock, node);
            return;
        }

        if (!TouchTooltipPosition.DocksLeft(_preset, anchorCenterX, Screen.width))
        {
            // The press really is on the left half and the panel does not cover it: the game's own
            // side is the answer. Reported anyway, because "it stayed right when it should have moved"
            // and "it was never supposed to move" print the same thing on screen and only the numbers
            // tell them apart.
            Probe("preset_keeps_right");
            Decision(
                dock,
                "keeps_right",
                rect,
                anchorKnown,
                anchorRect,
                inspecting,
                pressKnown,
                press,
                cardKnown,
                locked
            );
            Restore(dock, node);
            return;
        }

        // Not every tooltip is a card: encounter options, skills and relics show their own data, so
        // CurrentCard stays null and the loading gate below would keep a panel the player is reading
        // on the right edge even though the tapped option sits on the right half. A known anchor --
        // the card, or the finger that pressed it -- is enough evidence that this is a real, on-screen
        // panel: the parked case was handled above.
        if (!inspecting && !anchorKnown && !pressKnown)
        {
            Probe("not_inspecting");
            Decision(
                dock,
                "not_inspecting",
                rect,
                false,
                anchorRect,
                false,
                false,
                press,
                false,
                locked
            );
            // Closing: the game re-places the column back on its native (right) edge and fades it
            // out. Once this column was mirrored, writing that right edge back is exactly the
            // "flashes to the right, then disappears" the player sees. Keep the solved left
            // position while the node is still alive, so the panel fades out where the player put
            // it; the close animation then has nothing to slide back.
            if (dock.Left && dock.HomeKnown && node.gameObject.activeInHierarchy)
            {
                node.localPosition = dock.Home + dock.Offset;
                // Hold the per-frame pass open through the close animation. AnyDockedLeft drops the
                // column by itself once the node is destroyed.
                ArmSettle();
                return;
            }
            dock.Left = false;
            return;
        }
        DockLeft(dock, node, canvas, nativePlacement);
        if (dock.Left)
            Decision(
                dock,
                "docked_left",
                rect,
                anchorKnown,
                anchorRect,
                inspecting,
                pressKnown,
                press,
                cardKnown,
                locked
            );
    }

    /// <summary>
    /// Mirrors the column across the screen centre, keeping the native margin.
    /// </summary>
    /// <remarks>
    /// The offset is measured, not computed from the screen geometry. Mapping two screen points onto
    /// the column's own plane only gives a horizontal screen shift while that plane is parallel to
    /// the screen; on a tilted or billboarded tooltip the resulting world vector slides the column
    /// diagonally, which is why an earlier build put the background frame below-right. So the column
    /// is probed twice, its real screen response is measured, the 2x2 system is solved for "target
    /// pixels left, zero pixels vertically", and the result is cached until the target or the native
    /// rest position changes. Everything is written in the column's parent space as an absolute
    /// value (home + offset), so the Update and LateUpdate passes of one frame cannot accumulate.
    /// </remarks>
    private static void DockLeft(
        Dock dock,
        RectTransform node,
        Canvas? canvas,
        bool nativePlacement
    )
    {
        if (!dock.HomeKnown || nativePlacement)
        {
            var home = node.localPosition;
            // Re-solving costs two probes, so the cached offset survives native placements that land
            // in the same place -- which is all of them once the game has settled.
            if (!dock.HomeKnown || (home - dock.Home).sqrMagnitude > 1e-4f)
            {
                dock.Solved = false;
                // A new native rest position means a different card, so its overhang is measured
                // from scratch instead of inheriting the previous card's inset.
                dock.Fixups = 0;
            }
            dock.Home = home;
            dock.HomeKnown = true;
        }
        // A layout group would put the column back on the next rebuild, and it would also make the
        // probe read someone else's position; excluding it first keeps both honest.
        IgnoreLayout(node);

        // Always measure from the native rest position: a rect read from an already moved column
        // would feed the offset back into itself until the panel walked off screen.
        if (!Measure(node, canvas, dock.Home, out var homeRect))
        {
            Probe("no_home_rect");
            return;
        }
        // Already on the left half: the game placed it there itself, nothing to mirror.
        if (homeRect.center.x <= Screen.width * 0.5f)
        {
            dock.Left = true;
            dock.LiveRect = homeRect;
            return;
        }
        var targetDx = (float)
            TouchTooltipPosition.MirrorDelta(Screen.width, homeRect.xMin, homeRect.xMax);
        if (Mathf.Abs(targetDx) < 1f)
        {
            Probe("no_mirror");
            return;
        }

        var retargeted = dock.Solved && Mathf.Abs(dock.SolvedFor - targetDx) > 0.5f;
        if (!dock.Solved || retargeted)
        {
            if (!Solve(node, canvas, dock, homeRect, targetDx))
            {
                RestoreToHome(node, dock);
                Probe("no_solve");
                return;
            }
            dock.Solved = true;
            dock.SolvedFor = targetDx;
            if (retargeted)
                dock.Retries = 0;
        }

        node.localPosition = dock.Home + dock.Offset;
        dock.Left = true;
        System.Threading.Interlocked.Increment(ref _dockMoves);
        RefineInset(dock, node, canvas, targetDx);
        Verify(dock, node, canvas, homeRect, targetDx);
        // The rect this pass started from was the native one: the column had not been mirrored yet.
        // Leaving that stale value behind means the very first press on a freshly mirrored panel is
        // measured against the edge the game chose, which is the edge the panel is no longer on.
        if (TryScreenRect(node, canvas, out var mirrored))
            dock.LiveRect = mirrored;
    }

    /// <summary>
    /// Corrects the left inset against what the column actually looks like now.
    /// </summary>
    /// <remarks>
    /// The solve runs on the frame the panel is placed, which can be before the card's content has
    /// been laid out: the cooldown ring is instantiated a frame later, measures nothing at that
    /// moment, and the resulting zero inset is then cached -- which is exactly how a ring ends up
    /// cut in half. So every pass measures the overhang again and, when it grew, spends the same
    /// measured response on the difference. It converges in a frame or two and stops as soon as
    /// nothing hangs over the border.
    /// </remarks>
    private static void RefineInset(Dock dock, RectTransform node, Canvas? canvas, float targetDx)
    {
        if (!dock.Probed || dock.Fixups >= MaxInsetFixups)
            return;
        if (!TryScreenRect(node, canvas, out var rect))
            return;
        var overflow = OverflowLeftPixels(node, canvas, rect);
        if (overflow <= 1.5f)
            return;

        var wanted = (float)
            TouchTooltipPosition.DockInsetPixels(
                dock.Inset + overflow + InsetPadding,
                Screen.width,
                MinLeftMarginFraction,
                MaxInsetFraction
            );
        if (wanted <= dock.Inset + 0.5f)
        {
            // Already at the ceiling: further passes would only burn frames.
            dock.Fixups = MaxInsetFixups;
            return;
        }
        if (!OffsetFor(dock, targetDx + wanted, out var offset))
        {
            dock.Fixups = MaxInsetFixups;
            return;
        }
        node.localPosition = dock.Home + offset;
        dock.Offset = offset;
        dock.Inset = wanted;
        dock.Fixups++;
    }

    /// <summary>
    /// True when the column sits entirely outside the screen. The game parks it just past the right
    /// edge while loading and uses the same trick to hide it in play, so a parked column is not a
    /// panel the player can see: it must never be mirrored into view.
    /// </summary>
    private static bool IsParked(in Rect rect) => rect.xMin >= Screen.width - 2f || rect.xMax <= 2f;

    /// <summary>Puts a mirrored column back where the game had it.</summary>
    private static void Restore(Dock dock, RectTransform node)
    {
        // Writing home back is a no-op when the game has just placed the column natively, so this
        // is safe on the native path too, and it is the only thing that makes "right" recover from
        // "left" while a panel is still open.
        if (dock.Left && dock.HomeKnown)
            RestoreToHome(node, dock);
        dock.Left = false;
    }

    private static void RestoreToHome(RectTransform node, Dock dock)
    {
        try
        {
            node.localPosition = dock.Home;
        }
        catch (System.Exception)
        {
            // A column destroyed between frames has nothing left to restore.
        }
    }

    /// <summary>
    /// The local displacement that moves the column by <paramref name="targetPixels"/> sideways with
    /// no vertical component, using the response measured when the column was first solved.
    /// </summary>
    private static bool OffsetFor(Dock dock, float targetPixels, out Vector3 offset)
    {
        offset = default;
        if (!dock.Probed || dock.Step <= 0f)
            return false;
        var (a, b) = TouchTooltipPosition.SolveProbes(
            dock.ProbeAX,
            dock.ProbeAY,
            dock.ProbeBX,
            dock.ProbeBY,
            targetPixels
        );
        var local = new Vector3((float)(a * dock.Step), (float)(b * dock.Step), 0f);
        if (!float.IsFinite(local.x) || !float.IsFinite(local.y))
            return false;
        if (local.sqrMagnitude < 1e-6f)
            return false;
        offset = local;
        return true;
    }

    /// <summary>
    /// Writes the column to a local position and reads back where it ended up on screen.
    /// </summary>
    private static bool Measure(
        RectTransform node,
        Canvas? canvas,
        Vector3 localPosition,
        out Rect rect
    )
    {
        rect = default;
        try
        {
            node.localPosition = localPosition;
        }
        catch (System.Exception)
        {
            return false;
        }
        return TryScreenRect(node, canvas, out rect);
    }

    /// <summary>
    /// Measures how the column responds to a local displacement, then solves for the one that moves
    /// its centre exactly <paramref name="targetDx"/> pixels sideways and nothing vertically.
    /// </summary>
    private static bool Solve(
        RectTransform node,
        Canvas? canvas,
        Dock dock,
        Rect homeRect,
        float targetDx
    )
    {
        try
        {
            var step = ProbeStep(canvas, node);
            if (!Measure(node, canvas, dock.Home + new Vector3(step, 0f, 0f), out var right))
                return false;
            var probeAX = right.center.x - homeRect.center.x;
            var probeAY = right.center.y - homeRect.center.y;

            if (!Measure(node, canvas, dock.Home + new Vector3(0f, step, 0f), out var up))
                return false;
            var probeBX = up.center.x - homeRect.center.x;
            var probeBY = up.center.y - homeRect.center.y;

            var (a, b) = TouchTooltipPosition.SolveProbes(
                probeAX,
                probeAY,
                probeBX,
                probeBY,
                targetDx
            );
            var offset = new Vector3((float)(a * step), (float)(b * step), 0f);
            if (!float.IsFinite(offset.x) || !float.IsFinite(offset.y))
                return false;
            if (offset.sqrMagnitude < 1e-6f)
                return false;

            dock.ProbeAX = probeAX;
            dock.ProbeAY = probeAY;
            dock.ProbeBX = probeBX;
            dock.ProbeBY = probeBY;
            dock.Step = step;
            dock.Probed = true;

            // A mirrored column sits at the native margin, and the native margin can be zero: the
            // item's cooldown ring and the frame edge hang a few pixels left of the panel itself, so
            // a flush column loses them off screen. Push it back in by exactly that overhang, using
            // the same measured response to turn pixels into local units.
            dock.Inset = 0f;
            dock.Fixups = 0;
            if (Measure(node, canvas, dock.Home + offset, out var mirrored))
            {
                var overflow = OverflowLeftPixels(node, canvas, mirrored);
                var inset = (float)
                    TouchTooltipPosition.DockInsetPixels(
                        overflow + InsetPadding,
                        Screen.width,
                        MinLeftMarginFraction,
                        MaxInsetFraction
                    );
                if (inset > 0.5f && OffsetFor(dock, targetDx + inset, out var pushed))
                {
                    // Measure the pushed column once, so a ring that reports late still leaves a
                    // state the per-frame correction can build on.
                    node.localPosition = dock.Home + pushed;
                    offset = pushed;
                    dock.Inset = inset;
                }
            }

            dock.Offset = offset;
            return true;
        }
        catch (System.Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// How many pixels of the column's own drawing sit left of the screen edge.
    /// </summary>
    /// <remarks>
    /// Only graphics that belong to this column count: a masked subtree is clipped by its mask and
    /// can never be lost off screen, and a graphic much wider than the column is a background wash
    /// rather than part of the card.
    /// </remarks>
    private static float OverflowLeftPixels(RectTransform node, Canvas? canvas, Rect nodeRect)
    {
        var left = nodeRect.xMin;
        WalkDrawing(node, canvas, nodeRect.width, ref left, 0, float.NegativeInfinity);
        return left < 0f ? -left : 0f;
    }

    private static void WalkDrawing(
        RectTransform node,
        Canvas? canvas,
        float columnWidth,
        ref float left,
        int depth,
        float clipLeft
    )
    {
        if (depth > MaxOverflowDepth)
            return;
        try
        {
            // A mask clips its subtree rather than letting it hang out, so what a masked child can
            // still lose off screen is bounded by the mask's own left edge -- not by the column's.
            // The subtree is therefore still walked, with that edge folded into the measurement;
            // skipping it outright is how a ring that lives inside a viewport stops being counted.
            if (
                depth > 0
                && (node.GetComponent<Mask>() != null || node.GetComponent<RectMask2D>() != null)
            )
            {
                if (TryScreenRect(node, canvas, out var maskRect) && maskRect.xMin > clipLeft)
                    clipLeft = maskRect.xMin;
            }
            if (node.GetComponent<Graphic>() != null && TryScreenRect(node, canvas, out var rect))
            {
                if (rect.width <= columnWidth * 1.2f)
                {
                    var effective = rect.xMin > clipLeft ? rect.xMin : clipLeft;
                    if (effective < left)
                        left = effective;
                }
            }
            var count = node.childCount;
            for (var index = 0; index < count; index++)
            {
                if (node.GetChild(index)?.TryCast<RectTransform>() is not { } child)
                    continue;
                if (!child.gameObject.activeInHierarchy)
                    continue;
                WalkDrawing(child, canvas, columnWidth, ref left, depth + 1, clipLeft);
            }
        }
        catch (System.Exception)
        {
            // A hierarchy that changes under the walk just measures less of the column.
        }
    }

    /// <summary>
    /// How far to displace the column for a probe, in its parent's units. About 60 pixels on screen:
    /// large enough for the measurement to beat rounding, small enough to stay in the linear range.
    /// </summary>
    private static float ProbeStep(Canvas? canvas, RectTransform node)
    {
        var scale = 1f;
        var lossy = 1f;
        try
        {
            if (canvas != null)
                scale = Mathf.Max(1f, canvas.scaleFactor);
        }
        catch (System.Exception)
        {
            // A canvas without a readable scale factor is still measured against 1:1 pixels.
        }
        try
        {
            lossy = Mathf.Max(1e-3f, Mathf.Abs(node.lossyScale.x));
        }
        catch (System.Exception)
        {
            // Same fallback as above.
        }
        var step = 60f / (scale * lossy);
        return float.IsFinite(step) && step > 0f ? step : 60f;
    }

    /// <summary>
    /// Reads back the move once per column and re-solves if the measured result missed, so a wrong
    /// offset self-corrects instead of staying wrong for the rest of the run.
    /// </summary>
    private static void Verify(
        Dock dock,
        RectTransform node,
        Canvas? canvas,
        Rect homeRect,
        float targetDx
    )
    {
        try
        {
            if (!TryScreenRect(node, canvas, out var landed))
                return;
            var achieved = landed.center.x - homeRect.center.x;
            var drift = landed.center.y - homeRect.center.y;
            // The column is mirrored by the target, then pushed back in by the overhang it lost.
            var expected = targetDx + dock.Inset;

            if (!dock.SolveLogged)
            {
                dock.SolveLogged = true;
                AndroidPatchHost.ReportProbeError(
                    "tooltip_dock_solve",
                    new System.InvalidOperationException(
                        $"target={targetDx:F1}px inset={dock.Inset:F1}px achieved={achieved:F1}px "
                            + $"vertical={drift:F1}px "
                            + $"home={homeRect.x:F0},{homeRect.y:F0},{homeRect.width:F0}x{homeRect.height:F0} "
                            + $"landed={landed.x:F0},{landed.y:F0},{landed.width:F0}x{landed.height:F0} "
                            + $"offsetLocal={dock.Offset.x:F1},{dock.Offset.y:F1} step={ProbeStep(canvas, node):F2} "
                            + Describe(node, canvas)
                    )
                );
            }

            // A miss means something clamped or overrode the write. Re-solve a couple of times, then
            // leave the panel alone rather than fight it every frame.
            if (Mathf.Abs(achieved - expected) > 8f || Mathf.Abs(drift) > 8f)
            {
                if (dock.Retries < 2)
                {
                    dock.Retries++;
                    dock.Solved = false;
                }
                else
                {
                    Probe("solve_miss");
                }
            }
        }
        catch (System.Exception)
        {
            // Verification is diagnostics: it must never be the reason a move fails.
        }
    }

    private static void RestoreAll()
    {
        foreach (var entry in _docks)
        {
            var dock = entry.Value;
            var node = dock.Node;
            if (node == null)
                continue;
            try
            {
                Restore(dock, node);
            }
            catch (System.Exception)
            {
                // A column destroyed between frames has nothing left to restore.
            }
        }
    }

    /// <summary>
    /// The rect that carries the whole column, or null when no layer can be identified.
    /// </summary>
    /// <remarks>
    /// The deciding rule is not width, it is masking. A node that sits <em>inside</em> a
    /// <see cref="ScrollRect"/> is the scrolled content, so moving it slides the text out of the
    /// viewport while the background frame stays where it was -- exactly what happened while the
    /// dock moved the controller rect. Only a node with no <see cref="ScrollRect"/> above it, and
    /// narrower than the screen, can be the column root. When nothing qualifies the dock does
    /// nothing at all rather than risk tearing the panel apart.
    /// </remarks>
    private static RectTransform? Column(
        CardTooltipController controller,
        Canvas? canvas,
        Dock dock
    )
    {
        var start = controller.rectTransform;
        if (start == null)
            start = controller.TooltipRectTransform;
        if (start == null)
            return null;

        var limit = Screen.width * 0.99f;
        var host = Il2CppTheBazaar.Data.TooltipParentComponent;
        var hostPointer = host != null ? host.transform.Pointer : IntPtr.Zero;

        // The names the controller itself uses for its outermost layers, when they qualify.
        if (
            controller.HasMobileSecondaryTooltipContainer
            && IsColumn(
                controller.MobileSecondaryTooltipContainer,
                start,
                canvas,
                limit,
                hostPointer
            )
            && controller.MobileSecondaryTooltipContainer!.TryCast<RectTransform>() is { } container
        )
            return Reuse(dock, container);
        if (IsColumn(controller.CanvasContentRectTransform, start, canvas, limit, hostPointer))
            return Reuse(dock, controller.CanvasContentRectTransform);
        if (IsColumn(controller.ContentForWorldBounds, start, canvas, limit, hostPointer))
            return Reuse(dock, controller.ContentForWorldBounds);

        // Otherwise the outermost ancestor that is still this column rather than the screen or the
        // tooltip host root, which also holds the other tooltip.
        RectTransform? best = null;
        var current = start;
        while (current != null)
        {
            if (current.Pointer == hostPointer)
                break;
            if (IsColumn(current, start, canvas, limit, hostPointer))
                best = current;
            current = current.parent?.TryCast<RectTransform>();
        }
        if (best != null)
            return Reuse(dock, best);
        Probe("no_column");
        return null;
    }

    /// <summary>
    /// True when <paramref name="candidate"/> can be the column root: inside this tooltip, outside
    /// every scroll viewport, active, and narrower than the screen.
    /// </summary>
    private static bool IsColumn(
        Transform? candidate,
        Transform start,
        Canvas? canvas,
        float limit,
        IntPtr hostPointer
    )
    {
        if (candidate == null)
            return false;
        try
        {
            if (!candidate.gameObject.activeInHierarchy)
                return false;
        }
        catch (System.Exception)
        {
            return false;
        }
        try
        {
            // Either the content itself or an ancestor of it: both can be a column root.
            if (candidate.Pointer != start.Pointer && !start.IsChildOf(candidate))
                return false;
        }
        catch (System.Exception)
        {
            return false;
        }
        if (InsideScroll(candidate, hostPointer))
            return false;
        if (!TryScreenRect(candidate, canvas, out var rect))
            return false;
        return rect.width > 0f && rect.width <= limit;
    }

    /// <summary>
    /// True when a scroll view sits above <paramref name="candidate"/> inside this tooltip. Such a
    /// node is scrolled content: its position is recomputed from the viewport, and moving it only
    /// moves what is visible through the mask.
    /// </summary>
    private static bool InsideScroll(Transform candidate, IntPtr hostPointer)
    {
        try
        {
            var current = candidate.parent;
            for (var depth = 0; current != null && depth < 12; depth++)
            {
                if (current.Pointer == hostPointer)
                    return false;
                if (
                    current.TryCast<RectTransform>() is { } rect
                    && rect.GetComponent<ScrollRect>() != null
                )
                    return true;
                current = current.parent;
            }
        }
        catch (System.Exception)
        {
            // An unreadable chain is treated as "not a column" by the caller.
            return true;
        }
        return false;
    }

    /// <summary>Keeps the per-controller state attached to the rect that is actually moving.</summary>
    private static RectTransform Reuse(Dock dock, RectTransform node)
    {
        if (dock.Node == null || dock.Node.Pointer != node.Pointer)
        {
            dock.Node = node;
            dock.HomeKnown = false;
            dock.Left = false;
            dock.Solved = false;
            dock.SolveLogged = false;
            dock.Retries = 0;
        }
        return node;
    }

    private static Dock DockOf(CardTooltipController controller)
    {
        var pointer = controller.Pointer;
        if (_docks.TryGetValue(pointer, out var dock))
            return dock;
        // Pointers are recycled; a handful of live controllers is all this ever holds.
        if (_docks.Count > 16)
            _docks.Clear();
        dock = new Dock();
        _docks[pointer] = dock;
        return dock;
    }

    /// <summary>
    /// One line naming the layer that moves plus its ancestors. A wrong node cannot be seen in a
    /// screenshot, so each controller reports its chain once: the name, screen rect and the
    /// components that decide whether it is the background frame or the scroll content.
    /// </summary>
    private static string Describe(
        CardTooltipController controller,
        RectTransform node,
        Canvas? canvas
    )
    {
        try
        {
            var parts = new System.Text.StringBuilder();
            parts.Append("node=").Append(Describe(node, canvas));
            var current = node.parent?.TryCast<RectTransform>();
            for (var depth = 1; depth <= 6 && current != null; depth++)
            {
                parts.Append(" < ").Append(Describe(current, canvas));
                current = current.parent?.TryCast<RectTransform>();
            }
            var content = controller.rectTransform;
            if (content != null && content.Pointer != node.Pointer)
                parts.Append(" | content=").Append(Describe(content, canvas));
            return parts.ToString();
        }
        catch (System.Exception exception)
        {
            return "describe failed: " + exception.Message;
        }
    }

    private static string Describe(RectTransform rect, Canvas? canvas)
    {
        var bounds = TryScreenRect(rect, canvas, out var screen)
            ? $"{screen.x:F0},{screen.y:F0},{screen.width:F0}x{screen.height:F0}"
            : "no-rect";
        var flags = new System.Text.StringBuilder();
        if (rect.GetComponent<Image>() != null)
            flags.Append('I');
        if (rect.GetComponent<ScrollRect>() != null)
            flags.Append('S');
        if (rect.GetComponent<Mask>() != null || rect.GetComponent<RectMask2D>() != null)
            flags.Append('M');
        if (rect.GetComponent<LayoutGroup>() != null)
            flags.Append('L');
        return $"{rect.name}[{bounds}]{flags}";
    }

    /// <summary>
    /// A layout group recomputes anchoredPosition for its children on every rebuild, which would
    /// overwrite the move one frame later. Excluding the node is only needed when such a group is
    /// actually in charge of it.
    /// </summary>
    private static void IgnoreLayout(RectTransform node)
    {
        try
        {
            var parent = node.parent;
            if (parent == null || parent.GetComponent<LayoutGroup>() == null)
                return;
            var element =
                node.GetComponent<LayoutElement>() ?? node.gameObject.AddComponent<LayoutElement>();
            if (!element.ignoreLayout)
                element.ignoreLayout = true;
        }
        catch (System.Exception)
        {
            // A missing UI module is not worth failing the move over.
        }
    }

    private static Transform? ParentOf(CardTooltipController? controller)
    {
        try
        {
            var rect = controller?.rectTransform;
            return rect != null ? rect.parent : null;
        }
        catch (System.Exception)
        {
            return null;
        }
    }

    private static Canvas? CanvasOf(CardTooltipController controller)
    {
        var canvas = controller.RootCanvasComponent;
        if (canvas != null)
            return canvas.rootCanvas;
        var own = controller.GetComponentInParent<Canvas>(true);
        return own != null ? own.rootCanvas : null;
    }

    private static Camera? ScreenCamera(Canvas? canvas) =>
        canvas == null || canvas.renderMode == RenderMode.ScreenSpaceOverlay
            ? null
            : canvas.worldCamera;

    /// <summary>The root canvas a node draws on, for pixels-per-unit conversion in other patches.</summary>
    internal static Canvas? CanvasOf(Transform node)
    {
        try
        {
            var own = node.GetComponentInParent<Canvas>(true);
            return own != null ? own.rootCanvas : null;
        }
        catch (System.Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// The screen rectangle of a transform, in pixels. Shared with the other UI patches so every one
    /// of them measures the screen the same way (and reuses the same corner buffer).
    /// </summary>
    internal static bool TryScreenRect(Transform transform, Canvas? canvas, out Rect bounds)
    {
        bounds = default;
        if (transform == null)
            return false;
        if (transform is RectTransform rect)
            return TryScreenRect(rect, canvas, out bounds);
        var point = RectTransformUtility.WorldToScreenPoint(
            ScreenCamera(canvas),
            transform.position
        );
        bounds = new Rect(point.x, point.y, 0f, 0f);
        return true;
    }

    private static bool TryScreenRect(RectTransform rect, Canvas? canvas, out Rect bounds)
    {
        bounds = default;
        if (rect == null)
            return false;
        var corners = _corners ??= new Il2CppStructArray<Vector3>(4L);
        rect.GetWorldCorners(corners);
        var screenCamera = ScreenCamera(canvas);
        var min = RectTransformUtility.WorldToScreenPoint(screenCamera, corners[0]);
        var max = RectTransformUtility.WorldToScreenPoint(screenCamera, corners[2]);
        if (max.x - min.x <= 0f || max.y - min.y <= 0f)
            return false;
        bounds = Rect.MinMaxRect(min.x, min.y, max.x, max.y);
        return true;
    }
}
