using System.Windows.Controls;
using AetherSalon.Desktop.ViewModels;
using AetherSalon.Domain.Entities;

namespace AetherSalon.Desktop.Views;

public partial class DashboardView : UserControl
{
    public DashboardView() => InitializeComponent();

    private void Upcoming_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (sender is ListBox lb && lb.SelectedItem is Appointment a && DataContext is DashboardViewModel vm)
        {
            lb.SelectedItem = null;
            vm.OpenAppointmentCommand.Execute(a);
        }
    }
}
