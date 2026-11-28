using System.Windows;
using System.Windows.Controls;

namespace DogeDebugger.UI.Views.Panels;

public partial class WelcomeView : UserControl
{
    public WelcomeView() => InitializeComponent();

    private void OnBrowseWorkspace(object sender, RoutedEventArgs args) => Visibility = Visibility.Collapsed;
}
