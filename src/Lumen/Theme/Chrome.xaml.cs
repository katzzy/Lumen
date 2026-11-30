using System.Windows;

namespace Lumen.Theme;

public partial class Chrome : ResourceDictionary
{
    private void CloseDialog(object sender, RoutedEventArgs e) =>
        Window.GetWindow((DependencyObject)sender)?.Close();
}
