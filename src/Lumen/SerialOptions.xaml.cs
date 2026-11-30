using System.Globalization;
using System.Windows.Controls;
using Lumen.Core;

namespace Lumen;

internal partial class SerialOptions : UserControl
{
    private sealed record Option<T>(T Value, string Label)
    {
        public override string ToString() => Label;
    }

    public SerialOptions()
    {
        InitializeComponent();
        DataBits.ItemsSource = Enumerable.Range(5, 4);
        ParityChoice.ItemsSource = Enum.GetValues<Parity>();
        Stop.ItemsSource = new Option<StopBits>[]
        {
            new(StopBits.One, "1"), new(StopBits.OneAndHalf, "1.5"), new(StopBits.Two, "2")
        };
        Flow.ItemsSource = new Option<FlowControl>[]
        {
            new(FlowControl.None, "None"), new(FlowControl.RtsCts, "RTS/CTS"),
            new(FlowControl.XonXoff, "XON/XOFF"), new(FlowControl.DtrDsr, "DTR/DSR")
        };
        EncodingChoice.ItemsSource = new[] { "UTF-8", "GB18030" };
        Newline.ItemsSource = new[] { "CRLF", "CR", "LF", "None" };
        LoadProfile(new());
    }

    public void LoadProfile(SessionProfile profile)
    {
        var settings = profile.Settings;
        DataBits.SelectedItem = settings.DataBits;
        ParityChoice.SelectedItem = settings.Parity;
        Stop.SelectedValue = settings.StopBits;
        Flow.SelectedValue = settings.Flow;
        Dtr.IsChecked = settings.Dtr;
        Rts.IsChecked = settings.Rts;
        Reconnect.IsChecked = profile.Reconnect;
        EncodingChoice.SelectedItem = profile.Encoding;
        Newline.SelectedItem = profile.Newline;
    }

    public SessionProfile ApplyTo(SessionProfile profile, int baud)
    {
        int dataBits = (int)DataBits.SelectedItem;
        var stop = (StopBits)Stop.SelectedValue;
        if (dataBits == 5 && stop == StopBits.Two)
            throw new ArgumentException("With 5 data bits, select 1 or 1.5 stop bits.");
        if (dataBits != 5 && stop == StopBits.OneAndHalf)
            throw new ArgumentException("1.5 stop bits require 5 data bits.");
        return profile with
        {
            Serial = new SerialSettings(baud, dataBits, (Parity)ParityChoice.SelectedItem, stop, (FlowControl)Flow.SelectedValue,
                Dtr.IsChecked == true, Rts.IsChecked == true),
            Reconnect = Reconnect.IsChecked == true,
            Encoding = (string)EncodingChoice.SelectedItem,
            Newline = (string)Newline.SelectedItem
        };
    }

    public static int ParseBaud(string text) =>
        int.TryParse(text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var value)
            ? value : throw new FormatException("Enter a valid baud rate.");

    private void FlowChanged(object sender, SelectionChangedEventArgs e)
    {
        Dtr.IsEnabled = !Equals(Flow.SelectedValue, FlowControl.DtrDsr);
        Rts.IsEnabled = !Equals(Flow.SelectedValue, FlowControl.RtsCts);
        Dtr.ToolTip = Dtr.IsEnabled ? "Assert DTR when the port opens" : "DTR/DSR flow control manages DTR.";
        Rts.ToolTip = Rts.IsEnabled ? "Assert RTS when the port opens" : "RTS/CTS flow control manages RTS.";
    }
}
