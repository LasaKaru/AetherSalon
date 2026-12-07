using AetherSalon.Application.Calculations;
using AetherSalon.Domain.Common;
using AetherSalon.Domain.Entities;
using AetherSalon.Domain.Enums;

namespace AetherSalon.Tests;

public class MoneyTests
{
    [Fact]
    public void Allocate_always_sums_to_total()
    {
        var parts = Money.Allocate(10m, new[] { 1m, 1m, 1m });
        Assert.Equal(10m, parts.Sum());
        Assert.Contains(3.34m, parts);
    }

    [Fact]
    public void Allocate_with_zero_weights_splits_equally()
    {
        var parts = Money.Allocate(9m, new[] { 0m, 0m, 0m });
        Assert.All(parts, p => Assert.Equal(3m, p));
    }
}

public class TicketCalculatorTests
{
    private static Ticket TicketWith(params (TicketLineType Type, decimal Price, decimal Tax)[] lines)
    {
        var t = new Ticket();
        foreach (var (type, price, tax) in lines)
            t.Lines.Add(new TicketLine { Type = type, UnitPrice = price, Quantity = 1, TaxRate = tax });
        TicketCalculator.Recalculate(t);
        return t;
    }

    [Fact]
    public void Tax_exclusive_totals()
    {
        var t = TicketWith((TicketLineType.Service, 100, 0.08m), (TicketLineType.Product, 25, 0.08m));
        Assert.Equal(125m, t.Subtotal);
        Assert.Equal(10m, t.TaxTotal);
        Assert.Equal(135m, t.Total);
        Assert.Equal(TicketStatus.Open, t.Status);
    }

    [Fact]
    public void Tax_inclusive_extracts_tax_from_price()
    {
        var t = new Ticket { PricesIncludeTax = true };
        t.Lines.Add(new TicketLine { Type = TicketLineType.Service, UnitPrice = 108, Quantity = 1, TaxRate = 0.08m });
        TicketCalculator.Recalculate(t);
        Assert.Equal(108m, t.Total);
        Assert.Equal(8m, t.TaxTotal);
        Assert.Equal(100m, t.Lines[0].NetExTax);
    }

    [Fact]
    public void Ticket_discount_is_allocated_pro_rata_and_skips_gift_cards()
    {
        var t = TicketWith((TicketLineType.Service, 75, 0), (TicketLineType.Product, 25, 0), (TicketLineType.GiftCardSale, 50, 0));
        t.DiscountType = DiscountType.Percentage;
        t.DiscountValue = 0.10m;
        TicketCalculator.Recalculate(t);
        Assert.Equal(7.5m, t.Lines[0].AllocatedDiscount);
        Assert.Equal(2.5m, t.Lines[1].AllocatedDiscount);
        Assert.Equal(0m, t.Lines[2].AllocatedDiscount);
        Assert.Equal(140m, t.Total);
    }

    [Fact]
    public void Package_redemption_zeroes_the_line()
    {
        var t = TicketWith((TicketLineType.Service, 45, 0.08m));
        t.Lines[0].ClientPackageItemId = Guid.NewGuid();
        TicketCalculator.Recalculate(t);
        Assert.Equal(0m, t.Total);
    }

    [Fact]
    public void Split_payments_with_cash_change_and_partial_balance()
    {
        var t = TicketWith((TicketLineType.Service, 100, 0));
        t.TipTotal = 15;
        TicketCalculator.Recalculate(t);
        TicketCalculator.AddPayment(t, PaymentMethod.Card, 60, "", Guid.Empty, DateTime.Now);
        Assert.Equal(TicketStatus.PartiallyPaid, t.Status);
        Assert.Equal(55m, t.Balance);

        var cash = TicketCalculator.AddPayment(t, PaymentMethod.Cash, 60, "", Guid.Empty, DateTime.Now);
        Assert.Equal(55m, cash.Amount);
        Assert.Equal(5m, cash.Change);
        Assert.Equal(TicketStatus.Paid, t.Status);
        Assert.Equal(0m, t.Balance);
    }

