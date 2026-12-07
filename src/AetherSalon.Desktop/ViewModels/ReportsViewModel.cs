using System.Collections.ObjectModel;
using System.Data;
using System.IO;
using AetherSalon.Application.Reporting;
using AetherSalon.Desktop.Controls;
using AetherSalon.Desktop.Services;
using AetherSalon.Domain.Security;
using AetherSalon.Infrastructure.Export;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;

namespace AetherSalon.Desktop.ViewModels;

public sealed record TotalCell(string Label, string Value);

/// <summary>Report catalogue, runner (grid + chart + totals), visual builder, saving and export.</summary>
public sealed partial class ReportsViewModel : PageViewModel
{
    private readonly ReportService _reports;
    private readonly IReadOnlyList<IReportExporter> _exporters;
    private List<ReportCatalogEntry> _catalog = new();
    private ReportResult? _result;

    public ReportsViewModel(UiContext ui, ReportService reports, IEnumerable<IReportExporter> exporters) : base(ui)
    {
        _reports = reports;
        _exporters = exporters.ToList();
        Builder = new ReportBuilderViewModel(reports);
    }

    public override string Title => "Reports";
    public override string Subtitle => Selected?.Name ?? "Pick a report";

    public ObservableCollection<ReportCatalogEntry> Catalog { get; } = new();
    public ObservableCollection<ChartPoint> Chart { get; } = new();
    public ObservableCollection<TotalCell> Totals { get; } = new();
    public IReadOnlyList<string> Presets { get; } = DatePresets.All;
    public IReadOnlyList<string> ExportFormats => _exporters.Select(e => e.Format).ToList();
    public ReportBuilderViewModel Builder { get; }

    [ObservableProperty] private string _search = "";
    [ObservableProperty] private ReportCatalogEntry? _selected;
    [ObservableProperty] private string _preset = DatePresets.ThisMonth;
    [ObservableProperty] private DateTime _from = DateTime.Today.AddDays(-30);
    [ObservableProperty] private DateTime _to = DateTime.Today;
    [ObservableProperty] private DataView? _table;
    [ObservableProperty] private bool _showBuilder;
    [ObservableProperty] private bool _isRunning;
    [ObservableProperty] private string _resultSummary = "";

    public IReadOnlyList<ReportField> ResultColumns => _result?.Columns ?? Array.Empty<ReportField>();
    public bool HasResult => _result is not null;
    public bool HasChart => Chart.Count > 0;
    public bool IsCustomRange => Preset == DatePresets.Custom;
    public bool CanExport => Can(Permissions.ReportsExport);
    public bool CanDelete => Selected is { IsBuiltIn: false };
    public string ScopeNote => Can(Permissions.ReportsViewAll) ? "" : "Showing your own numbers only.";

    protected override async Task LoadAsync()
    {
        _catalog = await _reports.GetCatalogAsync();
        ApplySearch();
        if (Selected is null && Catalog.Count > 0) Selected = Catalog[0];
    }

    partial void OnSearchChanged(string value) => ApplySearch();
    partial void OnSelectedChanged(ReportCatalogEntry? value)
    {
        OnPropertyChanged(nameof(Subtitle));
        OnPropertyChanged(nameof(CanDelete));
        if (value is null) return;
        var def = ReportService.Clone(value.Definition);
        _preset = def.DatePreset;
        OnPropertyChanged(nameof(Preset));
        OnPropertyChanged(nameof(IsCustomRange));
        if (def.From is { } f) _from = f;
        if (def.To is { } t) _to = t;
        Builder.Load(def);
        _ = RunCurrentAsync();
    }

    partial void OnPresetChanged(string value)
    {
        OnPropertyChanged(nameof(IsCustomRange));
        if (value != DatePresets.Custom) _ = RunCurrentAsync();
    }

    private void ApplySearch()
    {
        var keep = Selected;
        Catalog.Clear();
        foreach (var e in _catalog.Where(e => Search.Length == 0 || e.Name.Contains(Search, StringComparison.OrdinalIgnoreCase)
                                                || e.Category.Contains(Search, StringComparison.OrdinalIgnoreCase) || e.Description.Contains(Search, StringComparison.OrdinalIgnoreCase))
                     .OrderBy(e => e.IsBuiltIn ? 0 : 1).ThenBy(e => e.Category).ThenBy(e => e.Name))
            Catalog.Add(e);
        if (keep is not null && Catalog.Contains(keep)) { _selected = keep; OnPropertyChanged(nameof(Selected)); }
    }

