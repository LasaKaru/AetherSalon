using System.Globalization;
using System.Text;
using AetherSalon.Application.Reporting;
using AetherSalon.Application.Services;
using AetherSalon.Application.Settings;
using ClosedXML.Excel;
using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;

namespace AetherSalon.Infrastructure.Export;

public interface IReportExporter
{
    string Format { get; }
    string Extension { get; }
    string FileFilter { get; }
    Task ExportAsync(ReportResult result, string path, CancellationToken ct = default);
}

public sealed class CsvReportExporter : IReportExporter
{
    public string Format => "CSV";
    public string Extension => ".csv";
    public string FileFilter => "CSV file (*.csv)|*.csv";

    public Task ExportAsync(ReportResult r, string path, CancellationToken ct = default)
    {
        var sb = new StringBuilder();
        sb.AppendLine(string.Join(",", r.Columns.Select(c => Escape(c.Label))));
        foreach (var row in r.Rows) sb.AppendLine(string.Join(",", row.Select(v => Escape(ReportEngine.Format(v)))));
        sb.AppendLine(string.Join(",", r.Totals.Select(v => Escape(ReportEngine.Format(v)))));
        return File.WriteAllTextAsync(path, sb.ToString(), new UTF8Encoding(true), ct);
    }

    private static string Escape(string s) => s.IndexOfAny(new[] { ',', '"', '\n', '\r' }) >= 0 ? $"\"{s.Replace("\"", "\"\"")}\"" : s;
}

public sealed class ExcelReportExporter : IReportExporter
{
    private readonly ISettingsService _settings;
    public ExcelReportExporter(ISettingsService settings) => _settings = settings;

    public string Format => "Excel";
    public string Extension => ".xlsx";
    public string FileFilter => "Excel workbook (*.xlsx)|*.xlsx";

    public Task ExportAsync(ReportResult r, string path, CancellationToken ct = default)
    {
        using var wb = new XLWorkbook();
        var ws = wb.Worksheets.Add(SafeSheetName(r.Title));
        ws.Cell(1, 1).Value = r.Title;
        ws.Cell(1, 1).Style.Font.SetBold().Font.SetFontSize(16);
        ws.Cell(2, 1).Value = $"{_settings.Current.BusinessName} · {r.From:d MMM yyyy} – {r.To.AddDays(-1):d MMM yyyy}";
        ws.Cell(2, 1).Style.Font.SetFontColor(XLColor.Gray);

        const int headerRow = 4;
        for (var c = 0; c < r.Columns.Count; c++)
        {
            var cell = ws.Cell(headerRow, c + 1);
            cell.Value = r.Columns[c].Label;
            cell.Style.Font.SetBold().Fill.SetBackgroundColor(XLColor.FromHtml(_settings.Current.BrandColor)).Font.SetFontColor(XLColor.White);
        }

        var rowIndex = headerRow + 1;
        foreach (var row in r.Rows.Append(r.Totals))
        {
            for (var c = 0; c < r.Columns.Count; c++)
            {
                var cell = ws.Cell(rowIndex, c + 1);
                SetValue(cell, row[c]);
                cell.Style.NumberFormat.Format = r.Columns[c].Type switch
                {
                    FieldType.Money => "#,##0.00",
                    FieldType.Number => "#,##0.##",
                    FieldType.Percent => "0.0",
                    FieldType.Date => "yyyy-mm-dd",
                    _ => cell.Style.NumberFormat.Format
                };
            }
            rowIndex++;
        }
        ws.Row(rowIndex - 1).Style.Font.SetBold();
        ws.Range(headerRow, 1, rowIndex - 1, Math.Max(1, r.Columns.Count)).SetAutoFilter();
        ws.SheetView.FreezeRows(headerRow);
        ws.Columns().AdjustToContents();
        wb.SaveAs(path);
        return Task.CompletedTask;
    }

    private static void SetValue(IXLCell cell, object? v)
    {
        switch (v)
        {
            case null: cell.Value = Blank.Value; break;
            case decimal d: cell.Value = d; break;
            case int i: cell.Value = i; break;
            case long l: cell.Value = l; break;
            case double db: cell.Value = db; break;
            case DateTime dt: cell.Value = dt; break;
            default: cell.Value = v.ToString(); break;
        }
    }

