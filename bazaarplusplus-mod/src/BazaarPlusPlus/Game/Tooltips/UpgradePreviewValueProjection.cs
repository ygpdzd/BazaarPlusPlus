#nullable enable
using BazaarGameClient.Domain.Models.Cards;
using BazaarGameClient.Domain.Tooltips;
using BazaarGameShared.Domain.Cards;
using BazaarGameShared.Domain.Cards.Item;
using BazaarGameShared.Domain.Core.Types;
using BazaarGameShared.Domain.Values;

namespace BazaarPlusPlus.Game.Tooltips;

internal sealed class UpgradePreviewValueProjection
{
    private UpgradePreviewValueProjection(
        ItemCard card,
        ItemCard sourceCard,
        ITCard template,
        ValueContext valueContext
    )
    {
        Card = card;
        SourceCard = sourceCard;
        Template = template;
        ValueContext = valueContext;
    }

    internal List<PercentagePreview<ECardAttributeType>>? Comparisons { get; private init; }

    internal ItemCard Card { get; }

    internal ItemCard SourceCard { get; }

    internal ITCard Template { get; }

    internal ValueContext ValueContext { get; }

    internal static bool TryCreate(
        ItemCard source,
        ITCard template,
        ValueContext sourceValueContext,
        out UpgradePreviewValueProjection projection
    )
    {
        projection = null!;
        if (source == null || template is not TCardItem itemTemplate)
            return false;

        var nextTier = source.GetNextTier();
        if (
            nextTier == source.Tier
            || !itemTemplate.TryGetTierTemplate(nextTier, out var next)
            || next == null
        )
            return false;

        var attributes = new Dictionary<ECardAttributeType, int>(source.Attributes);
        foreach (var attribute in source.Attributes.Keys.Concat(next.Attributes.Keys).Distinct())
        {
            var currentBase = itemTemplate.GetAttributeBaseValueAtTier(attribute, source.Tier);
            var nextBase = itemTemplate.GetAttributeBaseValueAtTier(attribute, nextTier);
            if (!nextBase.HasValue)
                continue;

            if (source.Attributes.TryGetValue(attribute, out var currentValue))
            {
                attributes[attribute] = UpgradePreviewValueMath.ProjectAttribute(
                    currentValue,
                    currentBase,
                    nextBase.Value
                );
            }
            else
            {
                attributes[attribute] = nextBase.Value;
            }
        }

        var projectedCard = new ItemCard
        {
            InstanceId = source.InstanceId,
            TemplateId = source.TemplateId,
            Attributes = attributes,
            Heroes = new HashSet<EHero>(source.Heroes),
            HiddenTags = new HashSet<EHiddenTag>(source.HiddenTags),
            Size = source.Size,
            Tags = new HashSet<ECardTag>(source.Tags),
            Tier = nextTier,
            Type = source.Type,
            Owner = source.Owner,
            LeftSocketId = source.LeftSocketId,
            Section = source.Section,
            State = source.State,
            Template = template,
            Enchantment = source.Enchantment,
        };

        var comparisons = ApplyRuntimeMultipliers(
            source,
            projectedCard,
            itemTemplate,
            nextTier,
            sourceValueContext
        );

        projection = new UpgradePreviewValueProjection(
            projectedCard,
            source,
            template,
            new ValueContext(sourceValueContext.Run, projectedCard, sourceValueContext.EventContext)
        )
        {
            Comparisons = comparisons,
        };
        return true;
    }

    internal bool TryResolve(ITooltipComponent? component, out float value)
    {
        value = default;
        if (component is not ITooltipToken token)
            return false;

        var context = new TooltipContext(Card, Template, ValueContext);
        ITooltipToken? projectedToken = token switch
        {
            TooltipComponentAttribute attribute when attribute.ReferencedAttribute.HasValue =>
                TooltipComponentAttribute.Create(
                    context,
                    attribute.ReferencedAttribute.Value.ToString(),
                    attribute.StartWordIndex
                ),
            TooltipComponentAbility ability => TooltipComponentAbility.Create(
                context,
                ability.EffectId,
                ability.Accessor,
                ability.StartWordIndex
            ),
            TooltipComponentAura aura => TooltipComponentAura.Create(
                context,
                aura.EffectId,
                aura.Accessor,
                aura.StartWordIndex
            ),
            _ => null,
        };

        var resolved = projectedToken?.Resolve();
        if (!resolved.HasValue)
            return false;

        value = resolved.Value;
        return true;
    }

