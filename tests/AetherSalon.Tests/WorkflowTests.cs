using AetherSalon.Application.Abstractions;
using AetherSalon.Application.Calculations;
using AetherSalon.Application.Reporting;
using AetherSalon.Application.Services;
using AetherSalon.Domain.Entities;
using AetherSalon.Domain.Enums;
using AetherSalon.Infrastructure.Export;
using AetherSalon.Infrastructure.Sync;
using Microsoft.EntityFrameworkCore;

namespace AetherSalon.Tests;

/// <summary>End-to-end flows over the seeded demo database.</summary>
public class WorkflowTests
{
    [Fact]
    public async Task Seeder_creates_a_living_salon()
    {
        await using var host = await TestHost.CreateAsync();
        await using var db = host.Factory.CreateConcrete();
        Assert.True(await db.Staff.CountAsync() >= 8);
        Assert.True(await db.Tickets.CountAsync() > 200);
        Assert.True(await db.Appointments.CountAsync(a => a.Start >= host.Clock.Today && a.Start < host.Clock.Today.AddDays(1)) > 5);
        Assert.Contains(await db.Products.ToListAsync(), p => p.Kind == ProductKind.Backbar);
    }

    [Fact]
    public async Task Pin_login_and_lockout()
    {
        await using var host = await TestHost.CreateAsync();
        var auth = host.Auth();
        var tiles = await auth.GetLoginTilesAsync();
        var ava = tiles.First(t => t.Name.StartsWith("Ava"));

        Assert.True((await auth.LoginWithPinAsync(ava.StaffId, "1111")).Success);
        Assert.Equal("Ava", host.Session.CurrentStaff!.FirstName);

        for (var i = 0; i < AuthService.MaxFailedAttempts; i++)
            Assert.False((await auth.LoginWithPinAsync(ava.StaffId, "0000")).Success);
        var locked = await auth.LoginWithPinAsync(ava.StaffId, "1111");
        Assert.False(locked.Success);
        Assert.Contains("Too many attempts", locked.Error);
    }

    [Fact]
    public async Task Full_checkout_from_appointment_applies_every_side_effect()
    {
        await using var host = await TestHost.CreateAsync();
        await host.LoginAsAsync("Sofia");
        var checkout = host.Checkout();

        Guid apptId;
        Guid clientId;
        await using (var db = host.Factory.CreateConcrete())
        {
            var appt = await db.Appointments.Include(a => a.Items).ThenInclude(i => i.Service).ThenInclude(s => s!.ProductUsages)
                .Where(a => a.Start >= host.Clock.Today && a.Status == AppointmentStatus.InService && a.ClientId != null)
                .FirstAsync(a => a.Items.Any(i => i.Service!.ProductUsages.Count > 0));
            apptId = appt.Id;
            clientId = appt.ClientId!.Value;
        }

        var ticket = await checkout.OpenFromAppointmentAsync(apptId);
        Assert.NotEmpty(ticket.Lines);
        Assert.All(ticket.Lines, l => Assert.NotNull(l.StaffId));

        Product shampoo;
        decimal backbarBefore;
        Guid backbarId;
        int pointsBefore;
        await using (var db = host.Factory.CreateConcrete())
        {
            shampoo = await db.Products.FirstAsync(p => p.Sku == "AP-SH-300");
            var serviceId = ticket.Lines[0].ItemId;
            var usage = await db.ServiceProductUsages.FirstAsync(u => u.ServiceId == serviceId);
            backbarId = usage.ProductId;
            backbarBefore = (await db.Products.FirstAsync(p => p.Id == backbarId)).QuantityOnHand;
            pointsBefore = (await db.Clients.FirstAsync(c => c.Id == clientId)).LoyaltyPoints;
        }

        var stylist = new Staff { Id = ticket.Lines[0].StaffId!.Value, FirstName = ticket.Lines[0].StaffName };
        checkout.AddProduct(ticket, shampoo, stylist, 2);
        checkout.SetTip(ticket, checkout.TipFromPercent(ticket, 0.15m));
        Assert.True(ticket.TipTotal > 0);

        var due = ticket.Balance;
        await checkout.AddPaymentAsync(ticket, PaymentMethod.Card, Math.Round(due / 2, 2));
        await checkout.AddPaymentAsync(ticket, PaymentMethod.Cash, Math.Ceiling(ticket.Balance) + 20);
        Assert.Equal(TicketStatus.Paid, ticket.Status);

        var result = await checkout.SaveAsync(ticket);
        Assert.True(result.IsFullyPaid);
        Assert.True(result.ChangeDue > 0);
        Assert.True(result.PointsEarned > 0);

        await using var verify = host.Factory.CreateConcrete();
        Assert.Equal(shampoo.QuantityOnHand - 2, (await verify.Products.FirstAsync(p => p.Id == shampoo.Id)).QuantityOnHand);
        Assert.True((await verify.Products.FirstAsync(p => p.Id == backbarId)).QuantityOnHand < backbarBefore);
        Assert.True(await verify.CommissionEntries.AnyAsync(c => c.TicketId == ticket.Id));
        Assert.Equal(ticket.TipTotal, (await verify.TipAllocations.Where(t => t.TicketId == ticket.Id).ToListAsync()).Sum(t => t.Amount));
        Assert.Equal(pointsBefore + result.PointsEarned, (await verify.Clients.FirstAsync(c => c.Id == clientId)).LoyaltyPoints);
        Assert.Equal(AppointmentStatus.Completed, (await verify.Appointments.FirstAsync(a => a.Id == apptId)).Status);
        Assert.True(await verify.SyncOutbox.AnyAsync(o => o.EntityId == ticket.Id), "Ticket should be journaled for offline sync");
    }