    [Fact]
    public void Card_payment_is_capped_at_balance()
    {
        var t = TicketWith((TicketLineType.Service, 40, 0));
        var p = TicketCalculator.AddPayment(t, PaymentMethod.Card, 100, "", Guid.Empty, DateTime.Now);
        Assert.Equal(40m, p.Amount);
        Assert.Equal(0m, p.Change);
    }
}

public class CommissionCalculatorTests
{
    private static CommissionLineInput Service(decimal basis, Guid? serviceId = null, Guid? categoryId = null, decimal backbar = 0) =>
        new(TicketLineType.Service, serviceId ?? Guid.NewGuid(), categoryId, null, 1, basis, backbar, false, basis);

    [Fact]
    public void Default_rates_apply_when_no_rule()
    {
        var plan = new CommissionPlan { DefaultServiceRate = 0.4m, DefaultRetailRate = 0.1m };
        Assert.Equal(40m, CommissionCalculator.Calculate(plan, Service(100), 0).Amount);
        var retail = new CommissionLineInput(TicketLineType.Product, Guid.NewGuid(), null, "Aether", 2, 50, 0, false, 25);
        Assert.Equal(5m, CommissionCalculator.Calculate(plan, retail, 0).Amount);
    }

    [Fact]
    public void Most_specific_rule_wins()
    {
        var serviceId = Guid.NewGuid();
        var categoryId = Guid.NewGuid();
        var plan = new CommissionPlan
        {
            DefaultServiceRate = 0.4m,
            Rules =
            {
                new CommissionRule { Scope = CommissionScope.AllServices, Value = 0.3m },
                new CommissionRule { Scope = CommissionScope.ServiceCategory, TargetId = categoryId, Value = 0.35m },
                new CommissionRule { Scope = CommissionScope.Service, TargetId = serviceId, ValueType = CommissionValueType.Fixed, Value = 12 }
            }
        };
        Assert.Equal(12m, CommissionCalculator.Calculate(plan, Service(100, serviceId, categoryId), 0).Amount);
        Assert.Equal(35m, CommissionCalculator.Calculate(plan, Service(100, null, categoryId), 0).Amount);
        Assert.Equal(30m, CommissionCalculator.Calculate(plan, Service(100), 0).Amount);
    }

    [Fact]
    public void Backbar_cost_is_deducted_when_configured()
    {
        var plan = new CommissionPlan { DefaultServiceRate = 0.5m, DeductBackbarCost = true };
        Assert.Equal(45m, CommissionCalculator.Calculate(plan, Service(100, backbar: 10), 0).Amount);
    }

    [Fact]
    public void Stepped_tiers_split_across_brackets()
    {
        var plan = new CommissionPlan
        {
            TierMode = TierMode.Stepped,
            Tiers =
            {
                new CommissionTier { Threshold = 0, Rate = 0.30m },
                new CommissionTier { Threshold = 1000, Rate = 0.40m }
            }
        };
        // 900 already sold; 200 more → 100 @30% + 100 @40% = 70
        Assert.Equal(70m, CommissionCalculator.Calculate(plan, Service(200), 900).Amount);
    }

    [Fact]
    public void Sliding_tiers_true_up_whole_period()
    {
        var tiers = new List<CommissionTier> { new() { Threshold = 0, Rate = 0.30m }, new() { Threshold = 1000, Rate = 0.40m } };
        // Sold 1200 total, accrued 380 along the way → owed 480 → true-up 100
        Assert.Equal(100m, CommissionCalculator.SlidingTrueUp(tiers, 1200, 380));
    }

    [Fact]
    public void Package_redemption_pays_on_list_price_if_enabled()
    {
        var plan = new CommissionPlan { DefaultServiceRate = 0.4m, PayOnPackageRedemptions = true };
        var line = new CommissionLineInput(TicketLineType.Service, Guid.NewGuid(), null, null, 1, 0, 0, true, 45);
        Assert.Equal(18m, CommissionCalculator.Calculate(plan, line, 0).Amount);
        plan.PayOnPackageRedemptions = false;
        Assert.Equal(0m, CommissionCalculator.Calculate(plan, line, 0).Amount);
    }
}

