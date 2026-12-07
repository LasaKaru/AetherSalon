using AetherSalon.Domain.Common;
using AetherSalon.Domain.Entities;
using AetherSalon.Domain.Enums;

namespace AetherSalon.Application.Calculations;

/// <summary>
/// Pure, deterministic ticket maths. Order of operations:
/// gross → line discount → ticket discount (allocated pro-rata over discountable lines) → tax → tip.
/// Supports both tax-inclusive and tax-exclusive price lists.
/// </summary>
public static class TicketCalculator
{
    public static void Recalculate(Ticket ticket)
    {
        foreach (var line in ticket.Lines)
        {
            line.Gross = Money.Round(line.Quantity * line.UnitPrice);
            line.LineDiscount = line.ClientPackageItemId is not null
                ? line.Gross // prepaid via package
                : ComputeDiscount(line.Gross, line.LineDiscountType, line.LineDiscountValue);
            line.AllocatedDiscount = 0;
        }

        // Ticket-level discount, spread over discountable lines in proportion to their net value.
        var eligible = ticket.Lines.Where(l => l.IsDiscountable && l.Gross - l.LineDiscount > 0).ToList();
        var eligibleBase = eligible.Sum(l => l.Gross - l.LineDiscount);
        var ticketDiscount = Math.Min(eligibleBase, ComputeDiscount(eligibleBase, ticket.DiscountType, ticket.DiscountValue));
        if (ticketDiscount > 0)
        {
            var parts = Money.Allocate(ticketDiscount, eligible.Select(l => l.Gross - l.LineDiscount).ToArray());
            for (var i = 0; i < eligible.Count; i++) eligible[i].AllocatedDiscount = parts[i];
        }

        foreach (var line in ticket.Lines)
        {
            var taxable = Math.Max(0, line.Gross - line.LineDiscount - line.AllocatedDiscount);
            if (ticket.PricesIncludeTax)
            {
                line.Tax = line.TaxRate <= 0 ? 0 : Money.Round(taxable - taxable / (1 + line.TaxRate));
                line.NetExTax = taxable - line.Tax;
                line.LineTotal = taxable;
            }
            else
            {
                line.Tax = Money.Round(taxable * line.TaxRate);
                line.NetExTax = taxable;
                line.LineTotal = taxable + line.Tax;
            }
        }

        ticket.Subtotal = ticket.Lines.Sum(l => l.Gross);
        ticket.DiscountTotal = ticket.Lines.Sum(l => l.LineDiscount + l.AllocatedDiscount);
        ticket.TaxTotal = ticket.Lines.Sum(l => l.Tax);
        ticket.TipTotal = Money.Round(Math.Max(0, ticket.TipTotal));
        ticket.Total = ticket.Lines.Sum(l => l.LineTotal) + ticket.TipTotal;
        ticket.PaidTotal = ticket.Payments.Where(p => !p.IsVoided).Sum(p => p.Amount);
        ticket.Balance = Money.Round(ticket.Total - ticket.PaidTotal);

        if (ticket.Status is TicketStatus.Open or TicketStatus.PartiallyPaid or TicketStatus.Paid)
        {
            ticket.Status = ticket.PaidTotal <= 0 ? TicketStatus.Open
                : ticket.Balance > 0 ? TicketStatus.PartiallyPaid
                : TicketStatus.Paid;
        }
    }

    public static decimal ComputeDiscount(decimal baseAmount, DiscountType? type, decimal value)
    {
        if (type is null || value <= 0 || baseAmount <= 0) return 0;
        var d = type == DiscountType.Percentage ? Money.Round(baseAmount * Math.Min(value, 1m)) : Money.Round(value);
        return Math.Min(d, baseAmount);
    }

    /// <summary>Amount on which a tip percentage is calculated.</summary>
    public static decimal TipBase(Ticket ticket, bool preTax) =>
        ticket.Lines.Where(l => l.Type == TicketLineType.Service).Sum(l => preTax ? l.NetExTax : l.LineTotal);

    /// <summary>
    /// Adds a payment, capping cash at the balance and recording change. Non-cash tenders cannot
    /// exceed the balance.
    /// </summary>
    public static Payment AddPayment(Ticket ticket, PaymentMethod method, decimal amount, string reference, Guid takenBy, DateTime now)
    {
        Recalculate(ticket);
        if (amount <= 0) throw new ArgumentOutOfRangeException(nameof(amount), "Payment must be positive.");
        if (ticket.Balance <= 0) throw new InvalidOperationException("This ticket is already fully paid.");

        var applied = Math.Min(amount, ticket.Balance);
        if (method != PaymentMethod.Cash && amount > ticket.Balance)
            applied = ticket.Balance;

        var payment = new Payment
        {
            TicketId = ticket.Id,
            Method = method,
            Amount = Money.Round(applied),
            Tendered = Money.Round(amount),
            Change = method == PaymentMethod.Cash ? Money.Round(amount - applied) : 0,
            Reference = reference,
            TakenById = takenBy,
            PaidAt = now
        };
        ticket.Payments.Add(payment);
        Recalculate(ticket);
        return payment;
    }
}
