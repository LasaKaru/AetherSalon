using System.Windows.Controls;
using System.Windows.Input;
using AetherSalon.Application.Services;
using AetherSalon.Desktop.ViewModels;

namespace AetherSalon.Desktop.Views;

public partial class ClientsView : UserControl
{
    public ClientsView() => InitializeComponent();

    private void History_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is ClientsViewModel vm && HistoryGrid.SelectedItem is VisitHistoryRow row)
            vm.OpenVisitCommand.Execute(row);
    }
}
