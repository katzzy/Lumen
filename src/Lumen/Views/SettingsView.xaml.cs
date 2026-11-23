using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Lumen.Models;
using Lumen.Services;
using Microsoft.Win32;

namespace Lumen.Views;

public partial class SettingsView : UserControl
{
    private readonly AppSettings _settings;

    public SettingsView(AppSettings settings)
    {
        InitializeComponent();
        _settings = settings;

        // Keep a font that came from settings.json even when it is not in the
        // short list, so saving the dialog cannot silently change it.
        var fonts = new List<string> { "Cascadia Mono", "Cascadia Code", "Consolas", "Sarasa Mono SC" };
        if (!string.IsNullOrWhiteSpace(settings.FontFamily) &&
            !fonts.Contains(settings.FontFamily, StringComparer.OrdinalIgnoreCase))
        {
            fonts.Insert(0, settings.FontFamily);
        }
        FontFamilyBox.ItemsSource = fonts;
        FontFamilyBox.SelectedItem = fonts.Contains(settings.FontFamily, StringComparer.OrdinalIgnoreCase)
            ? settings.FontFamily
            : AppSettings.DefaultFontFamily;
        FontSizeBox.Text = settings.FontSize.ToString("0.#");
        ScrollbackBox.Text = settings.ScrollbackLines.ToString();
        PasteDelayBox.Text = settings.DefaultPasteDelayMs.ToString();
        LogRootBox.Text = settings.LogRoot ?? "";
        AutoLogCheck.IsChecked = settings.AutoLog;
        TimestampCheck.IsChecked = settings.LogTimestamps;
        RawLogCheck.IsChecked = settings.RawLog;
        AutoReconnectCheck.IsChecked = settings.AutoReconnect;
        ConfirmPasteCheck.IsChecked = settings.ConfirmDangerousPaste;
        DataPathText.Text = AppPaths.DataDirectory;
        AboutText.Text = $"Lumen {App.VersionText} · 为网络运维打造的串口控制台";
    }

    public event Action<AppSettings>? Saved;
    public event Action? Cancelled;

    private void Defaults_Click(object sender, RoutedEventArgs e)
    {
        FontFamilyBox.SelectedItem = AppSettings.DefaultFontFamily;
        FontSizeBox.Text = "14";
        ScrollbackBox.Text = "10000";
        PasteDelayBox.Text = "100";
        AutoLogCheck.IsChecked = true;
        TimestampCheck.IsChecked = false;
        RawLogCheck.IsChecked = false;
        AutoReconnectCheck.IsChecked = true;
        ConfirmPasteCheck.IsChecked = true;
    }

    private void BrowseLogRoot_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = "选择日志根目录",
            InitialDirectory = string.IsNullOrWhiteSpace(LogRootBox.Text)
                ? Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)
                : LogRootBox.Text
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) == true)
        {
            LogRootBox.Text = dialog.FolderName;
        }
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        ErrorText.Text = "";
        if (!double.TryParse(FontSizeBox.Text.Trim(), out double fontSize) || fontSize < 9 || fontSize > 40)
        {
            ErrorText.Text = "字号需在 9 - 40 之间";
            return;
        }
        if (!int.TryParse(ScrollbackBox.Text.Trim(), out int scrollback) || scrollback < 1000 || scrollback > 200000)
        {
            ErrorText.Text = "回滚行数需在 1000 - 200000 之间";
            return;
        }
        if (!int.TryParse(PasteDelayBox.Text.Trim(), out int delay) || delay < 0 || delay > 5000)
        {
            ErrorText.Text = "粘贴延迟需在 0 - 5000 毫秒之间";
            return;
        }

        var updated = new AppSettings
        {
            FontFamily = FontFamilyBox.SelectedItem?.ToString() ?? AppSettings.DefaultFontFamily,
            FontSize = fontSize,
            ScrollbackLines = scrollback,
            LogRoot = LogRootBox.Text.Trim(),
            AutoLog = AutoLogCheck.IsChecked == true,
            LogTimestamps = TimestampCheck.IsChecked == true,
            RawLog = RawLogCheck.IsChecked == true,
            AutoReconnect = AutoReconnectCheck.IsChecked == true,
            ConfirmDangerousPaste = ConfirmPasteCheck.IsChecked == true,
            DefaultPasteDelayMs = delay
        };

        Saved?.Invoke(updated);
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => Cancelled?.Invoke();

    private void Root_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            Cancelled?.Invoke();
            e.Handled = true;
        }
    }
}
