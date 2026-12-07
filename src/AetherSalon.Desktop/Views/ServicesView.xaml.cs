using System.Windows.Controls;
using System.Windows.Input;
using AetherSalon.Desktop.ViewModels;

namespace AetherSalon.Desktop.Views;

public partial class ServicesView : UserControl
{
    public ServicesView() => InitializeComponent();

    private void Grid_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is ServicesViewModel vm && Grid.SelectedItem is ServiceRow row) vm.EditServiceCommand.Execute(row);
    }
}
