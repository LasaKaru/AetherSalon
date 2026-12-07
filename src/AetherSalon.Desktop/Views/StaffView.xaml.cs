using System.Windows;
using System.Windows.Controls;
using AetherSalon.Desktop.ViewModels;

namespace AetherSalon.Desktop.Views;

public partial class StaffView : UserControl
{
    public StaffView()
    {
        InitializeComponent();
        DataContextChanged += (_, _) =>
        {
            if (DataContext is StaffViewModel vm) CommissionColumn.Visibility = vm.CanViewPay ? Visibility.Visible : Visibility.Collapsed;
        };
    }
}
