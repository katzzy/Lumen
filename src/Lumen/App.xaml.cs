using System.Windows;

namespace Lumen;

public partial class App : Application
{
    private void CloseDialog(object sender, RoutedEventArgs e) =>
        Window.GetWindow((DependencyObject)sender)?.Close();
}
