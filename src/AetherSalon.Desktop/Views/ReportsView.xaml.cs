using System.Windows.Controls;
using System.Windows.Data;
using AetherSalon.Application.Reporting;
using AetherSalon.Desktop.ViewModels;

namespace AetherSalon.Desktop.Views;

public partial class ReportsView : UserControl
{
    public ReportsView() => InitializeComponent();

    /// <summary>Result columns are generated from a DataTable named c0..cN: give them real headers and formats.</summary>
    private void ResultGrid_AutoGeneratingColumn(object? sender, DataGridAutoGeneratingColumnEventArgs e)
    {
        if (DataContext is not ReportsViewModel vm || !int.TryParse(e.PropertyName.TrimStart('c'), out var i) || i >= vm.ResultColumns.Count) return;
        var field = vm.ResultColumns[i];
        e.Column.Header = field.Label.ToUpperInvariant();
        e.Column.Width = field.IsNumeric ? new DataGridLength(1, DataGridLengthUnitType.Auto) : new DataGridLength(1, DataGridLengthUnitType.Star);
        e.Column.MinWidth = field.IsNumeric ? 90 : 140;
        if (e.Column is DataGridTextColumn text && text.Binding is Binding b)
        {
            switch (field.Type)
            {
                case FieldType.Money: b.Converter = (IValueConverter)FindResource("Money"); break;
                case FieldType.Percent: b.StringFormat = "{0:0.0}%"; break;
                case FieldType.Number: b.StringFormat = "{0:#,0.##}"; break;
                case FieldType.Integer: b.StringFormat = "{0:#,0}"; break;
                case FieldType.Date: b.StringFormat = "{0:d MMM yyyy}"; break;
                case FieldType.DateTime: b.StringFormat = "{0:d MMM yyyy h:mm tt}"; break;
            }
        }
    }
}
