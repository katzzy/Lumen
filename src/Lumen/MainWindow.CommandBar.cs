using System.Windows;
using System.Windows.Input;

namespace Lumen;

/// <summary>
/// Bottom command input: visibility, history navigation, Tab completion and send.
/// </summary>
public partial class MainWindow
{
    private void CommandBarMenuItem_Click(object sender, RoutedEventArgs e) =>
        SetCommandBarVisible(CommandBar.Visibility != Visibility.Visible);

    private void SetCommandBarVisible(bool visible)
    {
        if (visible && _active is null)
        {
            SetStatus("没有活动会话", true);
            return;
        }
        CommandBar.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        TerminalPanes.Margin = visible ? new Thickness(0, 0, 0, UiMetrics.CommandBarHeight) : new Thickness(0);
        CommandBarMenuItem.IsChecked = visible;
        if (visible)
        {
            CommandInput.Clear();
            ResetCommandNavigation();
            CommandInput.Focus();
            SetStatus("命令栏：Enter 发送，↑/↓ 历史，Tab 补全，Esc 关闭");
        }
        else
        {
            CommandInput.Clear();
            ResetCommandNavigation();
            if (_active is not null)
            {
                if (_active.HexMode) _active.HexView.Focus();
                else _active.View.Focus();
            }
        }
    }

    private void ResetCommandNavigation()
    {
        _completionPrefix = "";
        _completionIndex = 0;
        _completionActive = false;
        _completionLast = "";
        if (_active is not null)
        {
            _active.CommandHistoryIndex = _active.CommandHistory.Count;
            _active.CommandDraft = "";
        }
    }

    private void CommandInput_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            SetCommandBarVisible(false);
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Enter)
        {
            SendCommandLine();
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Up || e.Key == Key.Down)
        {
            NavigateCommandHistory(e.Key == Key.Up);
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Tab)
        {
            CompleteCommand();
            e.Handled = true;
        }
    }

    private void CommandSend_Click(object sender, RoutedEventArgs e) => SendCommandLine();

    private void SendCommandLine()
    {
        var tab = _active;
        if (tab is null) return;
        if (tab.Locked)
        {
            SetStatus("会话已锁定，无法发送命令", true);
            return;
        }
        if (!tab.Session.IsConnected)
        {
            SetStatus("会话未连接，无法发送命令", true);
            return;
        }
        if (tab.Session.IsTransferActive)
        {
            SetStatus("文件传输进行中，无法发送命令", true);
            return;
        }
        if (_broadcast && !BroadcastTargets().Any())
        {
            SetStatus("没有可群发的已连接会话", true);
            return;
        }

        string text = CommandInput.Text;
        if (text.Length == 0) return;

        if (tab.CommandHistory.Count == 0 || tab.CommandHistory[^1] != text)
        {
            tab.CommandHistory.Add(text);
            if (tab.CommandHistory.Count > 200) tab.CommandHistory.RemoveAt(0);
        }
        tab.CommandHistoryIndex = tab.CommandHistory.Count;
        tab.CommandDraft = "";
        _completionPrefix = "";
        _completionIndex = 0;
        _completionActive = false;
        _completionLast = "";

        if (_broadcast) BroadcastText(text + "\r");
        else tab.Session.SendText(text + "\r");

        CommandInput.Clear();
        CommandInput.Focus();
        SetStatus(_broadcast ? $"已群发命令：{text}" : $"已发送：{text}");
    }

    private void NavigateCommandHistory(bool up)
    {
        var tab = _active;
        if (tab is null || tab.CommandHistory.Count == 0) return;
        _completionActive = false;
        _completionLast = "";

        if (tab.CommandHistoryIndex < 0 || tab.CommandHistoryIndex > tab.CommandHistory.Count)
        {
            tab.CommandHistoryIndex = tab.CommandHistory.Count;
        }

        if (up)
        {
            if (tab.CommandHistoryIndex == tab.CommandHistory.Count)
            {
                tab.CommandDraft = CommandInput.Text;
            }
            tab.CommandHistoryIndex = Math.Max(0, tab.CommandHistoryIndex - 1);
        }
        else
        {
            tab.CommandHistoryIndex = Math.Min(tab.CommandHistory.Count, tab.CommandHistoryIndex + 1);
        }

        CommandInput.Text = tab.CommandHistoryIndex >= tab.CommandHistory.Count
            ? tab.CommandDraft
            : tab.CommandHistory[tab.CommandHistoryIndex];
        CommandInput.CaretIndex = CommandInput.Text.Length;
    }

    private void CompleteCommand()
    {
        var tab = _active;
        if (tab is null) return;

        string current = CommandInput.Text;
        bool cycling = _completionActive &&
                       current.StartsWith(_completionPrefix, StringComparison.Ordinal) &&
                       (current == _completionLast || _completionIndex == 0);
        if (!cycling)
        {
            _completionPrefix = current;
            _completionIndex = 0;
            _completionActive = true;
        }

        var candidates = tab.CommandHistory
            .AsEnumerable()
            .Reverse()
            .Concat(tab.Profile.QuickCommands.Select(q => q.Command))
            .Where(value => value.Length > 0 &&
                            value.StartsWith(_completionPrefix, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (candidates.Count == 0)
        {
            _completionActive = false;
            return;
        }

        string completed = candidates[_completionIndex % candidates.Count];
        CommandInput.Text = completed;
        CommandInput.CaretIndex = completed.Length;
        _completionLast = completed;
        _completionIndex++;
    }

}