    [RelayCommand] private Task Run() => RunCurrentAsync();

    private async Task RunCurrentAsync()
    {
        var def = Builder.ToDefinition();
        def.DatePreset = Preset;
        def.From = IsCustomRange ? From : null;
        def.To = IsCustomRange ? To : null;
        IsRunning = true;
        await RunAsync(async () =>
        {
            _result = await _reports.RunAsync(def);
            BuildTable(_result, def);
        });
        IsRunning = false;
    }

    private void BuildTable(ReportResult r, ReportDefinition def)
    {
        var dt = new DataTable();
        for (var i = 0; i < r.Columns.Count; i++)
        {
            var type = r.Columns[i].Type switch
            {
                FieldType.Integer => typeof(long),
                FieldType.Number or FieldType.Money or FieldType.Percent => typeof(decimal),
                FieldType.Date or FieldType.DateTime => typeof(DateTime),
                _ => typeof(string)
            };
            dt.Columns.Add("c" + i, type);
        }
        foreach (var row in r.Rows)
        {
            var values = new object[r.Columns.Count];
            for (var i = 0; i < values.Length; i++)
            {
                var v = i < row.Length ? row[i] : null;
                var target = dt.Columns[i].DataType;
                try { values[i] = v is null ? DBNull.Value : target == typeof(string) ? v.ToString()! : Convert.ChangeType(v, target); }
                catch { values[i] = DBNull.Value; }
            }
            dt.Rows.Add(values);
        }
        OnPropertyChanged(nameof(ResultColumns));
        Table = dt.DefaultView;

        Totals.Clear();
        for (var i = 0; i < r.Columns.Count && i < r.Totals.Length; i++)
            if (r.Totals[i] is { } t && r.Columns[i].IsNumeric)
                Totals.Add(new TotalCell(r.Columns[i].Label, PdfReportExporter.Display(t, r.Columns[i].Type, Ui.Settings.Current)));

        Chart.Clear();
        if (!string.Equals(def.Chart, "None", StringComparison.OrdinalIgnoreCase))
        {
            var axis = r.Columns.ToList().FindIndex(c => !c.IsNumeric);
            var value = r.Columns.ToList().FindIndex(c => c.IsNumeric);
            if (axis >= 0 && value >= 0 && r.Rows.Count is > 1 and <= 400)
            {
                var points = r.Rows.Take(24).Select(row => (Label: row[axis]?.ToString() ?? "", Value: ReportEngine.ToDecimal(row[value]) ?? 0)).ToList();
                var max = points.Count == 0 ? 0 : points.Max(p => p.Value);
                foreach (var p in points)
                    Chart.Add(new ChartPoint(p.Label.Length > 14 ? p.Label[..13] + "…" : p.Label, (double)p.Value,
                        PdfReportExporter.Display(p.Value, r.Columns[value].Type, Ui.Settings.Current), p.Value == max));
            }
        }
        OnPropertyChanged(nameof(HasChart));
        OnPropertyChanged(nameof(HasResult));
        ResultSummary = $"{r.Rows.Count:#,0} rows from {r.SourceRowCount:#,0} records · {r.From:d MMM yyyy} – {r.To.AddDays(-1):d MMM yyyy}";
    }

    [RelayCommand] private void ToggleBuilder() => ShowBuilder = !ShowBuilder;

    [RelayCommand]
    private async Task NewReport()
    {
        var def = new ReportDefinition { Name = "New report", DataSource = _reports.DataSources.FirstOrDefault()?.Key ?? "sales" };
        var src = _reports.DataSources.FirstOrDefault(s => s.Key == def.DataSource);
        if (src is not null)
        {
            var text = src.Fields.FirstOrDefault(f => !f.IsNumeric);
            var num = src.Fields.FirstOrDefault(f => f.IsNumeric);
            if (text is not null) { def.Columns.Add(new ReportColumn { Field = text.Key }); def.GroupBy.Add(text.Key); }
            if (num is not null) def.Columns.Add(new ReportColumn { Field = num.Key, Aggregate = AggregateFunction.Sum });
        }
        _selected = null;
        OnPropertyChanged(nameof(Selected));
        Builder.Load(def);
        ShowBuilder = true;
        await RunCurrentAsync();
    }

