using AetherSalon.Domain.Common;
using AetherSalon.Domain.Entities;
using AetherSalon.Domain.Enums;

namespace AetherSalon.Application.Calculations;

/// <summary>Context needed to price a commission line.</summary>
public sealed record CommissionLineInput(
    TicketLineType Type,
    Guid? ItemId,
    Guid? ServiceCategoryId,
    string? ProductBrand,
    decimal Quantity,
    /// <summary>Net, ex-tax revenue attributable to this staff member for the line.</summary>
    decimal Basis,
    /// <summary>Backbar cost consumed by the service (only used if the plan deducts it).</summary>
    decimal BackbarCost,
    bool IsPackageRedemption,
    decimal ListPrice);

public sealed record CommissionResult(decimal Amount, decimal Rate, decimal Basis, string RuleDescription);

/// <summary>
/// Resolves the most specific rule and computes commission.
/// Precedence: Service → ServiceCategory → AllServices → tiers → plan default
/// (and Product → ProductBrand → AllRetail → tiers → default for retail).
/// </summary>
public static class CommissionCalculator
{
    public static CommissionResult Calculate(CommissionPlan? plan, CommissionLineInput line, decimal periodToDateSales)
    {
        if (plan is null) return new(0, 0, 0, "No plan");
        if (line.Type is not (TicketLineType.Service or TicketLineType.Product)) return new(0, 0, 0, "Not commissionable");

        var basis = line.Basis;
        if (line.IsPackageRedemption)
        {
            if (!plan.PayOnPackageRedemptions) return new(0, 0, 0, "Package redemption");
            basis = line.ListPrice * line.Quantity;
        }

        var isService = line.Type == TicketLineType.Service;
        if (isService && plan.DeductBackbarCost) basis -= line.BackbarCost;
        basis = Math.Max(0, Money.Round(basis));

        var rule = FindRule(plan, line);
        if (rule is not null)
        {
            if (rule.ValueType == CommissionValueType.Fixed)
                return new(Money.Round(rule.Value * line.Quantity), 0, basis, $"Fixed {rule.Value:0.00} ({rule.Scope})");
            return new(Money.Round(basis * rule.Value), rule.Value, basis, $"{rule.Value:P0} ({rule.Scope})");
        }

        var tiers = plan.Tiers
            .Where(t => t.AppliesTo == (isService ? TierAppliesTo.Services : TierAppliesTo.Retail))
            .OrderBy(t => t.Threshold).ToList();

        if (plan.TierMode != TierMode.None && tiers.Count > 0)
        {
            var amount = plan.TierMode == TierMode.Stepped
                ? SteppedAmount(tiers, periodToDateSales, basis)
                : Money.Round(basis * RateAt(tiers, periodToDateSales + basis));
            var effective = basis == 0 ? 0 : Math.Round(amount / basis, 4);
            return new(amount, effective, basis, $"Tiered {plan.TierMode}");
        }

        var rate = isService ? plan.DefaultServiceRate : plan.DefaultRetailRate;
        return new(Money.Round(basis * rate), rate, basis, $"Default {rate:P0}");
    }

    public static CommissionRule? FindRule(CommissionPlan plan, CommissionLineInput line)
    {
        IEnumerable<CommissionRule> rules = plan.Rules;
        if (line.Type == TicketLineType.Service)
        {
            return rules.FirstOrDefault(r => r.Scope == CommissionScope.Service && r.TargetId == line.ItemId)
                ?? rules.FirstOrDefault(r => r.Scope == CommissionScope.ServiceCategory && r.TargetId == line.ServiceCategoryId && line.ServiceCategoryId != null)
                ?? rules.FirstOrDefault(r => r.Scope == CommissionScope.AllServices);
        }
        return rules.FirstOrDefault(r => r.Scope == CommissionScope.Product && r.TargetId == line.ItemId)
            ?? rules.FirstOrDefault(r => r.Scope == CommissionScope.ProductBrand && !string.IsNullOrEmpty(line.ProductBrand)
                                         && string.Equals(r.TargetText, line.ProductBrand, StringComparison.OrdinalIgnoreCase))
            ?? rules.FirstOrDefault(r => r.Scope == CommissionScope.AllRetail);
    }

    /// <summary>Rate of the highest tier whose threshold has been reached.</summary>
    public static decimal RateAt(IReadOnlyList<CommissionTier> tiersAscending, decimal salesToDate)
    {
        var rate = 0m;
        foreach (var t in tiersAscending)
            if (salesToDate >= t.Threshold) rate = t.Rate;
        return rate;
    }

    /// <summary>
    /// Marginal brackets: each slice of the new sales earns the rate of the bracket it falls in.
    /// </summary>
    public static decimal SteppedAmount(IReadOnlyList<CommissionTier> tiersAscending, decimal priorSales, decimal basis)
    {
        decimal total = 0;
        var from = priorSales;
        var to = priorSales + basis;
        for (var i = 0; i < tiersAscending.Count; i++)
        {
            var lower = tiersAscending[i].Threshold;
            var upper = i + 1 < tiersAscending.Count ? tiersAscending[i + 1].Threshold : decimal.MaxValue;
            var sliceStart = Math.Max(from, lower);
            var sliceEnd = Math.Min(to, upper);
            if (sliceEnd > sliceStart) total += (sliceEnd - sliceStart) * tiersAscending[i].Rate;
        }
        return Money.Round(total);
    }

    /// <summary>
    /// For sliding (retroactive) tiers: the whole period is re-priced at the final bracket and the
    /// difference to what was accrued line-by-line is paid as a true-up.
    /// </summary>
    public static decimal SlidingTrueUp(IReadOnlyList<CommissionTier> tiersAscending, decimal periodSales, decimal alreadyAccrued)
    {
        var target = Money.Round(periodSales * RateAt(tiersAscending, periodSales));
        return Math.Max(0, target - alreadyAccrued);
    }
}
