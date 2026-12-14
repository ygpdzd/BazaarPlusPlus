#nullable enable
using System.Globalization;

namespace BazaarPlusPlus.Game.Tooltips;

// Literal percentage lines have no value token. Match both native keyword icons and the
// actual aura coefficient, never localized card names or the order of tooltip lines.
public readonly record struct PercentagePreview<T>(
    T Input,
    T Output,
    float Factor,
    int Current,
    int Next
)
{
    public static string Append(
        IReadOnlyList<PercentagePreview<T>>? candidates,
        string? content,
        string rendered,
        Func<T, string, string?> attributeMarkup,
        Func<T, string, string, string?> fusion
    )
    {
        if (
            candidates == null
            || string.IsNullOrEmpty(content)
            || string.IsNullOrEmpty(rendered)
            || content.IndexOf('{') >= 0
            || rendered.Contains("<sprite name=Fusion>")
        )
            return rendered;
        var percent = content.IndexOfAny(PercentSigns);
        if (percent <= 0 || content.IndexOfAny(PercentSigns, percent + 1) >= 0)
            return rendered;
        var end = percent;
        while (end > 0 && char.IsWhiteSpace(content[end - 1]))
            end--;
        var start = end;
        while (start > 0 && (char.IsDigit(content[start - 1]) || content[start - 1] is '.' or ','))
            start--;
        if (
            start == end
            || !float.TryParse(
                content.Substring(start, end - start).Replace(',', '.'),
                NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture,
                out var rate
            )
        )
            return rendered;
        PercentagePreview<T>? match = null;
        foreach (var candidate in candidates)
        {
            if (
                Math.Abs(rate - candidate.Factor * 100f) > 0.001f
                || !HasIcon(rendered, attributeMarkup(candidate.Input, "0"))
                || !HasIcon(rendered, attributeMarkup(candidate.Output, "0"))
            )
                continue;
            if (match.HasValue)
                return rendered;
            match = candidate;
        }
        if (match is not { } value)
            return rendered;
        var current = UpgradePreviewValueMath.Format(value.Current);
        var label =
            value.Current == value.Next
                ? attributeMarkup(value.Output, current)
                : fusion(value.Output, current, UpgradePreviewValueMath.Format(value.Next));
        if (string.IsNullOrEmpty(label))
            return rendered;
        var suffix = "<nobr>（" + label + "）</nobr>";
        if (rendered.Contains(suffix))
            return rendered;
        const string close = "</line-height>";
        return rendered.EndsWith(close, StringComparison.Ordinal)
            ? rendered.Insert(rendered.Length - close.Length, suffix)
            : rendered + suffix;
    }

    private static readonly char[] PercentSigns = ['%', '％'];

    private static bool HasIcon(string text, string? markup)
    {
        if (string.IsNullOrEmpty(markup))
            return false;
        var start = markup.IndexOf("<sprite name=", StringComparison.Ordinal);
        if (start < 0)
            return false;
        var end = markup.IndexOf('>', start);
        return end > start && text.Contains(markup.Substring(start, end - start + 1));
    }
}