    [RelayCommand]
    private async Task Save()
    {
        var def = Builder.ToDefinition();
        def.DatePreset = Preset;
        def.From = IsCustomRange ? From : null;
        def.To = IsCustomRange ? To : null;
        Guid? id = Selected is { IsBuiltIn: false, Id: { } existing } ? existing : null;
        if (id is null)
        {
            var name = await Ui.Dialogs.PromptAsync("Save report", "Name your report — it will appear under “My reports”.", Selected?.IsBuiltIn == true ? def.Name + " (custom)" : def.Name, "Report name");
            if (string.IsNullOrWhiteSpace(name)) return;
            def.Name = name.Trim();
            if (def.Category is "" or "Custom" || Selected?.IsBuiltIn == true) def.Category = "My reports";
        }
        await RunAsync(async () =>
        {
            var savedId = await _reports.SaveAsync(id, def);
            _catalog = await _reports.GetCatalogAsync();
            ApplySearch();
            _selected = Catalog.FirstOrDefault(c => c.Id == savedId);
            OnPropertyChanged(nameof(Selected));
            OnPropertyChanged(nameof(CanDelete));
            OnPropertyChanged(nameof(Subtitle));
        }, "Report saved");
    }

    [RelayCommand]
    private async Task Delete()
    {
        if (Selected is not { IsBuiltIn: false, Id: { } id } entry) return;
        if (!await Ui.Dialogs.ConfirmAsync("Delete report", $"Delete “{entry.Name}”?", "Delete", danger: true)) return;
        await RunAsync(async () =>
        {
            await _reports.DeleteAsync(id);
            Selected = null;
            await LoadAsync();
        }, "Report deleted");
    }

    [RelayCommand]
    private async Task Export(string? format)
    {
        if (!CanExport) { Ui.Toasts.Warning("You don't have permission to export reports."); return; }
        if (_result is null) { Ui.Toasts.Warning("Run the report first."); return; }
        var exporter = _exporters.FirstOrDefault(e => string.Equals(e.Format, format, StringComparison.OrdinalIgnoreCase)) ?? _exporters.FirstOrDefault();
        if (exporter is null) return;
        var safe = string.Concat(_result.Title.Split(Path.GetInvalidFileNameChars()));
        var dlg = new SaveFileDialog
        {
            Title = "Export report", Filter = exporter.FileFilter, FileName = $"{safe} {_result.From:yyyy-MM-dd}{exporter.Extension}",
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)
        };
        if (dlg.ShowDialog() != true) return;
        await RunAsync(async () =>
        {
            await exporter.ExportAsync(_result, dlg.FileName);
            Ui.Log.LogInformation("Exported {Report} to {Format}", _result.Title, exporter.Format);
            Formatting.OpenExternal(dlg.FileName);
        }, $"Exported to {exporter.Format}");
    }
}

/// <summary>Editable column in the builder.</summary>
public sealed partial class BuilderColumn : ObservableObject
{
    [ObservableProperty] private ReportField? _field;
    [ObservableProperty] private AggregateFunction _aggregate;
    [ObservableProperty] private string _label = "";
}

public sealed partial class BuilderFilter : ObservableObject
{
    [ObservableProperty] private ReportField? _field;
    [ObservableProperty] private FilterOperator _operator;
    [ObservableProperty] private string _value = "";
}

public sealed partial class BuilderGroup : ObservableObject
{
    [ObservableProperty] private ReportField? _field;
}

/// <summary>Visual report builder: data source, columns + aggregates, grouping, filters, sort, top-N and chart.</summary>
public sealed partial class ReportBuilderViewModel : ObservableObject
{
    private readonly ReportService _reports;

    public ReportBuilderViewModel(ReportService reports)
    {
        _reports = reports;
        Sources = reports.DataSources;
    }

    public IReadOnlyList<IReportDataSource> Sources { get; }
    public Array Aggregates { get; } = Enum.GetValues(typeof(AggregateFunction));
    public Array Operators { get; } = Enum.GetValues(typeof(FilterOperator));
    public IReadOnlyList<string> Charts { get; } = new[] { "Bar", "Line", "None" };
    public IReadOnlyList<ReportField> Fields => Source?.Fields ?? Array.Empty<ReportField>();

    public ObservableCollection<BuilderColumn> Columns { get; } = new();
    public ObservableCollection<BuilderFilter> Filters { get; } = new();
    public ObservableCollection<BuilderGroup> Groups { get; } = new();