public class TipDistributorTests
{
    private static readonly Guid A = Guid.NewGuid();
    private static readonly Guid B = Guid.NewGuid();

    private static List<TicketLine> Lines() => new()
    {
        new TicketLine { Type = TicketLineType.Service, StaffId = A, Gross = 150 },
        new TicketLine { Type = TicketLineType.Service, StaffId = B, Gross = 50 },
        new TicketLine { Type = TicketLineType.Product, StaffId = B, Gross = 40 }
    };

    [Fact]
    public void By_service_value()
    {
        var shares = TipDistributor.Distribute(20, Lines(), TipDistributionMode.ByServiceValue, 0);
        Assert.Equal(15m, shares.Single(s => s.StaffId == A).Amount);
        Assert.Equal(5m, shares.Single(s => s.StaffId == B).Amount);
    }

    [Fact]
    public void Equal_split_and_primary()
    {
        Assert.All(TipDistributor.Distribute(20, Lines(), TipDistributionMode.EqualSplit, 0), s => Assert.Equal(10m, s.Amount));
        var primary = TipDistributor.Distribute(20, Lines(), TipDistributionMode.PrimaryProvider, 0);
        Assert.Single(primary);
        Assert.Equal(A, primary[0].StaffId);
    }

    [Fact]
    public void Pool_share_takes_house_percentage_first()
    {
        var shares = TipDistributor.Distribute(20, Lines(), TipDistributionMode.PoolShare, 0.10m);
        Assert.Equal(2m, shares.Single(s => s.IsPool).Amount);
        Assert.Equal(20m, shares.Sum(s => s.Amount));
    }

    [Fact]
    public void Assistant_share_is_honoured()
    {
        var lines = new List<TicketLine> { new() { Type = TicketLineType.Service, StaffId = A, AssistantStaffId = B, AssistantShare = 0.25m, Gross = 100 } };
        var shares = TipDistributor.Distribute(10, lines, TipDistributionMode.ByServiceValue, 0);
        Assert.Equal(7.5m, shares.Single(s => s.StaffId == A).Amount);
        Assert.Equal(2.5m, shares.Single(s => s.StaffId == B).Amount);
    }
}

public class SchedulingTests
{
    private static readonly Guid Stylist = Guid.NewGuid();
    private static readonly DateTime Day = new(2026, 12, 8);

    private static Appointment Appt(DateTime start, int duration, int procOffset = 0, int proc = 0)
    {
        var a = new Appointment { Start = start, End = start.AddMinutes(duration) };
        a.Items.Add(new AppointmentItem { StaffId = Stylist, Start = start, DurationMinutes = duration, ProcessingOffsetMinutes = procOffset, ProcessingMinutes = proc });
        return a;
    }

    [Fact]
    public void Overlap_is_flagged_as_double_booking()
    {
        var existing = Appt(Day.AddHours(10), 60);
        var candidate = Appt(Day.AddHours(10.5), 30);
        var conflicts = ScheduleConflictDetector.Detect(candidate, new[] { existing }, new Dictionary<Guid, IReadOnlyList<StaffWorkingHours>>(), Array.Empty<StaffTimeOff>());
        Assert.Contains(conflicts, c => c.Kind == ConflictKind.DoubleBooked);
    }

    [Fact]
    public void Booking_inside_colour_processing_time_is_allowed()
    {
        // Colour 10:00–11:30; stylist free 10:30–11:05 while it develops.
        var colour = Appt(Day.AddHours(10), 90, 30, 35);
        var quickCut = Appt(Day.AddHours(10.5), 30);
        var conflicts = ScheduleConflictDetector.Detect(quickCut, new[] { colour }, new Dictionary<Guid, IReadOnlyList<StaffWorkingHours>>(), Array.Empty<StaffTimeOff>());
        Assert.Empty(conflicts);
    }

