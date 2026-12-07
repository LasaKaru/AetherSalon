namespace AetherSalon.Domain.Common;

public static class Money
{
    /// <summary>Rounds to cents using commercial (away-from-zero) rounding.</summary>
    public static decimal Round(decimal value) => Math.Round(value, 2, MidpointRounding.AwayFromZero);

    /// <summary>
    /// Splits <paramref name="total"/> across <paramref name="weights"/> proportionally so that the
    /// parts always add up exactly to the total (remainder cents go to the largest weights first).
    /// </summary>
    public static decimal[] Allocate(decimal total, IReadOnlyList<decimal> weights)
    {
        var result = new decimal[weights.Count];
        if (weights.Count == 0) return result;

        var weightSum = weights.Sum();
        if (weightSum <= 0)
        {
            // Equal split fallback.
            return Allocate(total, Enumerable.Repeat(1m, weights.Count).ToArray());
        }

        decimal allocated = 0;
        for (var i = 0; i < weights.Count; i++)
        {
            result[i] = Math.Round(total * weights[i] / weightSum, 2, MidpointRounding.ToZero);
            allocated += result[i];
        }

        var remainder = Round(total - allocated);
        var step = remainder >= 0 ? 0.01m : -0.01m;
        var order = Enumerable.Range(0, weights.Count).OrderByDescending(i => weights[i]).ToArray();
        var k = 0;
        while (remainder != 0)
        {
            result[order[k % order.Length]] += step;
            remainder -= step;
            k++;
        }
        return result;
    }
}
