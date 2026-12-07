using AetherSalon.Domain.Common;
using AetherSalon.Domain.Entities;

namespace AetherSalon.Application.Calculations;

public sealed record ReorderSuggestion(
    Product Product,
    decimal AverageDailyUsage,
    decimal ReorderPoint,
    decimal SuggestedContainers,
    decimal EstimatedCost,
    int? DaysOfStockLeft);

public static class ReorderAdvisor
{
    /// <summary>
    /// Reorder point = max(manual reorder level, daily usage × (lead time + safety days)).
    /// Order enough containers to cover the reorder point plus <paramref name="coverDays"/> of usage.
    /// </summary>
    public static ReorderSuggestion? Evaluate(Product p, decimal usedLastPeriod, int periodDays, int leadTimeDays,
        int safetyDays = 3, int coverDays = 30)
    {
        if (!p.IsActive) return null;
        var daily = periodDays > 0 ? usedLastPeriod / periodDays : 0;
        var reorderPoint = Math.Max(p.ReorderLevel, daily * (leadTimeDays + safetyDays));
        if (p.QuantityOnHand > reorderPoint) return null;

        decimal containers;
        if (p.ReorderQuantity > 0)
        {
            containers = p.ReorderQuantity;
        }
        else
        {
            var target = reorderPoint + daily * coverDays;
            var needed = Math.Max(0, target - p.QuantityOnHand);
            var size = p.ContainerSize <= 0 ? 1 : p.ContainerSize;
            containers = Math.Max(1, Math.Ceiling(needed / size));
        }

        int? daysLeft = daily > 0 ? (int)Math.Floor(p.QuantityOnHand / daily) : null;
        return new ReorderSuggestion(p, Math.Round(daily, 2), Math.Round(reorderPoint, 2), containers,
            Money.Round(containers * p.CostPrice), daysLeft);
    }

    /// <summary>Weighted average cost per container after receiving stock.</summary>
    public static decimal WeightedAverageCost(decimal onHandBase, decimal currentCostPerContainer, decimal containerSize,
        decimal receivedContainers, decimal receivedCostPerContainer)
    {
        var size = containerSize <= 0 ? 1 : containerSize;
        var onHandContainers = Math.Max(0, onHandBase / size);
        var totalQty = onHandContainers + receivedContainers;
        if (totalQty <= 0) return receivedCostPerContainer;
        return Math.Round((onHandContainers * currentCostPerContainer + receivedContainers * receivedCostPerContainer) / totalQty, 4);
    }
}

public static class LoyaltyCalculator
{
    public static int PointsEarned(decimal eligibleSpend, decimal pointsPerUnit, decimal multiplier = 1m) =>
        eligibleSpend <= 0 ? 0 : (int)Math.Floor(eligibleSpend * pointsPerUnit * Math.Max(multiplier, 0));

    public static decimal RedemptionValue(int points, decimal pointValue) => Money.Round(points * pointValue);

    /// <summary>Points needed to cover <paramref name="amount"/>, limited by the balance and the minimum.</summary>
    public static int PointsToCover(decimal amount, int balance, decimal pointValue, int minimum)
    {
        if (pointValue <= 0 || balance < minimum) return 0;
        var needed = (int)Math.Ceiling(amount / pointValue);
        var use = Math.Min(balance, needed);
        return use < minimum ? 0 : use;
    }
}
