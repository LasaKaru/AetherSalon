using System.Text;
using AetherSalon.Application.Settings;
using AetherSalon.Domain.Entities;
using AetherSalon.Domain.Enums;

namespace AetherSalon.Application.Services;

public sealed record ReceiptContext(Ticket Ticket, BusinessSettings Settings, Branch? Branch, Client? Client, string CashierName);

/// <summary>
/// Renders a plain-text receipt for 58/80 mm thermal printers. Header and footer are owner-editable
/// templates; the body layout adapts to the configured character width.
/// </summary>
public static class ReceiptRenderer
{
    public static string RenderText(ReceiptContext ctx)
    {
        var s = ctx.Settings;
        var t = ctx.Ticket;
        var w = Math.Clamp(s.ReceiptWidthChars, 24, 64);
        var sb = new StringBuilder();
        var tokens = Tokens(ctx);

        foreach (var line in TemplateRenderer.Render(s.ReceiptHeader, tokens).Split('\n'))
            if (!string.IsNullOrWhiteSpace(line)) sb.AppendLine(Center(line.Trim(), w));
        sb.AppendLine(new string('=', w));
        sb.AppendLine(Pair($"Ticket {t.Number}", (t.ClosedAt ?? t.OpenedAt).ToString("dd MMM yyyy HH:mm"), w));
        if (ctx.Client is not null) sb.AppendLine(Pair("Client", ctx.Client.FullName, w));
        sb.AppendLine(Pair("Served by", ctx.CashierName, w));
        sb.AppendLine(new string('-', w));

        foreach (var l in t.Lines.OrderBy(l => l.SortOrder))
        {
            var qty = l.Quantity != 1 ? $"{l.Quantity:0.##} x " : "";
            sb.AppendLine(Pair(Truncate(qty + l.Description, w - 11), s.FormatMoney(l.Gross), w));
            if (s.ReceiptShowStaff && !string.IsNullOrEmpty(l.StaffName)) sb.AppendLine("  with " + l.StaffName);
            var disc = l.LineDiscount + l.AllocatedDiscount;
            if (l.ClientPackageItemId is not null) sb.AppendLine(Pair("  Package redemption", "-" + s.FormatMoney(l.Gross), w));
            else if (disc > 0) sb.AppendLine(Pair($"  {(string.IsNullOrEmpty(l.DiscountReason) ? "Discount" : l.DiscountReason)}", "-" + s.FormatMoney(disc), w));
            if (l.Type == TicketLineType.GiftCardSale && !string.IsNullOrEmpty(l.Reference)) sb.AppendLine("  Code: " + l.Reference);
        }

        sb.AppendLine(new string('-', w));
        sb.AppendLine(Pair("Subtotal", s.FormatMoney(t.Subtotal), w));
        if (t.DiscountTotal > 0) sb.AppendLine(Pair("Discounts", "-" + s.FormatMoney(t.DiscountTotal), w));
        sb.AppendLine(Pair(t.PricesIncludeTax ? $"{s.TaxLabel} (incl.)" : s.TaxLabel, s.FormatMoney(t.TaxTotal), w));
        if (t.TipTotal > 0) sb.AppendLine(Pair("Gratuity", s.FormatMoney(t.TipTotal), w));
        sb.AppendLine(Pair("TOTAL", s.FormatMoney(t.Total), w));
        sb.AppendLine(new string('-', w));

        foreach (var p in t.Payments.Where(p => !p.IsVoided))
        {
            var label = p.Method switch
            {
                PaymentMethod.GiftCard => $"Gift card {p.Reference}",
                PaymentMethod.LoyaltyPoints => $"Points ({p.Reference})",
                PaymentMethod.MobileWallet => "Wallet",
                PaymentMethod.BankTransfer => "Transfer",
                _ => p.Method.ToString()
            };
            sb.AppendLine(Pair(label, s.FormatMoney(p.Amount), w));
            if (p.Change > 0) sb.AppendLine(Pair("  Change", s.FormatMoney(p.Change), w));
        }
        if (t.Balance > 0) sb.AppendLine(Pair("BALANCE DUE", s.FormatMoney(t.Balance), w));

        if (s.ReceiptShowLoyalty && ctx.Client is not null && s.LoyaltyEnabled)
        {
            sb.AppendLine(new string('-', w));
            if (t.LoyaltyPointsEarned > 0) sb.AppendLine(Pair("Points earned", $"+{t.LoyaltyPointsEarned}", w));
            sb.AppendLine(Pair("Points balance", ctx.Client.LoyaltyPoints.ToString(), w));
        }

        sb.AppendLine(new string('=', w));
        foreach (var line in TemplateRenderer.Render(s.ReceiptFooter, tokens).Split('\n'))
            if (!string.IsNullOrWhiteSpace(line)) sb.AppendLine(Center(line.Trim(), w));
        return sb.ToString();
    }

    public static Dictionary<string, string?> Tokens(ReceiptContext ctx) => new()
    {
        ["BusinessName"] = ctx.Settings.BusinessName,
        ["Tagline"] = ctx.Settings.Tagline,
        ["BranchName"] = ctx.Branch?.Name,
        ["BranchAddress"] = ctx.Branch?.Address,
        ["BranchPhone"] = ctx.Branch?.Phone,
        ["TaxNumber"] = ctx.Branch?.TaxNumber,
        ["ClientFirstName"] = ctx.Client?.FirstName ?? "friend",
        ["ClientName"] = ctx.Client?.FullName,
        ["TicketNumber"] = ctx.Ticket.Number,
        ["Total"] = ctx.Settings.FormatMoney(ctx.Ticket.Total),
        ["Date"] = (ctx.Ticket.ClosedAt ?? ctx.Ticket.OpenedAt).ToString("d MMM yyyy"),
        ["Cashier"] = ctx.CashierName
    };

    private static string Pair(string left, string right, int width)
    {
        var space = width - right.Length - 1;
        if (left.Length > space) left = left[..Math.Max(0, space)];
        return left.PadRight(space) + " " + right;
    }

    private static string Center(string text, int width)
    {
        if (text.Length >= width) return text[..width];
        return new string(' ', (width - text.Length) / 2) + text;
    }

    private static string Truncate(string text, int max) => text.Length <= max ? text : text[..(max - 1)] + "…";
}
