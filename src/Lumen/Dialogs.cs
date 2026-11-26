using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using Lumen.Core;

namespace Lumen;

internal sealed class Form : Window
{
    private readonly StackPanel fields = new() { Margin = new Thickness(16) };
    private readonly TextBlock error = new() { Foreground = Brushes.LightSalmon, TextWrapping = TextWrapping.Wrap };
    private readonly ScrollViewer scroll;
    private readonly Button accept = new() { Content = "_OK", IsDefault = true, MinWidth = 80 };
    public Action? Validate { get; set; }

    public Form(Window owner, string title, double width = 530)
    {
        Owner = owner;
        Title = title;
        Width = width;
        MaxHeight = Math.Min(SystemParameters.WorkArea.Height - 40, 800);
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        Style = (Style)Application.Current.FindResource(typeof(Window));
        var panel = new DockPanel();
        var footer = new StackPanel { Margin = new Thickness(16, 0, 16, 14) };
        DockPanel.SetDock(footer, Dock.Bottom);
        footer.Children.Add(error);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(accept);
        buttons.Children.Add(new Button { Content = "Cancel", IsCancel = true, MinWidth = 80 });
        footer.Children.Add(buttons);
        panel.Children.Add(footer);
        scroll = new ScrollViewer { Content = fields, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        panel.Children.Add(scroll);
        Content = panel;
        accept.Click += (_, _) =>
        {
            try { Validate?.Invoke(); DialogResult = true; }
            catch (Exception ex) { error.Text = ex.Message; }
        };
    }

    private void Add(string name, FrameworkElement field)
    {
        var label = new Label { Content = name, Target = field, Foreground = Foreground, Padding = new Thickness(0, 0, 0, 4) };
        AutomationProperties.SetName(field, name.Replace("_", ""));
        var group = new StackPanel { Margin = new Thickness(0, 0, 0, 9) };
        group.Children.Add(label);
        group.Children.Add(field);
        fields.Children.Add(group);
    }

    public TextBox Text(string name, string value, bool multiline = false)
    {
        var box = new TextBox { Text = value, AcceptsReturn = multiline, Height = multiline ? 158 : 32,
            VerticalScrollBarVisibility = multiline ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled,
            FontFamily = multiline ? new FontFamily("Consolas, Microsoft YaHei UI") : FontFamily };
        Add(name, box);
        return box;
    }

    public ComboBox Choice<T>(string name, IEnumerable<T> items, T value)
    {
        var choice = new ComboBox { ItemsSource = items, SelectedItem = value };
        Add(name, choice);
        return choice;
    }

    public CheckBox Flag(string name, bool value)
    {
        var check = new CheckBox { Content = name, IsChecked = value, Margin = new Thickness(0, 3, 0, 7) };
        fields.Children.Add(check);
        return check;
    }

    public static SessionProfile? Edit(Window owner, SessionProfile profile, IEnumerable<string> available)
    {
        var dialog = new Form(owner, "Session settings");
        var port = dialog.Text("COM _port", profile.Port);
        port.ToolTip = "Available: " + string.Join(", ", available);
        var name = dialog.Text("_Name", profile.Name);
        var baud = dialog.Text("_Baud rate", profile.Settings.Baud.ToString());
        var bits = dialog.Choice("_Data bits", Enumerable.Range(5, 4), profile.Settings.DataBits);
        var parity = dialog.Choice("Parit_y", Enum.GetValues<Parity>(), profile.Settings.Parity);
        var stop = dialog.Choice("Stop _bits", Enum.GetValues<StopBits>(), profile.Settings.StopBits);
        var flow = dialog.Choice("_Flow control", Enum.GetValues<FlowControl>(), profile.Settings.Flow);
        var dtr = dialog.Flag("Assert DTR", profile.Settings.Dtr);
        var rts = dialog.Flag("Assert RTS", profile.Settings.Rts);
        var retry = dialog.Flag("Reconnect automatically", profile.Reconnect);
        var encoding = dialog.Choice("_Encoding", new[] { "UTF-8", "GB18030" }, profile.Encoding);
        var newline = dialog.Choice("Send new_line", new[] { "CRLF", "CR", "LF", "None" }, profile.Newline);
        var history = dialog.Text("Scrollback _rows (0–50000)", profile.History.ToString());
        var throttle = dialog.Text("Paste dela_y per line (ms)", profile.PasteDelayMs.ToString());
        var echo = dialog.Text("Wait for _echo after each pasted line", profile.Echo);
        SessionProfile? result = null;
        dialog.Validate = () =>
        {
            var settings = new SerialSettings(int.Parse(baud.Text), (int)bits.SelectedItem, (Parity)parity.SelectedItem,
                (StopBits)stop.SelectedItem, (FlowControl)flow.SelectedItem, dtr.IsChecked == true, rts.IsChecked == true);
            string device = port.Text.Trim().ToUpperInvariant();
            if (device.Length > 0 && !Regex.IsMatch(device, @"^COM[1-9][0-9]*\z"))
                throw new ArgumentException("Enter a COM port such as COM3.");
            var next = profile with { Name = name.Text.Trim(), Port = device, Serial = settings, Encoding = (string)encoding.SelectedItem,
                Newline = (string)newline.SelectedItem, History = int.Parse(history.Text), PasteDelayMs = int.Parse(throttle.Text),
                Echo = echo.Text, Reconnect = retry.IsChecked == true };
            next.Validate();
            result = next;
        };
        return dialog.ShowDialog() == true ? result : null;
    }

    public static SessionProfile? EditSsh(Window owner, SessionProfile profile)
    {
        var dialog = new Form(owner, "SSH settings");
        var name = dialog.Text("_Name", profile.Name);
        var encoding = dialog.Choice("_Encoding", new[] { "UTF-8", "GB18030" }, profile.Encoding);
        var history = dialog.Text("Scrollback _rows (0–50000)", profile.History.ToString());
        var throttle = dialog.Text("Paste dela_y per line (ms)", profile.PasteDelayMs.ToString());
        var echo = dialog.Text("Wait for _echo after each pasted line", profile.Echo);
        SessionProfile? result = null;
        dialog.Validate = () =>
        {
            var next = profile with { Name = name.Text.Trim(), Encoding = (string)encoding.SelectedItem,
                History = int.Parse(history.Text), PasteDelayMs = int.Parse(throttle.Text), Echo = echo.Text };
            next.Validate();
            result = next;
        };
        return dialog.ShowDialog() == true ? result : null;
    }
}
