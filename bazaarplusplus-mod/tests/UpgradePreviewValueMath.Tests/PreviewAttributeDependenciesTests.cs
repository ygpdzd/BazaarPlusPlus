using BazaarPlusPlus.Game.Tooltips;
using Xunit;

namespace UpgradePreviewMath.Tests;

public sealed class PreviewAttributeDependenciesTests
{
    [Fact]
    public void Chained_references_use_corrected_inputs_and_keep_unrelated_bonuses()
    {
        var graph = new PreviewAttributeDependencies<string>();
        foreach (var projected in new[] { false, true })
        {
            graph.Add("burn", "heal", projected, v => v * 2);
            graph.Add("damage", "burn", projected, v => v / 10);
        }
        var source = new Dictionary<string, int>
        {
            ["damage"] = 20,
            ["burn"] = 5,
            ["heal"] = 10,
        };
        var preview = new Dictionary<string, int>(source) { ["damage"] = 40 };
        graph.Apply(source, preview, new Dictionary<string, UpgradePreviewMultipliers>());
        Assert.Equal(7, preview["burn"]);
        Assert.Equal(14, preview["heal"]);
        Assert.Equal(5, source["burn"]);
    }

    [Fact]
    public void A_new_or_removed_aura_changes_only_its_own_contribution()
    {
        var graph = new PreviewAttributeDependencies<string>();
        graph.Add("damage", "shield", false, v => v);
        graph.Add("damage", "heal", true, v => v);
        var source = new Dictionary<string, int> { ["damage"] = 20, ["shield"] = 24 };
        var preview = new Dictionary<string, int>(source) { ["damage"] = 40 };
        graph.Apply(source, preview, new Dictionary<string, UpgradePreviewMultipliers>());
        Assert.Equal(4, preview["shield"]);
        Assert.Equal(40, preview["heal"]);
    }

    [Fact]
    public void Multiplier_scales_only_the_change_in_the_derived_amount()
    {
        var graph = new PreviewAttributeDependencies<int>();
        graph.Add(1, 2, false, v => v / 10);
        graph.Add(1, 2, true, v => v / 10);
        var source = new Dictionary<int, int> { [1] = 20, [2] = 2 };
        var preview = new Dictionary<int, int> { [1] = 40, [2] = 4 };
        graph.Apply(
            source,
            preview,
            new Dictionary<int, UpgradePreviewMultipliers> { [2] = new(1, 2) }
        );
        Assert.Equal(8, preview[2]);
    }

    [Fact]
    public void Cycles_missing_inputs_and_native_overrides_are_left_alone()
    {
        var graph = new PreviewAttributeDependencies<int>();
        graph.Add(1, 2, true, v => v);
        graph.Add(2, 1, true, v => v);
        graph.Add(9, 3, true, v => v);
        graph.Add(3, 4, true, v => v);
        var source = new Dictionary<int, int>
        {
            [1] = 1,
            [2] = 2,
            [3] = 3,
            [4] = 4,
        };
        var preview = new Dictionary<int, int>(source);
        graph.Apply(
            source,
            preview,
            new Dictionary<int, UpgradePreviewMultipliers>(),
            new HashSet<int> { 4 }
        );
        Assert.Equal(source, preview);
    }
}
