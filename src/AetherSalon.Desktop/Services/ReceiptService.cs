using System.IO;
using System.Printing;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using AetherSalon.Application.Abstractions;
using AetherSalon.Application.Services;
using AetherSalon.Application.Settings;
using AetherSalon.Infrastructure.Export;
using Microsoft.EntityFrameworkCore;
using Microsoft.Win32;

namespace AetherSalon.Desktop.Services;

/// <summary>Thermal receipt printing, A4 PDF invoices and WhatsApp sharing for a closed ticket.</summary>
public sealed class ReceiptService
{
    private readonly IAppDbContextFactory _factory;
    private readonly ISettingsService _settings;
    private readonly InvoicePdfGenerator _pdf;
    private readonly ToastService _toasts;

    public ReceiptService(IAppDbContextFactory factory, ISettingsService settings, InvoicePdfGenerator pdf, ToastService toasts)
    {
        _factory = factory;
        _settings = settings;
        _pdf = pdf;
        _toasts = toasts;
    }

    public async Task<ReceiptContext?> BuildContextAsync(Guid ticketId)
    {
        await using var db = _factory.Create();
        var t = await db.Tickets.AsNoTracking().Include(x => x.Client).Include(x => x.Lines).Include(x => x.Payments)
            .AsSplitQuery().FirstOrDefaultAsync(x => x.Id == ticketId);
        if (t is null) return null;
        t.Lines = t.Lines.OrderBy(l => l.SortOrder).ToList();
        var branch = await db.Branches.AsNoTracking().FirstOrDefaultAsync(b => b.Id == t.BranchId) ?? await db.Branches.AsNoTracking().FirstOrDefaultAsync();
        var cashier = await db.Staff.AsNoTracking().FirstOrDefaultAsync(s => s.Id == t.CashierId);
        return new ReceiptContext(t, _settings.Current, branch, t.Client, cashier?.FullName ?? "");
    }

    public async Task<string> RenderTextAsync(Guid ticketId)
    {
        var ctx = await BuildContextAsync(ticketId);
        return ctx is null ? "" : ReceiptRenderer.RenderText(ctx);
    }

    public async Task PrintAsync(Guid ticketId)
    {
        var text = await RenderTextAsync(ticketId);
        if (text.Length == 0) return;

        var dialog = new PrintDialog();
        var printerName = _settings.Current.PrinterName;
        var silent = false;
        if (!string.IsNullOrWhiteSpace(printerName))
        {
            try
            {
                dialog.PrintQueue = new LocalPrintServer().GetPrintQueue(printerName);
                silent = true;
            }
            catch { /* fall back to the dialog */ }
        }
        if (!silent && dialog.ShowDialog() != true) return;

        var doc = new FlowDocument(new Paragraph(new Run(text)))
        {
            FontFamily = new FontFamily("Consolas"),
            FontSize = 11,
            PagePadding = new Thickness(8),
            ColumnWidth = double.PositiveInfinity,
            PageWidth = Math.Min(dialog.PrintableAreaWidth, 300)
        };
        dialog.PrintDocument(((IDocumentPaginatorSource)doc).DocumentPaginator, "AetherSalon receipt");
        _toasts.Success("Receipt sent to printer");
    }

    public async Task SavePdfAsync(Guid ticketId)
    {
        var ctx = await BuildContextAsync(ticketId);
        if (ctx is null) return;
        var dlg = new SaveFileDialog { Filter = "PDF document (*.pdf)|*.pdf", FileName = $"Invoice-{ctx.Ticket.Number}.pdf" };
        if (dlg.ShowDialog() != true) return;
        var bytes = await Task.Run(() => _pdf.Generate(ctx));
        await File.WriteAllBytesAsync(dlg.FileName, bytes);
        _toasts.Success("Invoice saved");
        Formatting.OpenExternal(dlg.FileName);
    }

    public async Task ShareWhatsAppAsync(Guid ticketId)
    {
        var ctx = await BuildContextAsync(ticketId);
        if (ctx is null) return;
        var phone = ctx.Client?.Phone ?? "";
        if (string.IsNullOrWhiteSpace(phone)) { _toasts.Warning("This client has no phone number on file"); return; }
        var tokens = ReceiptRenderer.Tokens(ctx);
        var message = TemplateRenderer.Render(_settings.Current.ReceiptShareTemplate, tokens) + "\n\n" + ReceiptRenderer.RenderText(ctx);
        Formatting.OpenExternal(NotificationService.WhatsAppLink(phone, message));
    }
}