    [Fact]
    public async Task Partial_payment_keeps_ticket_open_then_completes()
    {
        await using var host = await TestHost.CreateAsync();
        await host.LoginAsAsync("Sofia");
        var checkout = host.Checkout();
        Service svc;
        await using (var db = host.Factory.CreateConcrete()) svc = await db.Services.FirstAsync(s => s.Name == "Men's Cut & Style");

        var ticket = await checkout.NewTicketAsync(null);
        checkout.AddService(ticket, svc, null);
        await checkout.AddPaymentAsync(ticket, PaymentMethod.Card, 20);
        var first = await checkout.SaveAsync(ticket);
        Assert.False(first.IsFullyPaid);
        Assert.Contains(await checkout.GetOpenTicketsAsync(), t => t.Id == ticket.Id);

        var reopened = (await checkout.GetAsync(ticket.Id))!;
        Assert.Equal(TicketStatus.PartiallyPaid, reopened.Status);
        await checkout.AddPaymentAsync(reopened, PaymentMethod.Cash, reopened.Balance);
        var second = await checkout.SaveAsync(reopened);
        Assert.True(second.IsFullyPaid);
        Assert.Equal(2, (await checkout.GetAsync(ticket.Id))!.Payments.Count);
    }

    [Fact]
    public async Task Gift_card_sale_and_redemption()
    {
        await using var host = await TestHost.CreateAsync();
        await host.LoginAsAsync("Sofia");
        var checkout = host.Checkout();

        var sale = await checkout.NewTicketAsync(null);
        var line = checkout.AddGiftCardSale(sale, 80, "Ruby");
        await checkout.AddPaymentAsync(sale, PaymentMethod.Card, 80);
        await checkout.SaveAsync(sale);
        var code = line.Reference;

        Service svc;
        await using (var db = host.Factory.CreateConcrete()) svc = await db.Services.FirstAsync(s => s.Name == "Signature Cut & Finish");
        var t = await checkout.NewTicketAsync(null);
        checkout.AddService(t, svc, null);
        var gcPay = await checkout.AddPaymentAsync(t, PaymentMethod.GiftCard, 500, code);
        Assert.Equal(80m, gcPay.Amount);
        await checkout.AddPaymentAsync(t, PaymentMethod.Card, t.Balance);
        await checkout.SaveAsync(t);

        var card = await host.Marketing().GetGiftCardAsync(code);
        Assert.Equal(0m, card!.Balance);
        Assert.Equal(GiftCardStatus.Redeemed, card.Status);
        await Assert.ThrowsAsync<BusinessRuleException>(async () =>
        {
            var again = await checkout.NewTicketAsync(null);
            checkout.AddService(again, svc, null);
            await checkout.AddPaymentAsync(again, PaymentMethod.GiftCard, 10, code);
        });
    }