    [Fact]
    public void Outside_working_hours_is_warned()
    {
        var hours = new Dictionary<Guid, IReadOnlyList<StaffWorkingHours>>
        {
            [Stylist] = new[] { new StaffWorkingHours { Day = Day.DayOfWeek, Start = TimeSpan.FromHours(9), End = TimeSpan.FromHours(17), IsWorking = true } }
        };
        var late = Appt(Day.AddHours(16.5), 60);
        Assert.Contains(ScheduleConflictDetector.Detect(late, Array.Empty<Appointment>(), hours, Array.Empty<StaffTimeOff>()), c => c.Kind == ConflictKind.OutsideWorkingHours);
    }

    [Fact]
    public void Free_slots_skip_busy_ranges()
    {
        var busy = new List<TimeRange> { new(Day.AddHours(10), Day.AddHours(11)) };
        var slots = AvailabilityFinder.FreeSlots(busy, Day.AddHours(9), Day.AddHours(12), 60, 30).ToList();
        Assert.Equal(new[] { Day.AddHours(9), Day.AddHours(11) }, slots);
    }

    [Fact]
    public void Wait_time_queues_walk_ins_in_order()
    {
        var now = Day.AddHours(10);
        var busy = new Dictionary<Guid, List<TimeRange>> { [Stylist] = new() { new(now.AddMinutes(-30), now.AddMinutes(20)) } };
        var q = new[]
        {
            new WaitlistEntry { AddedAt = now.AddMinutes(-10) },
            new WaitlistEntry { AddedAt = now.AddMinutes(-5) }
        };
        var est = WaitTimeEstimator.Estimate(now, q, busy, new[] { Stylist }, _ => 30, (_, _) => true, Day.AddHours(19));
        Assert.Equal(TimeSpan.FromMinutes(20), est[0].Wait);
        Assert.Equal(TimeSpan.FromMinutes(50), est[1].Wait);
    }

    [Fact]
    public void Rebook_uses_client_rhythm_when_available()
    {
        var visits = new[] { Day.AddDays(-90), Day.AddDays(-60), Day.AddDays(-30) };
        var s = RebookAdvisor.Suggest(Day, visits, 42);
        Assert.Equal(30, s.IntervalDays);
        Assert.Equal(42, RebookAdvisor.Suggest(Day, Array.Empty<DateTime>(), 42).IntervalDays);
    }
}

public class InventoryMathTests
{
    [Fact]
    public void Reorder_suggestion_covers_lead_time_and_cover_days()
    {
        var p = new Product { Name = "Developer", ContainerSize = 1000, QuantityOnHand = 500, ReorderLevel = 1000, CostPrice = 11 };
        var s = ReorderAdvisor.Evaluate(p, usedLastPeriod: 3000, periodDays: 30, leadTimeDays: 5)!;
        Assert.NotNull(s);
        Assert.Equal(100m, s.AverageDailyUsage);
        Assert.Equal(5, s.DaysOfStockLeft);
        // reorder point = max(1000, 100*(5+3)) = 1000; target = 1000 + 3000 = 4000; need 3500 → 4 containers
        Assert.Equal(4m, s.SuggestedContainers);
    }

    [Fact]
    public void No_suggestion_when_stock_is_healthy()
    {
        var p = new Product { ContainerSize = 1, QuantityOnHand = 50, ReorderLevel = 5 };
        Assert.Null(ReorderAdvisor.Evaluate(p, 10, 30, 5));
    }

    [Fact]
    public void Weighted_average_cost()
    {
        // 2 bottles @10 on hand + 2 bottles @14 received → 12
        Assert.Equal(12m, ReorderAdvisor.WeightedAverageCost(2000, 10, 1000, 2, 14));
    }

    [Fact]
    public void Loyalty_points()
    {
        Assert.Equal(120, LoyaltyCalculator.PointsEarned(60, 1, 2));
        Assert.Equal(0, LoyaltyCalculator.PointsToCover(10, 50, 0.05m, 100));
        Assert.Equal(200, LoyaltyCalculator.PointsToCover(10, 500, 0.05m, 100));
    }
}
