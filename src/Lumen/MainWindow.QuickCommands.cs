using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Lumen.Models;

namespace Lumen;

/// <summary>Quick-command flyout built from the active profile.</summary>
public partial class MainWindow
{
    private void QuickCommands_Click(object sender, RoutedEventArgs e)
    {
        if (_active is null) return;
        var profile = _active.Profile;
        var panel = new Border
        {
            Width = 380,
            Background = Res("Brush.Surface"),
            BorderBrush = Res("Brush.Border"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(18)
        };

        var stack = new StackPanel();
        var header = new Grid();
        header.Children.Add(new TextBlock
        {
            Text = "快捷命令",
            FontFamily = (FontFamily)FindResource("Font.Display"),
            FontSize = 17,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        });
        var close = new Button
        {
            Style = (Style)FindResource("BtnIcon"),
            Content = "\uE711",
            Width = 24,
            Height = 24,
            FontSize = 9,
            HorizontalAlignment = HorizontalAlignment.Right,
            ToolTip = "关闭"
        };
        System.Windows.Automation.AutomationProperties.SetName(close, "关闭快捷命令");
        close.Click += (_, _) => HideOverlay();
        header.Children.Add(close);
        stack.Children.Add(header);
        stack.Children.Add(new TextBlock
        {
            Text = $"发送到 {profile.Name}",
            FontSize = 12,
            Foreground = Res("Brush.TextMuted"),
            Margin = new Thickness(0, 3, 0, 14)
        });

        foreach (var command in profile.QuickCommands)
        {
            var button = new Button
            {
                Style = (Style)FindResource("BtnSecondary"),
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(0, 0, 0, 6),
                Padding = new Thickness(12, 8, 12, 8),
                ToolTip = command.Command
            };
            var row = new StackPanel();
            row.Children.Add(new TextBlock { Text = command.Name, FontSize = 13 });
            row.Children.Add(new TextBlock
            {
                Text = command.Command,
                FontFamily = (FontFamily)FindResource("Font.Mono"),
                FontSize = 11,
                Foreground = Res("Brush.TextMuted"),
                Margin = new Thickness(0, 2, 0, 0)
            });
            button.Content = row;
            button.Click += async (_, _) => await SendQuickCommandAsync(command);
            stack.Children.Add(button);
        }

        var edit = new Button
        {
            Content = "编辑快捷命令",
            Style = (Style)FindResource("BtnGhost"),
            Margin = new Thickness(0, 6, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Right,
            Padding = new Thickness(8, 5, 8, 5)
        };
        edit.Click += (_, _) =>
        {
            HideOverlay();
            ShowSessionEditor(profile, false);
        };
        stack.Children.Add(edit);

        panel.Child = stack;
        ShowOverlay(panel);
    }

}