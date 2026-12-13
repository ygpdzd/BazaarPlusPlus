#nullable enable
using BazaarPlusPlus.Android.GameInterop;
using BazaarPlusPlus.Localization;
using HarmonyLib;
using Il2CppTheBazaar.UI.Tooltips;

namespace BazaarPlusPlus.Android.Patches;

[HarmonyPatch(typeof(CardLockPreviewState), nameof(CardLockPreviewState.BuildPreviewCard))]
internal static class LockedItemPreviewPatch
{
    private static readonly LocalizedTextSet Estimate = new(
        "Preview estimates supported modifiers only.",
        "预览已估算部分修正，实际效果可能不同。",
        "預覽已估算部分修正，實際效果可能不同。"
    );
    private static TMP_Text? _notice;
    private static string? _originalNotice;

    internal static void ShowEstimate(bool applied)
    {
        if (_notice != null && _originalNotice != null)
            _notice.text = _originalNotice;
        _notice = null;
        _originalNotice = null;
        if (!applied)
            return;
        var root = TooltipSceneRegistry.FindPanel()?._panelRoot;
        if (root == null)
            return;
        _notice = TooltipSceneRegistry.FindNamed(root, "DisclaimerText")?.GetComponent<TMP_Text>();
        if (_notice == null)
            return;
        _originalNotice = _notice.text;
        _notice.text = L.Resolve(Estimate);
    }

    [HarmonyPostfix]
    private static void Postfix(
        CardLockPreviewState __instance,
        Il2CppBazaarGameClient.Domain.Models.Cards.Card __result
    )
    {
        if (
            __result == null
            || __instance._baseTooltipData == null
            || AndroidPatchHost.Mode != AndroidPatchMode.Enabled
        )
            return;
        try
        {
            var applied = AndroidUpgradePreviewValueProjection.ProjectLocked(
                __instance._baseTooltipData,
                __result
            );
            ShowEstimate(applied);
        }
        catch (Exception exception)
        {
            AndroidPatchHost.ReportProbeError("locked_item_preview", exception);
        }
    }
}

[HarmonyPatch(typeof(CardLockPreviewState), nameof(CardLockPreviewState.RevertToBaseState))]
internal static class LockedItemPreviewResetPatch
{
    [HarmonyPostfix]
    private static void Postfix() => LockedItemPreviewPatch.ShowEstimate(false);
}
