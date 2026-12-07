using System.Windows.Controls;
using System.Windows.Input;
using AetherSalon.Desktop.ViewModels;

namespace AetherSalon.Desktop.Views;

public partial class InventoryView : UserControl
{
    public InventoryView() => InitializeComponent();

    private void StockGrid_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is InventoryViewModel vm && StockGrid.SelectedItem is StockRow row) vm.EditProductCommand.Execute(row);
    }
}