    [Fact]
    public async Task Package_redemption_uses_a_session()
    {
        await using var host = await TestHost.CreateAsync();
        await host.LoginAsAsync("Sofia");
        var checkout = host.Checkout();
        ClientPackage pkg;
        Service blowDry;
        await using (var db = host.Factory.CreateConcrete())
        {
            pkg = await db.ClientPackages.Include(p => p.Items).FirstAsync();
            blowDry = await db.Services.FirstAsync(s => s.Id == pkg.Items[0].ServiceId);
        }
        var used = pkg.Items[0].QuantityUsed;
        var ticket = await checkout.NewTicketAsync(pkg.ClientId);
        var line = checkout.AddService(ticket, blowDry, null);
        var wallet = await checkout.GetWalletAsync(pkg.ClientId);
        checkout.RedeemPackage(ticket, line, wallet.Packages[0].Items[0]);
        Assert.Equal(0m, ticket.Total);
        await checkout.SaveAsync(ticket);

        await using var verify = host.Factory.CreateConcrete();
        Assert.Equal(used + 1, (await verify.ClientPackageItems.FirstAsync(i => i.Id == pkg.Items[0].Id)).QuantityUsed);
    }

    [Fact]
    public async Task Void_reverses_stock_and_commission()
    {
        await using var host = await TestHost.CreateAsync();
        await host.LoginAsAsync("Ava");
        var checkout = host.Checkout();
        Product p;
        await using (var db = host.Factory.CreateConcrete()) p = await db.Products.FirstAsync(x => x.Sku == "NC-POM-85");
        var ticket = await checkout.NewTicketAsync(null);
        checkout.AddProduct(ticket, p, host.Session.CurrentStaff, 3);
        await checkout.AddPaymentAsync(ticket, PaymentMethod.Card, ticket.Balance);
        await checkout.SaveAsync(ticket);

        await checkout.VoidAsync(ticket.Id, "Client changed mind");
        await using var verify = host.Factory.CreateConcrete();
        Assert.Equal(p.QuantityOnHand, (await verify.Products.FirstAsync(x => x.Id == p.Id)).QuantityOnHand);
        Assert.All(await verify.CommissionEntries.Where(c => c.TicketId == ticket.Id).ToListAsync(), c => Assert.True(c.IsDeleted));
        Assert.Equal(TicketStatus.Refunded, (await verify.Tickets.FirstAsync(t => t.Id == ticket.Id)).Status);
    }

    [Fact]
    public async Task Stylist_cannot_discount_or_book_other_columns()
    {
        await using var host = await TestHost.CreateAsync();
        await host.LoginAsAsync("Mia");
        var checkout = host.Checkout();
        var t = await checkout.NewTicketAsync(null);
        Assert.Throws<PermissionDeniedException>(() => checkout.ApplyManualDiscount(t, DiscountType.Percentage, 0.5m, "friend"));

        Guid other, service;
        await using (var db = host.Factory.CreateConcrete())
        {
            other = (await db.Staff.FirstAsync(s => s.FirstName == "Jordan")).Id;
            service = (await db.Services.FirstAsync(s => s.Name == "Skin Fade")).Id;
        }
        var draft = new AppointmentDraft { GuestName = "Test", Start = host.Clock.Today.AddDays(2).AddHours(10), Items = { new AppointmentItemDraft { ServiceId = service, StaffId = other } } };
        await Assert.ThrowsAsync<BusinessRuleException>(() => host.Appointments().SaveAsync(draft));
    }

