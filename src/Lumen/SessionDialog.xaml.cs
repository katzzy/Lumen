using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using Lumen.Core;
using Lumen.Serial;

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
        MaxHeight = Math.Min(SystemParameters.WorkArea.Height - 40, 760);
        AvailablePorts.ItemsSource = ports.Append(OtherPort).ToArray();
        AvailablePorts.SelectedIndex = 0;
        LineOptions.AddHandler(Selector.SelectionChangedEvent, new SelectionChangedEventHandler((_, _) => UpdateSerialSummary()));
        UpdateSerialSummary();
        Loaded += (_, _) =>
        {
            if (ManualPort.IsVisible) ManualPort.Focus();
            else AvailablePorts.Focus();
        };
    }

    private void TypeChanged(object sender, RoutedEventArgs e)
    {
        if (AdvancedSerial is null) return;
        bool ssh = SshType.IsChecked == true;
        SshFields.Visibility = ssh ? Visibility.Visible : Visibility.Collapsed;
        SerialFields.Visibility = ssh ? Visibility.Collapsed : Visibility.Visible;
        AdvancedSerial.Visibility = SerialFields.Visibility;
        Error.Text = "";
    }

    private void UpdateSerialSummary() => SerialSummary.Text = LineOptions.Summary;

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
            var profile = SshType.IsChecked == true ? ReadSshProfile(name) : ReadSerialProfile(name);
            ValidateProfile(profile);
            Profile = profile;
            DialogResult = true;
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException)
        {
            Error.Text = ex.Message;
        }
    }

    private SessionProfile ReadSshProfile(string name)
    {
        string host = Host.Text.Trim();
        if (host.StartsWith('[') && host.EndsWith(']')) host = host[1..^1];
        if (!int.TryParse(SshPort.Text, NumberStyles.None, CultureInfo.InvariantCulture, out int port))
            throw new FormatException("Enter an SSH port between 1 and 65535.");

        var endpoint = new SshEndpoint(host, port, UserName.Text.Trim());
        return new(name.Length > 0 ? name : endpoint.Display, Newline: "CR", Reconnect: false, Ssh: endpoint);
    }

    private SessionProfile ReadSerialProfile(string name)
    {
        string? port = ManualPort.Visibility == Visibility.Visible ? ManualPort.Text.Trim()
            : AvailablePorts.SelectedItem as string;
        if (!WindowsSerial.TryGetPortNumber(port, out int portNumber))
            throw new FormatException("Enter a COM port such as COM3.");

        string device = $"COM{portNumber}";
        int baud = SerialOptions.ParseBaud(Baud.Text);
        var profile = new SessionProfile(name.Length > 0 ? name : $"{device} · {baud}", device);
        return LineOptions.ApplyTo(profile, baud);
    }

    private void ValidateProfile(SessionProfile profile)
    {
        try { profile.Validate(); }
        catch (ArgumentException) when (profile.Ssh is null && profile.Settings.Baud is >= 1 and <= 16_000_000)
        {
            AdvancedSerial.IsExpanded = true;
            throw;
        }
    }
}
