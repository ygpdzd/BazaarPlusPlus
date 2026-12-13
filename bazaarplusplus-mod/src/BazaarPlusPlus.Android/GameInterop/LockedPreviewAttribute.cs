using BazaarPlusPlus.Game.Tooltips;

namespace BazaarPlusPlus.Android.GameInterop;

internal static class LockedPreviewAttribute
{
    // Only replace an untouched template value. A variant may already have applied its own change.
    internal static bool TryProject(int current, int from, int? to, int native, out int projected)
    {
        projected = native;
        if (to == null || native != to.Value)
            return false;
        projected = UpgradePreviewValueMath.ProjectAttribute(current, from, to.Value);
        return true;
    }
}
