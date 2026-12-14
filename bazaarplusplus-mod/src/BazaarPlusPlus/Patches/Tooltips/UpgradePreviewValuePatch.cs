#nullable enable
using System.Reflection;
using BazaarGameClient.Domain.Tooltips;
using BazaarGameShared.Domain.Core.Types;
using BazaarGameShared.Domain.Effect.AuraActions;
using BazaarPlusPlus.Game.Tooltips;
using HarmonyLib;
using TheBazaar;
using TheBazaar.Tooltips;

namespace BazaarPlusPlus.Patches.Tooltips;

[HarmonyPatch(typeof(CardTooltipData), "RenderTooltip", [typeof(TooltipBuilder)])]
internal static class UpgradePreviewTooltipRenderScopePatch
{
    [HarmonyPrefix]
    private static void Prefix() => UpgradePreviewValueRegistry.BeginTooltipRender();

    [HarmonyPostfix]
    private static void Postfix(CardTooltipData __instance, TooltipBuilder __0, ref string __result)
    {
        if (
            UpgradePreviewValueRegistry.Comparisons(__instance) is not { } comparisons
            || Data.TooltipTypography is not { } typography
        )
            return;
        __result = PercentagePreview<ECardAttributeType>.Append(
            comparisons,
            __0.Content,
            __result,
            (attribute, value) => typography.GetAttributeStringWithIcon(attribute, value).Item1,
            (output, before, after) => typography.GetFusionString(output, before, after).Item1
        );
    }

    [HarmonyFinalizer]
    private static void Finalizer() => UpgradePreviewValueRegistry.EndTooltipRender();
}

[HarmonyPatch(typeof(TooltipComponentAura), nameof(TooltipComponentAura.Resolve))]
internal static class UpgradePreviewAuraValueContextPatch
{
    [HarmonyPostfix]
    private static void Postfix(TooltipComponentAura __instance)
    {
        if (
            !__instance.ReferencedAttribute.HasValue
            && __instance.Aura.Action
                is TAuraActionCardModifyAttribute
                    or TAuraActionPlayerModifyAttribute
        )
            UpgradePreviewValueRegistry.CaptureFallbackComponent(__instance);
    }
}

[HarmonyPatch]
internal static class UpgradePreviewValuePatch
{
    private static MethodBase? TargetMethod() =>
        AccessTools.Method(
            typeof(CardTooltipData),
            "RenderStylizedAttributeValue",
            [
                typeof(ECardAttributeType),
                typeof(float),
                typeof(ECardAttributeType?),
                typeof(ITooltipComponent),
            ]
        );

    [HarmonyPostfix]
    private static void Postfix(
        CardTooltipData __instance,
        ref ECardAttributeType attributeType,
        ref float value,
        ref ECardAttributeType? styleAsAttribute,
        ITooltipComponent? component,
        ref (string? tooltipSegment, bool renderedWithIcon) __result
    )
    {
        if (
            !UpgradePreviewValueRegistry.TryResolveNextValue(
                __instance,
                component,
                out var nextValue
            )
        )
            return;

        // The native method mutates its value parameter into display units before this
        // postfix runs. Only the independently projected value is still in raw units.
        var currentValue = value;
        nextValue = UpgradePreviewValueRegistry.ConvertProjectedValueToRenderedUnits(
            attributeType,
            styleAsAttribute,
            nextValue
        );

        var currentText = UpgradePreviewValueMath.Format(currentValue);
        if (UpgradePreviewValueMath.HaveSameFormattedValue(currentValue, nextValue))
        {
            __result = styleAsAttribute.HasValue
                ? Data.TooltipTypography.GetAttributeStringWithIcon(
                    styleAsAttribute.Value,
                    currentText
                )
                : (currentText, false);
            return;
        }

        __result = Data.TooltipTypography.GetFusionString(
            styleAsAttribute,
            currentText,
            UpgradePreviewValueMath.Format(nextValue)
        );
    }
}