    [Fact]
    public async Task Booking_warns_on_double_booking_and_allows_processing_overlap()
    {
        await using var host = await TestHost.CreateAsync();
        await host.LoginAsAsync("Sofia");
        var appts = host.Appointments();
        Guid priya, colour, cut;
        await using (var db = host.Factory.CreateConcrete())
        {
            priya = (await db.Staff.FirstAsync(s => s.FirstName == "Priya")).Id;
            colour = (await db.Services.FirstAsync(s => s.Name == "Root Colour")).Id;
            cut = (await db.Services.FirstAsync(s => s.Name == "Signature Cut & Finish")).Id;
        }
        // Find a working day 20 days out with nothing booked for Priya.
        var day = host.Clock.Today.AddDays(20);
        while (day.DayOfWeek is DayOfWeek.Sunday or DayOfWeek.Tuesday) day = day.AddDays(1);
        var start = day.AddHours(10);

        var first = await appts.SaveAsync(new AppointmentDraft { GuestName = "Colour client", Start = start, Items = { new AppointmentItemDraft { ServiceId = colour, StaffId = priya } } });
        Assert.True(first.Saved);

        // During the colour's processing window (10:30–11:05) a 30-minute service fits.
        var during = new AppointmentDraft { GuestName = "Quick", Start = start.AddMinutes(30), Items = { new AppointmentItemDraft { ServiceId = cut, StaffId = priya, DurationMinutes = 30 } } };
        Assert.Empty(await appts.PreviewConflictsAsync(during));

        // At 10:00 it clashes.
        var clash = new AppointmentDraft { GuestName = "Clash", Start = start, Items = { new AppointmentItemDraft { ServiceId = cut, StaffId = priya } } };
        var result = await appts.SaveAsync(clash);
        Assert.False(result.Saved);
        Assert.Contains(result.Warnings, w => w.Kind == ConflictKind.DoubleBooked);

        clash.OverrideWarnings = true;
        Assert.True((await appts.SaveAsync(clash)).Saved);
    }

    [Fact]
    public async Task Recurring_and_status_flow()
    {
        await using var host = await TestHost.CreateAsync();
        await host.LoginAsAsync("Sofia");
        var appts = host.Appointments();
        Guid jordan, fade;
        await using (var db = host.Factory.CreateConcrete())
        {
            jordan = (await db.Staff.FirstAsync(s => s.FirstName == "Jordan")).Id;
            fade = (await db.Services.FirstAsync(s => s.Name == "Skin Fade")).Id;
        }
        var day = host.Clock.Today.AddDays(21);
        while (day.DayOfWeek != DayOfWeek.Friday) day = day.AddDays(1);
        var res = await appts.SaveAsync(new AppointmentDraft
        {
            GuestName = "Standing fade", Start = day.AddHours(18.25), RepeatEveryWeeks = 3, RepeatOccurrences = 4, OverrideWarnings = true,
            Items = { new AppointmentItemDraft { ServiceId = fade, StaffId = jordan } }
        });
        Assert.True(res.Saved);
        Assert.Equal(4, res.CreatedOccurrences);

        var id = res.Appointment!.Id;
        await appts.SetStatusAsync(id, AppointmentStatus.Confirmed);
        await appts.SetStatusAsync(id, AppointmentStatus.CheckedIn);
        await Assert.ThrowsAsync<BusinessRuleException>(() => appts.SetStatusAsync(id, AppointmentStatus.NoShow));
    }

    [Fact]
    public async Task Walk_in_and_waitlist_estimates()
    {
        await using var host = await TestHost.CreateAsync();
        await host.LoginAsAsync("Sofia");
        var rows = await host.Waitlist().GetTodayAsync();
        Assert.Equal(2, rows.Count);
        Assert.True(rows[0].EstimatedStart <= rows[1].EstimatedStart || rows[0].LikelyStaffId != rows[1].LikelyStaffId);

        var seat = await host.Waitlist().SeatAsync(rows[0].Entry.Id, null);
        Assert.True(seat.Saved);
        Assert.Equal(AppointmentSource.WalkIn, seat.Appointment!.Source);
    }

