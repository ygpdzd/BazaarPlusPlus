#nullable enable
using System.Reflection;
using BazaarGameClient.Domain.Models.Cards;
using BazaarGameShared.Domain.Cards.Item;
using BazaarGameShared.Domain.Values;
using BazaarPlusPlus.Game.Tooltips;
using BazaarPlusPlus.Infrastructure;
using BazaarPlusPlus.Infrastructure.Logging;
using HarmonyLib;
using TheBazaar;
using TheBazaar.Tooltips;

namespace BazaarPlusPlus.Patches.Tooltips;

[HarmonyPatch]
internal static class LockedItemPreviewPatch
{
    // Older game builds have no variant picker. Patch only the recognized native preview builder.
    [HarmonyTargetMethods]
    private static IEnumerable<MethodBase> TargetMethods()
    {
        var type = AccessTools.TypeByName("TheBazaar.UI.Tooltips.CardLockPreviewState");
        if (
            type == null
            || AccessTools.Field(type, "_baseTooltipData")?.FieldType != typeof(CardTooltipData)
        )
            yield break;
        var method = AccessTools.Method(type, "BuildPreviewCard", Type.EmptyTypes);
        if (method?.ReturnType == typeof(Card))
            yield return method;
    }

    [HarmonyPostfix]
    private static void Postfix(CardTooltipData ____baseTooltipData, Card __result)
    {
        try
        {
            if (
                __result is ItemCard preview
                && ____baseTooltipData?.CardInstance is ItemCard source
                && ____baseTooltipData.CardTemplate is TCardItem template
                && source.Section != null
                && !Data.IsInCombat
            )
                UpgradePreviewValueProjection.ProjectLocked(
                    source,
                    preview,
                    template,
                    new ValueContext(Data.Run, source)
                );
        }
        catch (Exception exception)
        {
            BppLog.WarnEvent(
                new BppLogEvent(BppLogFeatureScope.Tooltips, "tooltips.locked_preview.degraded"),
                exception
            );
        }
    }
}
