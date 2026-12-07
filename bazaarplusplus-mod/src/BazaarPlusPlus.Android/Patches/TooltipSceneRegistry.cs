#nullable enable
using Il2CppTheBazaar.UI.Tooltips;

namespace BazaarPlusPlus.Android.Patches;

/// <summary>
/// The two detail columns the game owns, read from the tooltip host. The host is the single authority
/// for both of them — the mirror itself has always relied on it alone — so reading its two fields is
/// O(1) and covers every card/encounter the patches ever have to move.
/// </summary>
/// <remarks>
/// The previous builds also ran a full-scene <c>FindObjectsByType</c> here "just in case" the host
/// field was empty. That is the single most expensive call in these patches (it walks every loaded
/// object), and it ran several times a second while a panel was open. The host is never empty while a
/// tooltip is actually shown — a tooltip cannot exist without its host — so the scan was pure
/// redundancy, and it is dropped here.
/// </remarks>
internal static class TooltipSceneRegistry
{
    // Reused buffers so the O(1) reads below allocate nothing on the frame path. Both lists are only
    // ever consumed by an immediate foreach; callers never hold them past the loop.
    private static readonly List<CardTooltipController> _controllers = new(2);
    private static readonly List<MonsterBoardTooltip> _boards = new(2);

    /// <summary>The host's primary and secondary tooltip columns. O(1), no scene scan, no allocation.</summary>
    public static IReadOnlyList<CardTooltipController> Controllers()
    {
        _controllers.Clear();
        try
        {
            var host = Il2CppTheBazaar.Data.TooltipParentComponent;
            if (host != null)
            {
                if (host.CardTooltipController != null)
                    _controllers.Add(host.CardTooltipController);
                if (host.SecondaryCardTooltipController != null)
                    _controllers.Add(host.SecondaryCardTooltipController);
            }
        }
        catch (System.Exception)
        {
            // The host is not up yet: an empty list is the honest answer, not a scan of the scene.
        }
        return _controllers;
    }

    /// <summary>
    /// The monster boards owned by the host's columns. A board lives on its owning controller, so
    /// reading it off the host is O(1) and is exactly the set the old scene scan would have found.
    /// </summary>
    public static IReadOnlyList<MonsterBoardTooltip> Boards()
    {
        _boards.Clear();
        try
        {
            var host = Il2CppTheBazaar.Data.TooltipParentComponent;
            if (host != null)
            {
                CollectBoard(host.CardTooltipController);
                CollectBoard(host.SecondaryCardTooltipController);
            }
        }
        catch (System.Exception)
        {
            // Same as above: no host, no boards, no scan.
        }
        return _boards;
    }

    private static void CollectBoard(CardTooltipController? controller)
    {
        var board = controller?._monsterBoardTooltip;
        if (board != null && !_boards.Contains(board))
            _boards.Add(board);
    }
}
