using AetherSalon.Domain.Common;
using AetherSalon.Domain.Entities;
using AetherSalon.Domain.Enums;

namespace AetherSalon.Application.Calculations;

public sealed record TipShare(Guid? StaffId, decimal Amount)
{
    public bool IsPool => StaffId is null;
}

/// <summary>Splits a ticket's tip between the staff who served the client.</summary>
public static class TipDistributor
{
    public static IReadOnlyList<TipShare> Distribute(decimal tip, IEnumerable<TicketLine> lines, TipDistributionMode mode, decimal poolPercent)
    {
        tip = Money.Round(tip);
        if (tip <= 0) return Array.Empty<TipShare>();

        var weights = StaffWeights(lines);
        if (weights.Count == 0) return new[] { new TipShare(null, tip) };

        var result = new List<TipShare>();
        var distributable = tip;

        if (mode == TipDistributionMode.PoolShare && poolPercent > 0)
        {
            var pool = Money.Round(tip * Math.Min(poolPercent, 1m));
            result.Add(new TipShare(null, pool));
            distributable -= pool;
        }

        switch (mode)
        {
            case TipDistributionMode.EqualSplit:
            {
                var parts = Money.Allocate(distributable, weights.Select(_ => 1m).ToArray());
                result.AddRange(weights.Select((w, i) => new TipShare(w.StaffId, parts[i])));
                break;
            }
            case TipDistributionMode.PrimaryProvider:
            {
                var primary = weights.OrderByDescending(w => w.Weight).First();
                result.Add(new TipShare(primary.StaffId, distributable));
                break;
            }
            default:
            {
                var parts = Money.Allocate(distributable, weights.Select(w => w.Weight).ToArray());
                result.AddRange(weights.Select((w, i) => new TipShare(w.StaffId, parts[i])));
                break;
            }
        }

        return result.Where(r => r.Amount != 0).ToList();
    }

    /// <summary>
    /// Value each staff member contributed. Services count first; if the ticket has no services
    /// (retail only) product sales are used. Assistant shares are honoured.
    /// </summary>
    private static List<(Guid StaffId, decimal Weight)> StaffWeights(IEnumerable<TicketLine> lines)
    {
        var all = lines.ToList();
        var source = all.Where(l => l.Type == TicketLineType.Service && l.StaffId is not null).ToList();
        if (source.Count == 0) source = all.Where(l => l.Type == TicketLineType.Product && l.StaffId is not null).ToList();

        var map = new Dictionary<Guid, decimal>();
        foreach (var l in source)
        {
            // Package-redeemed lines have zero value; weight them by list price so the stylist still gets tipped.
            var value = l.ClientPackageItemId is not null ? l.Gross : l.Gross - l.LineDiscount - l.AllocatedDiscount;
            if (value <= 0) value = 0.01m;
            var assistantPart = l.AssistantStaffId is not null ? value * Math.Clamp(l.AssistantShare, 0, 1) : 0;
            Add(map, l.StaffId!.Value, value - assistantPart);
            if (l.AssistantStaffId is not null && assistantPart > 0) Add(map, l.AssistantStaffId.Value, assistantPart);
        }
        return map.Select(kv => (kv.Key, kv.Value)).ToList();

        static void Add(Dictionary<Guid, decimal> m, Guid k, decimal v) => m[k] = m.TryGetValue(k, out var e) ? e + v : v;
    }
}
