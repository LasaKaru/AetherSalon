using System.Windows;
using System.Windows.Controls;
using AetherSalon.Desktop.ViewModels;

namespace AetherSalon.Desktop.Views;

public partial class CalendarView : UserControl
{
    public CalendarView() => InitializeComponent();

    private void ClearStaff_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is CalendarViewModel vm) vm.WeekStaff = null;
    }
}
