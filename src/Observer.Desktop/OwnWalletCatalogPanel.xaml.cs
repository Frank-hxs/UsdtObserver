using System.Windows.Controls;

namespace Observer.Desktop;

public partial class OwnWalletCatalogPanel : UserControl
{
    public OwnWalletCatalogPanel()
    {
        InitializeComponent();
        IsVisibleChanged += (_, _) =>
        {
            if (!IsVisible) (DataContext as OwnWalletCatalogViewModel)?.ClearSearchResult();
        };
        Unloaded += (_, _) => (DataContext as OwnWalletCatalogViewModel)?.ClearSearchResult();
        DataContextChanged += (_, e) => (e.OldValue as OwnWalletCatalogViewModel)?.ClearSearchResult();
    }
}
