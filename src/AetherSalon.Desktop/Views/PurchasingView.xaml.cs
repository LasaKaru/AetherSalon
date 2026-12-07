using System.Windows.Controls;
using System.Windows.Input;
using AetherSalon.Desktop.ViewModels;
using AetherSalon.Domain.Entities;

namespace AetherSalon.Desktop.Views;

public partial class PurchasingView : UserControl
{
    public PurchasingView() => InitializeComponent();

    private void GrnGrid_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is PurchasingViewModel vm && GrnGrid.SelectedItem is GoodsReceivedNote g) vm.ViewGrnCommand.Execute(g);
    }
}
