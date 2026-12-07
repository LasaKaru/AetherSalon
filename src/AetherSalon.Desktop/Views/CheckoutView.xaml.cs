using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using AetherSalon.Desktop.ViewModels;
using AetherSalon.Domain.Entities;

namespace AetherSalon.Desktop.Views;

public partial class CheckoutView : UserControl
{
    public CheckoutView() => InitializeComponent();

    private CheckoutViewModel? Vm => DataContext as CheckoutViewModel;

    private void GiftValue_Click(object sender, RoutedEventArgs e)
    {
        if (Vm is not null && sender is FrameworkElement { Tag: string tag } && decimal.TryParse(tag, NumberStyles.Number, CultureInfo.InvariantCulture, out var v))
            Vm.GiftCardValue = v;
    }

    private void Open_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (sender is ListBox { SelectedItem: Ticket t } lb && Vm is not null)
        {
            lb.SelectedItem = null;
            Vm.Tab = "Services";
            Vm.ResumeCommand.Execute(t);
        }
    }

    private void Recent_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (sender is ListBox { SelectedItem: Ticket t } lb && Vm is not null)
        {
            lb.SelectedItem = null;
            Vm.Tab = "Services";
            Vm.OpenRecentCommand.Execute(t);
        }
    }
}