    [Fact]
    public async Task Grn_receives_stock_and_closes_po()
    {
        await using var host = await TestHost.CreateAsync();
        await host.LoginAsAsync("Marcus");
        var purchasing = host.Purchasing();
        var po = (await purchasing.GetPurchaseOrdersAsync(PurchaseOrderStatus.Sent)).First();
        var productId = po.Lines[0].ProductId;
        decimal before;
        await using (var db = host.Factory.CreateConcrete()) before = (await db.Products.FirstAsync(p => p.Id == productId)).QuantityOnHand;

        var grn = await purchasing.DraftGrnFromPurchaseOrderAsync(po.Id);
        grn.SupplierInvoiceNumber = "INV-1";
        await purchasing.PostGrnAsync(grn);

        await using var verify = host.Factory.CreateConcrete();
        var product = await verify.Products.FirstAsync(p => p.Id == productId);
        Assert.Equal(before + po.Lines[0].QuantityOrdered * product.ContainerSize, product.QuantityOnHand);
        Assert.Equal(PurchaseOrderStatus.Received, (await verify.PurchaseOrders.FirstAsync(p => p.Id == po.Id)).Status);
    }

    [Fact]
    public async Task Reorder_suggestions_become_purchase_orders()
    {
        await using var host = await TestHost.CreateAsync();
        await host.LoginAsAsync("Ava");
        var suggestions = await host.Inventory().GetReorderSuggestionsAsync();
        Assert.NotEmpty(suggestions);
        var pos = await host.Purchasing().CreateFromSuggestionsAsync(suggestions);
        Assert.NotEmpty(pos);
        Assert.All(pos, p => Assert.StartsWith("PO-", p.Number));
    }

    [Fact]
    public async Task Every_built_in_report_runs_and_exports()
    {
        await using var host = await TestHost.CreateAsync();
        await host.LoginAsAsync("Ava");
        var reports = host.Reports();
        var catalog = await reports.GetCatalogAsync();
        Assert.True(catalog.Count >= 15);
        var dir = Directory.CreateTempSubdirectory("aether-reports");
        foreach (var entry in catalog)
        {
            var def = ReportService.Clone(entry.Definition);
            def.DatePreset = DatePresets.Last90Days;
            var result = await reports.RunAsync(def);
            Assert.Equal(def.Columns.Count, result.Columns.Count);
        }

        var sales = await reports.RunAsync(ReportService.Clone(BuiltInReports.All.First(r => r.Name == "Sales by service")));
        Assert.NotEmpty(sales.Rows);
        var csv = Path.Combine(dir.FullName, "sales.csv");
        await new CsvReportExporter().ExportAsync(sales, csv);
        Assert.True(new FileInfo(csv).Length > 50);
        var xlsx = Path.Combine(dir.FullName, "sales.xlsx");
        await new ExcelReportExporter(host.Settings).ExportAsync(sales, xlsx);
        Assert.True(new FileInfo(xlsx).Length > 1000);
    }

    [Fact]
    public async Task Stylist_reports_are_limited_to_their_own_figures()
    {
        await using var host = await TestHost.CreateAsync();
        await host.LoginAsAsync("Jordan");
        var def = new ReportDefinition { DataSource = "sales", DatePreset = DatePresets.Last90Days, GroupBy = { "Staff" }, Columns = { new() { Field = "Staff" }, new() { Field = "NetSales" } } };
        var result = await host.Reports().RunAsync(def);
        Assert.Single(result.Rows);
        Assert.Equal("Jordan Blake", result.Rows[0][0]);
    }

    [Fact]
    public async Task Daily_close_reconciles_cash()
    {
        await using var host = await TestHost.CreateAsync();
        await host.LoginAsAsync("Marcus");
        var svc = host.DailyClose();
        var summary = await svc.PrepareAsync(host.Clock.Today.AddDays(-1));
        Assert.True(summary.TicketCount > 0);
        var expected = summary.ExpectedCash;
        var close = await svc.CloseAsync(summary, new Dictionary<decimal, int> { [1m] = (int)Math.Floor(expected) }, 0, "");
        Assert.Equal(Math.Floor(expected) - expected, close.Variance);
        await Assert.ThrowsAsync<BusinessRuleException>(() => svc.CloseAsync(summary, new Dictionary<decimal, int>(), 0, ""));
    }

