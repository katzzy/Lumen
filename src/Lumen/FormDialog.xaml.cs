using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Lumen.Core;
using Lumen.Serial;

namespace Lumen;

internal enum Confirmation { Cancel, Accept, Alternate }

internal sealed partial class FormDialog : Window
{
    public Confirmation Response { get; private set; }
    public Action? Validate { get; set; }

    public FormDialog(Window owner, string title, double width = 530)
    {
        InitializeComponent();
        Owner = owner;
        Title = title;
        Width = width;
        MaxHeight = Math.Min(SystemParameters.WorkArea.Height - 40, 800);
    }

    private void AcceptClick(object sender, RoutedEventArgs e)
    {
        try
        {
            Validate?.Invoke();
            DialogResult = true;
        }
        catch (Exception ex)
        {
            Error.Text = ex.Message;
        }
    }

    public static Confirmation Confirm(Window owner, string title, string message, string action, string? alternate = null)
    {
        var dialog = CreateConfirmation(owner, title, message, action, alternate);
        dialog.ShowDialog();
        return dialog.Response;
    }

    public static FormDialog CreateConfirmation(Window owner, string title, string message, string action, string? alternate = null)
    {
        var dialog = new FormDialog(owner, title, 420);
        var messageText = new TextBlock
        {
            Text = message,
            TextWrapping = TextWrapping.Wrap,
            FontSize = 13.5,
            LineHeight = 21,
            Margin = new Thickness(0, 2, 0, 8)
        };
        messageText.SetResourceReference(TextBlock.ForegroundProperty, "InkSoft");
        dialog.Fields.Children.Add(messageText);
        dialog.AcceptButton.Content = action;
        dialog.AcceptButton.IsDefault = false;
        dialog.CancelButton.IsDefault = true;
        dialog.Loaded += (_, _) => dialog.CancelButton.Focus();
        dialog.Validate = () => dialog.Response = Confirmation.Accept;
        if (alternate is not null)
        {
            var other = new Button { Content = alternate };
            other.SetResourceReference(StyleProperty, "DialogSecondaryButton");
            other.Click += (_, _) => { dialog.Response = Confirmation.Alternate; dialog.DialogResult = false; };
            dialog.Actions.Children.Insert(1, other);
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

    private static TextBox CreateText(string value, bool multiline = false)
    {
        var box = new TextBox { Text = value, AcceptsReturn = multiline };
        if (multiline) box.SetResourceReference(StyleProperty, "MultilineEditor");
        return box;
    }

    public TextBox Text(string name, string value, bool multiline = false)
    {
        var box = CreateText(value, multiline);
        Fields.Children.Add(Field(name, box));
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
        Fields.Children.Add(pair);
        return (first, second);
    }

    public ComboBox Choice<T>(string name, IEnumerable<T> items, T value)
    {
        var choice = new ComboBox { ItemsSource = items, SelectedItem = value };
        Fields.Children.Add(Field(name, choice));
        return choice;
    }

    public CheckBox Flag(string name, bool value)
    {
        var check = new CheckBox { Content = name, IsChecked = value, Margin = new Thickness(0, 3, 0, 7) };
        Fields.Children.Add(check);
        return check;
    }

    public static SessionProfile? EditProfile(Window owner, SessionProfile profile, IEnumerable<string> available)
    {
        bool ssh = profile.Ssh is not null;
        var dialog = new FormDialog(owner, ssh ? "SSH settings" : "Session settings", 452);
        var name = dialog.Text("Session _name", profile.Name);
        var readConnectionSettings = ssh ? dialog.AddSshFields(profile) : dialog.AddSerialFields(profile, available);
        var (history, throttle, echo) = dialog.AddHistoryAndPaste(profile);
        SessionProfile? result = null;
        dialog.Validate = () =>
        {
            var next = readConnectionSettings(profile) with
            {
                Name = name.Text.Trim(),
                History = int.Parse(history.Text),
                PasteDelayMs = int.Parse(throttle.Text),
                Echo = echo.Text
            };
            next.Validate();
            result = next;
        };
        return dialog.ShowDialog() == true ? result : null;
    }

    private Func<SessionProfile, SessionProfile> AddSerialFields(SessionProfile profile, IEnumerable<string> available)
    {
        var (port, baud) = TextPair("COM _port", profile.Port, "_Baud rate", profile.Settings.Baud.ToString(), 108);
        port.ToolTip = "Available: " + string.Join(", ", available);
        var options = new SerialOptions { Margin = new Thickness(0, 6, 0, 0) };
        options.LoadProfile(profile);
        Fields.Children.Add(options);
        return current =>
        {
            string device = port.Text.Trim();
            if (device.Length > 0)
            {
                if (!WindowsSerial.TryGetPortNumber(device, out int number))
                    throw new FormatException("Enter a COM port such as COM3.");
                device = $"COM{number}";
            }
            return options.ApplyTo(current with { Port = device }, SerialOptions.ParseBaud(baud.Text));
        };
    }

    private Func<SessionProfile, SessionProfile> AddSshFields(SessionProfile profile)
    {
        var encoding = Choice("_Encoding", TerminalEncoding.SupportedNames, profile.Encoding);
        return current => current with { Encoding = (string)encoding.SelectedItem };
    }

    private (TextBox History, TextBox Throttle, TextBox Echo) AddHistoryAndPaste(SessionProfile profile)
    {
        Fields.Children.Add(new TextBlock { Text = "History and paste", Style = (Style)FindResource("FormSectionHeading") });
        var (history, throttle) = TextPair("Scrollback _rows (0–50000)", profile.History.ToString(),
            "Paste dela_y per line (ms)", profile.PasteDelayMs.ToString());
        return (history, throttle, Text("Wait for _echo after each pasted line", profile.Echo));
    }
}
