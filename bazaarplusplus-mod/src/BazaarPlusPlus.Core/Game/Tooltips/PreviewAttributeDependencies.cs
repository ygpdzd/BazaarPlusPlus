#nullable enable
namespace BazaarPlusPlus.Game.Tooltips;

/// <summary>Self-targeted additive auras whose inputs are other attributes on the same item.</summary>
public sealed class PreviewAttributeDependencies<T>
    where T : notnull
{
    private sealed record Edge(
        T Input,
        T Output,
        bool Projected,
        Func<int, float> Evaluate,
        float? Factor
    );

    public List<PercentagePreview<T>>? Comparisons { get; private set; }

    private List<Edge>? _edges;

    public void Add(
        T input,
        T output,
        bool projected,
        Func<int, float> evaluate,
        float? factor = null
    ) => (_edges ??= new()).Add(new(input, output, projected, evaluate, factor));

    // The ordinary projection has already carried the old aura forward along with other buffs.
    // Replace only its contribution, after its inputs (including enchantment multipliers) settle.
    public void Apply(
        IReadOnlyDictionary<T, int> live,
        Dictionary<T, int> preview,
        IReadOnlyDictionary<T, UpgradePreviewMultipliers> multipliers,
        HashSet<T>? protectedValues = null
    )
    {
        Comparisons = null;
        if (_edges == null)
            return;
        var pending = _edges.GroupBy(e => e.Output).ToDictionary(g => g.Key, g => g.ToArray());
        while (pending.Count != 0)
        {
            var count = pending.Count;
            foreach (var output in pending.Keys.ToArray())
            {
                var edges = pending[output];
                if (protectedValues?.Contains(output) == true)
                {
                    pending.Remove(output);
                    continue;
                }
                if (edges.Any(e => e.Projected && pending.ContainsKey(e.Input)))
                    continue;
                pending.Remove(output);
                float delta = 0;
                foreach (var edge in edges)
                {
                    var values = edge.Projected ? preview : live;
                    if (!values.TryGetValue(edge.Input, out var input))
                    {
                        delta = float.NaN;
                        break;
                    }
                    delta += edge.Evaluate(input) * (edge.Projected ? 1 : -1);
                }
                var scale = multipliers.GetValueOrDefault(
                    output,
                    UpgradePreviewMultipliers.Identity
                );
                if (!float.IsFinite(delta) || scale.Current <= 0 || scale.Projected < 0)
                    continue;
                var value = preview.GetValueOrDefault(output) + delta * scale.Projected;
                if (!float.IsFinite(value) || value >= int.MaxValue)
                    continue;
                if (delta != 0)
                    preview[output] = (int)
                        Math.Round(Math.Max(0, value), MidpointRounding.AwayFromZero);
                if (
                    edges.Length != 2
                    || !live.TryGetValue(output, out var before)
                    || !preview.TryGetValue(output, out var after)
                )
                    continue;
                var first = edges[0];
                var second = edges[1];
                if (
                    first.Projected != second.Projected
                    && first.Factor is float factor
                    && factor > 0
                    && second.Factor == factor
                    && EqualityComparer<T>.Default.Equals(first.Input, second.Input)
                )
                    (Comparisons ??= new()).Add(new(first.Input, output, factor, before, after));
            }
            // A cycle has no safe evaluation order. Keep the native values for that component.
            if (count == pending.Count)
                break;
        }
    }
}