    internal bool TryResolveEffectiveCooldowns(
        out float currentSeconds,
        out float upgradedSeconds
    ) =>
        UpgradePreviewValueMath.TryEffectiveCooldownSeconds(
            SourceCard.Attributes.TryGetValue(ECardAttributeType.CooldownMax, out var currentMs)
                ? currentMs
                : null,
            Card.Attributes.TryGetValue(ECardAttributeType.CooldownMax, out var upgradedMs)
                ? upgradedMs
                : null,
            out currentSeconds,
            out upgradedSeconds
        );

    internal static bool ProjectLocked(
        ItemCard source,
        ItemCard preview,
        TCardItem template,
        ValueContext context
    )
    {
        if (ReferenceEquals(source, preview) || source.TemplateId != preview.TemplateId)
            return false;
        var native = preview.Attributes;
        var values = new Dictionary<ECardAttributeType, int>(native);
        var eligible = new HashSet<ECardAttributeType>();
        var protectedValues = new HashSet<ECardAttributeType>();
        foreach (var pair in native)
        {
            var key = pair.Key;
            if (
                !source.Attributes.TryGetValue(key, out var current)
                || template.GetAttributeBaseValueAtTier(key, source.Tier) is not int from
                || template.GetAttributeBaseValueAtTier(key, preview.Tier) is not int to
            )
                continue;
            // Native variants copy live values when a tier inherits an attribute. A new
            // enchantment can still change its multiplier even if the base is unchanged.
            if (pair.Value != to && pair.Value != current)
            {
                protectedValues.Add(key);
                continue;
            }
            eligible.Add(key);
            values[key] = UpgradePreviewValueMath.ProjectAttribute(current, from, to);
        }
        preview.Attributes = values;
        try
        {
            ApplyRuntimeMultipliers(
                source,
                preview,
                template,
                preview.Tier,
                context,
                eligible,
                protectedValues
            );
            if (values.Any(pair => !native.TryGetValue(pair.Key, out var old) || pair.Value != old))
                return true;
            preview.Attributes = native;
            return false;
        }
        catch
        {
            preview.Attributes = native;
            throw;
        }
    }

    private static List<PercentagePreview<ECardAttributeType>>? ApplyRuntimeMultipliers(
        ItemCard source,
        ItemCard projected,
        TCardItem template,
        ETier nextTier,
        ValueContext sourceValueContext,
        HashSet<ECardAttributeType>? eligible = null,
        HashSet<ECardAttributeType>? protectedValues = null
    )
    {
        var dependencies = new PreviewAttributeDependencies<ECardAttributeType>();
        var auraMultipliers = UpgradePreviewAttributeMultiplierResolver.Resolve(
            source,
            projected,
            sourceValueContext,
            dependencies
        );
        foreach (var attribute in projected.Attributes.Keys.ToArray())
        {
            if (eligible != null && !eligible.Contains(attribute))
                continue;
            var currentBase = template.GetAttributeBaseValueAtTier(attribute, source.Tier);
            var nextBase = template.GetAttributeBaseValueAtTier(attribute, nextTier);
            if (!nextBase.HasValue)
                continue;

            var multipliers = UpgradePreviewMultipliers.Identity;
            if (attribute == ECardAttributeType.CooldownMax)
            {
                multipliers = multipliers.Times(
                    new UpgradePreviewMultipliers(
                        ResolveCooldownMultiplier(source),
                        ResolveCooldownMultiplier(projected)
                    )
                );
            }

            if (auraMultipliers.TryGetValue(attribute, out var auraMultiplier))
                multipliers = multipliers.Times(auraMultiplier);

            if (
                UpgradePreviewValueMath.TryApplyMultipliers(
                    currentBase.HasValue
                    && source.Attributes.TryGetValue(attribute, out var currentValue)
                        ? currentValue
                        : null,
                    currentBase,
                    nextBase.Value,
                    multipliers,
                    out var projectedValue
                )
            )
                projected.Attributes[attribute] = projectedValue;
        }
        dependencies.Apply(
            source.Attributes,
            projected.Attributes,
            auraMultipliers,
            protectedValues
        );
        return dependencies.Comparisons;
    }

    private static float ResolveCooldownMultiplier(ItemCard card) =>
        UpgradePreviewValueMath.CooldownMultiplier(
            card.Attributes.GetValueOrDefault(ECardAttributeType.PercentCooldownReduction)
        );
}
