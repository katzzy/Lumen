using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using Lumen.Core;

namespace Lumen;

internal enum Confirmation { Cancel, Accept, Alternate }

internal sealed class Form : Window
{
    private readonly StackPanel fields = new() { Margin = new Thickness(18) };
    private readonly TextBlock error = new() { TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
    private readonly Button accept = new() { Content = "_OK", IsDefault = true, MinWidth = 88 };
    private readonly Button cancel = new() { Content = "Cancel", IsCancel = true, MinWidth = 88, Margin = new Thickness(0, 0, 8, 0) };
    private readonly StackPanel buttons = new() { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
    public Confirmation Response { get; private set; }
    public Action? Validate { get; set; }

    public Form(Window owner, string title, double width = 530)
    {
        Owner = owner;
        Title = title;
        Width = width;
        MaxHeight = Math.Min(SystemParameters.WorkArea.Height - 40, 800);
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Style = (Style)Application.Current.FindResource("DialogWindow");
        accept.Style = (Style)Application.Current.FindResource("PrimaryButton");
        error.SetResourceReference(TextBlock.ForegroundProperty, "Error");
        AutomationProperties.SetLiveSetting(error, AutomationLiveSetting.Polite);
        var panel = new DockPanel();
        var footer = new StackPanel { Margin = new Thickness(18, 0, 18, 18) };
        DockPanel.SetDock(footer, Dock.Bottom);
        error.Margin = new Thickness(0, 0, 0, 8);
        footer.Children.Add(error);
        buttons.Children.Add(cancel);
        buttons.Children.Add(accept);
        footer.Children.Add(buttons);
        panel.Children.Add(footer);
        var scroll = new ScrollViewer { Content = fields, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        panel.Children.Add(scroll);
        Content = panel;
        accept.Click += (_, _) =>
        {
            try { Validate?.Invoke(); DialogResult = true; }
            catch (Exception ex) { error.Text = ex.Message; error.Visibility = Visibility.Visible; }
        };
    }

    public static Confirmation Confirm(Window owner, string title, string message, string action, string? alternate = null)
    {
        var dialog = CreateConfirmation(owner, title, message, action, alternate);
        dialog.ShowDialog();
        return dialog.Response;
    }

    public static Form CreateConfirmation(Window owner, string title, string message, string action, string? alternate = null)
    {
        var dialog = new Form(owner, title, 420);
        dialog.fields.Children.Add(new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap });
        dialog.accept.Content = action;
        dialog.accept.IsDefault = false;
        dialog.cancel.IsDefault = true;
        dialog.Loaded += (_, _) => dialog.cancel.Focus();
        dialog.Validate = () => dialog.Response = Confirmation.Accept;
        if (alternate is not null)
        {
            var other = new Button { Content = alternate, MinWidth = 88, Margin = new Thickness(0, 0, 8, 0) };
            other.Click += (_, _) => { dialog.Response = Confirmation.Alternate; dialog.DialogResult = false; };
            dialog.buttons.Children.Insert(1, other);
        }
        return dialog;
    }

    private static StackPanel Field(string name, FrameworkElement field)
    {
        var label = new Label { Content = name, Target = field };
        AutomationProperties.SetName(field, name.Replace("_", ""));
        var group = new StackPanel { Margin = new Thickness(0, 0, 0, 9) };
        group.Children.Add(label);
        group.Children.Add(field);
        return group;
    }

    private TextBox CreateText(string value, bool multiline = false) =>
        new() { Text = value, AcceptsReturn = multiline, Height = multiline ? 158 : 32,
            VerticalScrollBarVisibility = multiline ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled,
            FontFamily = multiline ? new FontFamily("Consolas, Microsoft YaHei UI") : FontFamily };

    public TextBox Text(string name, string value, bool multiline = false)
    {
        var box = CreateText(value, multiline);
        fields.Children.Add(Field(name, box));
        return box;
    }

    private (TextBox First, TextBox Second) TextPair(string firstLabel, string firstValue,
        string secondLabel, string secondValue, double? secondWidth = null)
    {
        var first = CreateText(firstValue);
        var second = CreateText(secondValue);
        var pair = new Grid();
        pair.ColumnDefinitions.Add(new ColumnDefinition());
        pair.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
        pair.ColumnDefinitions.Add(new ColumnDefinition { Width = secondWidth is { } width
            ? new GridLength(width) : new GridLength(1, GridUnitType.Star) });
        var secondField = Field(secondLabel, second);
        Grid.SetColumn(secondField, 2);
        pair.Children.Add(Field(firstLabel, first));
        pair.Children.Add(secondField);
        fields.Children.Add(pair);
        return (first, second);
    }

    public ComboBox Choice<T>(string name, IEnumerable<T> items, T value)
    {
        var choice = new ComboBox { ItemsSource = items, SelectedItem = value };
        fields.Children.Add(Field(name, choice));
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
        var dialog = new Form(owner, "Session settings", 452);
        var name = dialog.Text("Session _name", profile.Name);
        var (port, baud) = dialog.TextPair("COM _port", profile.Port, "_Baud rate", profile.Settings.Baud.ToString(), 108);
        port.ToolTip = "Available: " + string.Join(", ", available);
        var options = new SerialOptions { Margin = new Thickness(0, 6, 0, 0) };
        options.LoadProfile(profile);
        dialog.fields.Children.Add(options);
        var (history, throttle, echo) = dialog.AddHistoryAndPaste(profile);
        SessionProfile? result = null;
        dialog.Validate = () =>
        {
            string device = port.Text.Trim().ToUpperInvariant();
            if (device.Length > 0 && !Regex.IsMatch(device, @"^COM[1-9][0-9]*\z"))
                throw new ArgumentException("Enter a COM port such as COM3.");
            var next = options.ApplyTo(profile with
            {
                Name = name.Text.Trim(), Port = device, History = int.Parse(history.Text),
                PasteDelayMs = int.Parse(throttle.Text), Echo = echo.Text
            }, SerialOptions.ParseBaud(baud.Text));
            next.Validate();
            result = next;
        };
        return dialog.ShowDialog() == true ? result : null;
    }

    public static SessionProfile? EditSsh(Window owner, SessionProfile profile)
    {
        var dialog = new Form(owner, "SSH settings", 452);
        var name = dialog.Text("Session _name", profile.Name);
        var encoding = dialog.Choice("_Encoding", new[] { "UTF-8", "GB18030" }, profile.Encoding);
        var (history, throttle, echo) = dialog.AddHistoryAndPaste(profile);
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

    private (TextBox History, TextBox Throttle, TextBox Echo) AddHistoryAndPaste(SessionProfile profile)
    {
        fields.Children.Add(new TextBlock { Text = "History and paste", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 12, 0, 8) });
        var (history, throttle) = TextPair("Scrollback _rows (0–50000)", profile.History.ToString(),
            "Paste dela_y per line (ms)", profile.PasteDelayMs.ToString());
        return (history, throttle, Text("Wait for _echo after each pasted line", profile.Echo));
    }
}