    private static string SafeSheetName(string s)
    {
        var clean = new string(s.Where(ch => !"[]:*?/\\".Contains(ch)).ToArray());
        return clean.Length > 31 ? clean[..31] : string.IsNullOrWhiteSpace(clean) ? "Report" : clean;
    }
}

public sealed class PdfReportExporter : IReportExporter
{
    private readonly ISettingsService _settings;

    static PdfReportExporter() => QuestPDF.Settings.License = LicenseType.Community;

    public PdfReportExporter(ISettingsService settings) => _settings = settings;

    public string Format => "PDF";
    public string Extension => ".pdf";
    public string FileFilter => "PDF document (*.pdf)|*.pdf";

    public Task ExportAsync(ReportResult r, string path, CancellationToken ct = default)
    {
        var s = _settings.Current;
        var brand = s.BrandColor;
        Document.Create(doc => doc.Page(page =>
        {
            page.Size(r.Columns.Count > 6 ? PageSizes.A4.Landscape() : PageSizes.A4);
            page.Margin(28);
            page.DefaultTextStyle(t => t.FontSize(9));
            page.Header().Column(col =>
            {
                col.Item().Text(s.BusinessName).FontSize(10).FontColor(brand).SemiBold();
                col.Item().Text(r.Title).FontSize(18).Bold();
                col.Item().Text($"{r.From:d MMM yyyy} – {r.To.AddDays(-1):d MMM yyyy} · {r.Rows.Count} rows").FontColor(Colors.Grey.Darken1);
                col.Item().PaddingBottom(8);
            });
            page.Content().Table(table =>
            {
                table.ColumnsDefinition(cols => { foreach (var _ in r.Columns) cols.RelativeColumn(); });
                table.Header(h =>
                {
                    foreach (var c in r.Columns)
                        h.Cell().Background(brand).Padding(4).AlignLeft().Text(c.Label).FontColor(Colors.White).SemiBold();
                });
                var odd = false;
                foreach (var row in r.Rows)
                {
                    odd = !odd;
                    for (var i = 0; i < r.Columns.Count; i++)
                    {
                        var cell = table.Cell().Background(odd ? Colors.Grey.Lighten5 : Colors.White).Padding(4);
                        var text = Display(row[i], r.Columns[i].Type, s);
                        if (r.Columns[i].IsNumeric) cell.AlignRight().Text(text); else cell.Text(text);
                    }
                }
                for (var i = 0; i < r.Columns.Count; i++)
                {
                    var cell = table.Cell().BorderTop(1).BorderColor(Colors.Grey.Medium).Padding(4);
                    var text = Display(r.Totals[i], r.Columns[i].Type, s);
                    if (r.Columns[i].IsNumeric) cell.AlignRight().Text(text).Bold(); else cell.Text(text).Bold();
                }
            });
            page.Footer().AlignCenter().Text(t =>
            {
                t.Span("Generated by AetherSalon · ").FontColor(Colors.Grey.Medium);
                t.CurrentPageNumber();
                t.Span(" / ");
                t.TotalPages();
            });
        })).GeneratePdf(path);
        return Task.CompletedTask;
    }

    public static string Display(object? v, FieldType type, BusinessSettings s) => v switch
    {
        null => "",
        string str => str,
        _ when type == FieldType.Money && ReportEngine.ToDecimal(v) is { } m => s.FormatMoney(m),
        _ when type == FieldType.Percent && ReportEngine.ToDecimal(v) is { } p => $"{p:0.0}%",
        DateTime d => d.ToString("d MMM yyyy", CultureInfo.CurrentCulture),
        decimal d => d.ToString("#,##0.##", CultureInfo.CurrentCulture),
        _ => v.ToString() ?? ""
    };
}

/// <summary>A4 invoice PDF for a ticket (email / WhatsApp share).</summary>
public sealed class InvoicePdfGenerator
{
    static InvoicePdfGenerator() => QuestPDF.Settings.License = LicenseType.Community;

