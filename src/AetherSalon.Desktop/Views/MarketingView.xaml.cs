using System.Windows.Controls;
using System.Windows.Input;
using AetherSalon.Desktop.ViewModels;
using AetherSalon.Domain.Entities;

namespace AetherSalon.Desktop.Views;

public partial class MarketingView : UserControl
{
    public MarketingView() => InitializeComponent();

    private void GiftGrid_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is MarketingViewModel vm && GiftGrid.SelectedItem is GiftCard g) vm.ViewGiftCardCommand.Execute(g);
    }

    private void PromoGrid_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is MarketingViewModel vm && PromoGrid.SelectedItem is Promotion p) vm.EditPromotionCommand.Execute(p);
    }
}