    [Fact]
    public async Task Dashboard_and_performance()
    {
        await using var host = await TestHost.CreateAsync();
        var snap = await host.Dashboard().GetBusinessSnapshotAsync();
        Assert.True(snap.AppointmentsToday > 0);
        Assert.True(snap.MonthToDate > 0 || host.Clock.Today.Day == 1);
        await host.LoginAsAsync("Ava");
        var perf = await host.Staff().PreviewPayoutAsync(host.Session.CurrentStaff!.Id, host.Clock.Today.AddDays(-30), host.Clock.Today.AddDays(1));
        Assert.True(perf.Total > 0);
        Assert.NotEmpty(await host.Staff().GetPerformanceAsync(host.Clock.Today.AddDays(-30), host.Clock.Today.AddDays(1)));
    }

    [Fact]
    public async Task Client_profile_has_history_and_masks_contact_for_assistants()
    {
        await using var host = await TestHost.CreateAsync();
        await host.LoginAsAsync("Sofia");
        var clients = await host.Clients().SearchAsync("oliv hugh");
        var olivia = Assert.Single(clients);
        var profile = await host.Clients().GetProfileAsync(olivia.Id);
        Assert.NotNull(profile);
        Assert.NotEmpty(profile!.History);
        Assert.DoesNotContain('•', profile.Client.Phone);
        Assert.NotEmpty(profile.Household);

        await host.LoginAsAsync("Leo");
        var masked = await host.Clients().GetProfileAsync(olivia.Id);
        Assert.Contains('•', masked!.Client.Phone);
    }

    [Fact]
    public async Task Receipt_renders_with_template_tokens()
    {
        await using var host = await TestHost.CreateAsync();
        await using var db = host.Factory.CreateConcrete();
        var t = await db.Tickets.Include(x => x.Lines).Include(x => x.Payments).Include(x => x.Client).FirstAsync(x => x.TipTotal > 0 && x.ClientId != null);
        var text = ReceiptRenderer.RenderText(new ReceiptContext(t, host.Settings.Current, await db.Branches.FirstAsync(), t.Client, "Sofia"));
        Assert.Contains(host.Settings.Current.BusinessName, text);
        Assert.Contains(t.Number, text);
        Assert.Contains("Gratuity", text);
        Assert.Contains($"Thank you, {t.Client!.FirstName}!", text);
        Assert.All(text.Split('\n').Where(l => l.Length > 0), l => Assert.True(l.TrimEnd('\r').Length <= host.Settings.Current.ReceiptWidthChars));
    }

    [Fact]
    public async Task Sync_applies_remote_changes_last_writer_wins()
    {
        await using var host = await TestHost.CreateAsync(seed: false);
        await using var db = host.Factory.CreateConcrete();
        var client = new Client { FirstName = "Remote", LastName = "Client", Version = 3 };
        var payload = System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["Id"] = client.Id, ["FirstName"] = "Remote", ["LastName"] = "Client", ["Version"] = 3L, ["Phone"] = "", ["Email"] = "",
            ["CreatedAtUtc"] = DateTime.UtcNow, ["UpdatedAtUtc"] = DateTime.UtcNow
        });
        var applied = await SyncService.ApplyChangesAsync(db, new[]
        {
            new SyncChange("Client", client.Id, SyncOperation.Upsert, payload, 3, DateTime.UtcNow, "HQ")
        }, default);
        Assert.Equal(1, applied);

        // An older version from another till must not overwrite the newer local row.
        var stale = payload.Replace("\"Remote\"", "\"Stale\"");
        await SyncService.ApplyChangesAsync(db, new[] { new SyncChange("Client", client.Id, SyncOperation.Upsert, stale, 1, DateTime.UtcNow.AddMinutes(-5), "Till-2") }, default);
        await using var verify = host.Factory.CreateConcrete();
        Assert.Equal("Remote", (await verify.Clients.FirstAsync(c => c.Id == client.Id)).FirstName);
    }
}