    public byte[] Generate(ReceiptContext ctx)
    {
        var s = ctx.Settings;
        var t = ctx.Ticket;
        return Document.Create(doc => doc.Page(page =>
        {
            page.Size(PageSizes.A4);
            page.Margin(40);
            page.DefaultTextStyle(x => x.FontSize(10));
            page.Header().Row(row =>
            {
                row.RelativeItem().Column(c =>
                {
                    c.Item().Text(s.BusinessName).FontSize(22).Bold().FontColor(s.BrandColor);
                    c.Item().Text(s.Tagline).FontColor(Colors.Grey.Darken1);
                    if (ctx.Branch is not null)
                    {
                        c.Item().Text(ctx.Branch.Address);
                        c.Item().Text(ctx.Branch.Phone);
                        if (!string.IsNullOrEmpty(ctx.Branch.TaxNumber)) c.Item().Text($"Tax no. {ctx.Branch.TaxNumber}");
                    }
                });
                row.ConstantItem(180).AlignRight().Column(c =>
                {
                    c.Item().Text("INVOICE").FontSize(18).SemiBold();
                    c.Item().Text($"No. {t.Number}");
                    c.Item().Text($"{(t.ClosedAt ?? t.OpenedAt):d MMM yyyy HH:mm}");
                    if (ctx.Client is not null) c.Item().PaddingTop(6).Text($"Billed to: {ctx.Client.FullName}").SemiBold();
                });
            });
            page.Content().PaddingTop(24).Column(col =>
            {
                col.Item().Table(table =>
                {
                    table.ColumnsDefinition(c => { c.RelativeColumn(5); c.RelativeColumn(2); c.RelativeColumn(1); c.RelativeColumn(2); c.RelativeColumn(2); });
                    table.Header(h =>
                    {
                        foreach (var head in new[] { "Item", "Staff", "Qty", "Price", "Amount" })
                            h.Cell().BorderBottom(1).BorderColor(s.BrandColor).PaddingVertical(4).Text(head).SemiBold();
                    });
                    foreach (var l in t.Lines.OrderBy(l => l.SortOrder))
                    {
                        table.Cell().PaddingVertical(3).Text(l.Description + (string.IsNullOrEmpty(l.DiscountReason) ? "" : $"  ({l.DiscountReason})"));
                        table.Cell().PaddingVertical(3).Text(l.StaffName);
                        table.Cell().PaddingVertical(3).Text($"{l.Quantity:0.##}");
                        table.Cell().PaddingVertical(3).AlignRight().Text(s.FormatMoney(l.UnitPrice));
                        table.Cell().PaddingVertical(3).AlignRight().Text(s.FormatMoney(l.LineTotal));
                    }
                });
                col.Item().PaddingTop(12).AlignRight().Width(240).Column(c =>
                {
                    void Line(string a, string b, bool bold = false)
                    {
                        c.Item().Row(r =>
                        {
                            var left = r.RelativeItem().Text(a);
                            var right = r.RelativeItem().AlignRight().Text(b);
                            if (bold) { left.Bold(); right.Bold(); }
                        });
                    }
                    Line("Subtotal", s.FormatMoney(t.Subtotal));
                    if (t.DiscountTotal > 0) Line("Discounts", "-" + s.FormatMoney(t.DiscountTotal));
                    Line(s.TaxLabel, s.FormatMoney(t.TaxTotal));
                    if (t.TipTotal > 0) Line("Gratuity", s.FormatMoney(t.TipTotal));
                    Line("Total", s.FormatMoney(t.Total), true);
                    foreach (var p in t.Payments.Where(p => !p.IsVoided)) Line($"Paid · {p.Method}", s.FormatMoney(p.Amount));
                    if (t.Balance > 0) Line("Balance due", s.FormatMoney(t.Balance), true);
                });
            });
            page.Footer().AlignCenter().Text(TemplateRenderer.Render(s.ReceiptFooter, ReceiptRenderer.Tokens(ctx)).Replace('\n', ' ')).FontColor(Colors.Grey.Darken1);
        })).GeneratePdf();
    }
}
