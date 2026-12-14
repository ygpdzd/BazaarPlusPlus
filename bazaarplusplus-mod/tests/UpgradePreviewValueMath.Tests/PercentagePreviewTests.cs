using BazaarPlusPlus.Game.Tooltips;
using Xunit;

namespace UpgradePreviewMath.Tests;

public sealed class PercentagePreviewTests
{
    private const string Icons = "<sprite name=Burn><sprite name=Damage>";
    private static readonly PercentagePreview<string> Burn = new("Damage", "Burn", .1f, 2, 3);

    private static string Render(
        string content,
        string text,
        params PercentagePreview<string>[] values
    ) =>
        PercentagePreview<string>.Append(
            values,
            content,
            text,
            (attr, value) => $"<sprite name={attr}><color={attr}>{value}</color>",
            (attr, a, b) => $"<sprite name={attr}><color={attr}>{a}<sprite name=Fusion>{b}</color>"
        );

    [Theory]
    [InlineData("造成灼烧，等量于此物品伤害的10%")]
    [InlineData("Burn equal to 10 % of Damage")]
    [InlineData("傷害的10％")]
    public void Appends_native_comparison_once(string content)
    {
        var original = Icons + content + "</line-height>";
        var result = Render(content, original, Burn);
        Assert.Equal(
            Icons
                + content
                + "<nobr>（<sprite name=Burn><color=Burn>2<sprite name=Fusion>3</color>）</nobr></line-height>",
            result
        );
        Assert.Equal(result, Render(content, result, Burn));
    }

    [Theory]
    [InlineData("110%", Icons)]
    [InlineData("10%", "<sprite name=Damage>")]
    [InlineData("10%", "<sprite name=Burn>")]
    [InlineData("10% and 20%", Icons)]
    [InlineData("{ability.0} 10%", Icons)]
    [InlineData("No percentage", Icons)]
    public void Does_not_guess_when_the_line_does_not_match(string raw, string rendered) =>
        Assert.Equal(rendered, Render(raw, rendered, Burn));

    [Fact]
    public void Ambiguous_values_are_not_annotated()
    {
        Assert.Equal(Icons, Render("10%", Icons, Burn, Burn));
    }

    [Theory]
    [InlineData("Burn")]
    [InlineData("Poison")]
    [InlineData("Shield")]
    public void Unchanged_total_uses_output_icon_and_color_once(string output)
    {
        var unchanged = Burn with { Output = output, Next = 2 };
        var icons = $"<sprite name={output}><sprite name=Damage>";
        var result = Render("10%", icons, unchanged);
        Assert.Equal(
            icons + $"<nobr>（<sprite name={output}><color={output}>2</color>）</nobr>",
            result
        );
        Assert.Equal(result, Render("10%", result, unchanged));
    }
}
