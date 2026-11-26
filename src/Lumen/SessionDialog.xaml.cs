using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using Lumen.Core;

namespace Lumen;

internal partial class SessionDialog : Window
{
    private const string OtherPort = "Enter COM port…";
    public SessionProfile? Profile { get; private set; }
    public bool Save => SaveSession.IsChecked == true;

    public SessionDialog(Window owner, IEnumerable<string> ports)
    {
        InitializeComponent();
        Owner = owner;
        AvailablePorts.ItemsSource = ports.Append(OtherPort).ToArray();
        AvailablePorts.SelectedIndex = 0;
        Loaded += (_, _) => ProfileName.Focus();
    }

    private void TypeChanged(object sender, RoutedEventArgs e)
    {
        if (SshFields is null || SerialFields is null) return;
        bool ssh = SshType.IsChecked == true;
        SshFields.Visibility = ssh ? Visibility.Visible : Visibility.Collapsed;
        SerialFields.Visibility = ssh ? Visibility.Collapsed : Visibility.Visible;
        Error.Text = "";
    }

    private void PortChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ManualPort is not null)
            ManualPort.Visibility = Equals(AvailablePorts.SelectedItem, OtherPort) ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OpenClick(object sender, RoutedEventArgs e)
    {
        try
        {
            string name = ProfileName.Text.Trim();
            if (SshType.IsChecked == true)
            {
                string host = Host.Text.Trim();
                if (host.StartsWith('[') && host.EndsWith(']')) host = host[1..^1];
                if (!int.TryParse(SshPort.Text, NumberStyles.None, CultureInfo.InvariantCulture, out var port))
                    throw new FormatException("Enter an SSH port between 1 and 65535.");
                var endpoint = new SshEndpoint(host, port, UserName.Text.Trim());
                endpoint.Validate();
                Profile = new(name.Length > 0 ? name : endpoint.Display, Newline: "CR", Reconnect: false, Ssh: endpoint);
            }
            else
            {
                string port = ManualPort.Visibility == Visibility.Visible ? ManualPort.Text.Trim().ToUpperInvariant()
                    : (string)AvailablePorts.SelectedItem;
                if (!port.StartsWith("COM", StringComparison.Ordinal) || !int.TryParse(port.AsSpan(3),
                    NumberStyles.None, CultureInfo.InvariantCulture, out int portNumber) || portNumber < 1)
                    throw new FormatException("Enter a COM port such as COM3.");
                if (!int.TryParse(Baud.Text, NumberStyles.None, CultureInfo.InvariantCulture, out int rate))
                    throw new FormatException("Enter a valid baud rate.");
                Profile = new(name.Length > 0 ? name : $"COM{portNumber} · {rate}", $"COM{portNumber}", new SerialSettings(rate));
            }

            Profile.Validate();
            DialogResult = true;
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException)
        {
            Error.Text = ex.Message;
        }
    }
}