    [ObservableProperty] private string _name = "";
    [ObservableProperty] private string _description = "";
    [ObservableProperty] private string _category = "Custom";
    [ObservableProperty] private IReportDataSource? _source;
    [ObservableProperty] private ReportField? _sortBy;
    [ObservableProperty] private bool _sortDescending = true;
    [ObservableProperty] private string _top = "";
    [ObservableProperty] private string _chart = "Bar";

    private bool _loading;

    partial void OnSourceChanged(IReportDataSource? value)
    {
        OnPropertyChanged(nameof(Fields));
        if (_loading || value is null) return;
        Columns.Clear(); Filters.Clear(); Groups.Clear();
        var text = value.Fields.FirstOrDefault(f => !f.IsNumeric);
        var num = value.Fields.FirstOrDefault(f => f.IsNumeric);
        if (text is not null) { Columns.Add(new BuilderColumn { Field = text }); Groups.Add(new BuilderGroup { Field = text }); }
        if (num is not null) Columns.Add(new BuilderColumn { Field = num, Aggregate = num.DefaultAggregate == AggregateFunction.None ? AggregateFunction.Sum : num.DefaultAggregate });
        SortBy = num;
    }

    public void Load(ReportDefinition def)
    {
        _loading = true;
        Name = def.Name; Description = def.Description; Category = def.Category;
        Source = Sources.FirstOrDefault(s => s.Key == def.DataSource) ?? Sources.FirstOrDefault();
        var fields = Fields;
        ReportField? F(string? key) => fields.FirstOrDefault(f => string.Equals(f.Key, key, StringComparison.OrdinalIgnoreCase));
        Columns.Clear();
        foreach (var c in def.Columns) Columns.Add(new BuilderColumn { Field = F(c.Field), Aggregate = c.Aggregate, Label = c.Label ?? "" });
        Filters.Clear();
        foreach (var f in def.Filters) Filters.Add(new BuilderFilter { Field = F(f.Field), Operator = f.Operator, Value = f.Value });
        Groups.Clear();
        foreach (var g in def.GroupBy) Groups.Add(new BuilderGroup { Field = F(g) });
        SortBy = F(def.SortBy);
        SortDescending = def.SortDescending;
        Top = def.Top?.ToString() ?? "";
        Chart = def.Chart;
        _loading = false;
    }

    public ReportDefinition ToDefinition() => new()
    {
        Name = string.IsNullOrWhiteSpace(Name) ? "Report" : Name.Trim(),
        Description = Description, Category = Category, DataSource = Source?.Key ?? "sales",
        Columns = Columns.Where(c => c.Field is not null).Select(c => new ReportColumn { Field = c.Field!.Key, Aggregate = c.Aggregate, Label = string.IsNullOrWhiteSpace(c.Label) ? null : c.Label.Trim() }).ToList(),
        Filters = Filters.Where(f => f.Field is not null).Select(f => new ReportFilter { Field = f.Field!.Key, Operator = f.Operator, Value = f.Value }).ToList(),
        GroupBy = Groups.Where(g => g.Field is not null).Select(g => g.Field!.Key).Distinct().ToList(),
        SortBy = SortBy?.Key, SortDescending = SortDescending,
        Top = int.TryParse(Top, out var t) && t > 0 ? t : null,
        Chart = Chart
    };

    [RelayCommand] private void AddColumn() => Columns.Add(new BuilderColumn { Field = Fields.FirstOrDefault() });
    [RelayCommand] private void RemoveColumn(BuilderColumn? c) { if (c is not null) Columns.Remove(c); }
    [RelayCommand]
    private void MoveColumnUp(BuilderColumn? c)
    {
        if (c is null) return;
        var i = Columns.IndexOf(c);
        if (i > 0) Columns.Move(i, i - 1);
    }
    [RelayCommand] private void AddFilter() => Filters.Add(new BuilderFilter { Field = Fields.FirstOrDefault(), Operator = FilterOperator.Equals });
    [RelayCommand] private void RemoveFilter(BuilderFilter? f) { if (f is not null) Filters.Remove(f); }
    [RelayCommand] private void AddGroup() => Groups.Add(new BuilderGroup { Field = Fields.FirstOrDefault(f => !f.IsNumeric) });
    [RelayCommand] private void RemoveGroup(BuilderGroup? g) { if (g is not null) Groups.Remove(g); }
}
