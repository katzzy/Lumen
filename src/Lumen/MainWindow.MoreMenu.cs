using System.Windows;
using System.Windows.Controls.Primitives;
using Lumen.Models;
using Lumen.Views;

namespace Lumen;

/// <summary>
/// "更多" menu state, automation/script commands, broadcast routing and the
/// session lock. (Formerly MainWindow.P2.cs, which was a phase label.)
/// </summary>
public partial class MainWindow
{
    private void More_Click(object sender, RoutedEventArgs e)
    {
        MoreMenu.PlacementTarget = MoreButton;
        MoreMenu.Placement = PlacementMode.Bottom;
        MoreMenu.Width = 232;
        MoreMenu.HorizontalOffset = MoreButton.ActualWidth - MoreMenu.Width;
        MoreMenu.VerticalOffset = 4;
        MoreMenu.MaxHeight = Math.Clamp(ActualHeight - 96, 180, 620);
        MoreMenu.IsOpen = true;
    }

    private void MoreMenu_Opened(object sender, RoutedEventArgs e) => UpdateMoreMenuChecks();

    private void UpdateMoreMenuChecks()
    {
        if (BroadcastMenuItem is null) return;
        BroadcastMenuItem.IsChecked = _broadcast;
        // Must stay clickable while broadcast is on, even if every target has
        // gone away, otherwise the only visible way to turn it off is disabled.
        BroadcastMenuItem.IsEnabled = _broadcast || BroadcastTargets().Any();
        LockMenuItem.IsChecked = _active?.Locked == true;
        LockMenuItem.IsEnabled = _active is not null;
        bool scriptRunning = _active?.Session.IsScriptRunning == true;
        RunScriptMenuItem.Header = scriptRunning ? "停止会话脚本" : "运行会话脚本";
        RunScriptMenuItem.IsEnabled = _active is not null &&
                                      (scriptRunning ||
                                       (_active.Session.IsConnected && !_active.Locked));
        CommandBarMenuItem.IsChecked = CommandBar.Visibility == Visibility.Visible;
        CommandBarMenuItem.IsEnabled = _active is not null;
        bool has = _active is not null;
        QuickCommandMenuItem.IsEnabled = has && _active?.Locked != true;
        ColumnsMenuItem.IsEnabled = has;
        ClearMenuItem.IsEnabled = has;
        FindMenuItem.IsEnabled = has;
        ColumnsMenuItem.Header = _active?.Profile.TerminalColumns switch
        {
            80 => "终端列宽：80 列",
            132 => "终端列宽：132 列",
            _ => "终端列宽：自适应"
        };
    }

    private void Automation_Click(object sender, RoutedEventArgs e)
    {
        var tab = _active;
        if (tab is null) return;
        OpenAutomationForProfile(tab.Profile, _sessions.Contains(tab.Profile));
    }

    private void OpenAutomationForProfile(SessionProfile profile, bool persist)
    {
        var view = new AutomationView(profile.Clone());
        view.Saved += updated =>
        {
            profile.Script = updated.Script;
            profile.ScriptAutoRun = updated.ScriptAutoRun;
            profile.ExpectRules = updated.ExpectRules.Select(r => r.Clone()).ToList();
            profile.HighlightRules = updated.HighlightRules.Select(r => r.Clone()).ToList();
            if (persist) _store.Update(profile);

            var tab = _tabs.FirstOrDefault(t => t.Profile.Id == profile.Id);
            if (tab is not null) ApplyAutomationToTab(tab, profile);

            _sessionsView.Refresh();
            HideOverlay();
            if (tab?.Session.Automation.LastError is { Length: > 0 } automationError)
            {
                SetStatus($"自动化已保存，但有规则未生效：{automationError}", true);
            }
            else
            {
                SetStatus($"自动化已保存：{profile.Name}");
            }
        };
        view.Cancelled += HideOverlay;
        ShowOverlay(view);
    }

    private static void ApplyAutomationToTab(TabEntry tab, SessionProfile source)
    {
        tab.Profile.Script = source.Script;
        tab.Profile.ScriptAutoRun = source.ScriptAutoRun;
        tab.Profile.ExpectRules = source.ExpectRules.Select(r => r.Clone()).ToList();
        tab.Profile.HighlightRules = source.HighlightRules.Select(r => r.Clone()).ToList();

        tab.Session.Profile.Script = source.Script;
        tab.Session.Profile.ScriptAutoRun = source.ScriptAutoRun;
        tab.Session.Profile.ExpectRules = source.ExpectRules.Select(r => r.Clone()).ToList();
        tab.Session.Profile.HighlightRules = source.HighlightRules.Select(r => r.Clone()).ToList();
        tab.Session.UpdateAutomationRules();
    }

    private void RunScript_Click(object sender, RoutedEventArgs e)
    {
        var tab = _active;
        if (tab is null) return;
        if (tab.Session.IsScriptRunning)
        {
            tab.Session.CancelScript();
            SetStatus("正在停止脚本…");
            return;
        }
        if (!tab.Session.IsConnected)
        {
            SetStatus("会话未连接，无法运行脚本", true);
            return;
        }
        if (tab.Session.IsTransferActive)
        {
            SetStatus("文件传输进行中，无法运行脚本", true);
            return;
        }
        if (tab.Locked)
        {
            SetStatus("会话已锁定，无法运行脚本", true);
            return;
        }
        if (string.IsNullOrWhiteSpace(tab.Profile.Script))
        {
            SetStatus("当前会话没有脚本", true);
            return;
        }

        var progress = new Progress<string>(message => SetStatus(message));
        _ = tab.Session.RunScriptAsync(progress, CancellationToken.None);
    }

    private void BroadcastMenuItem_Click(object sender, RoutedEventArgs e) => SetBroadcast(!_broadcast);

    private void SetBroadcast(bool enabled)
    {
        if (enabled && !BroadcastTargets().Any())
        {
            _broadcast = false;
            UpdateToolbar();
            SetStatus("没有可群发的已连接会话，无法开启群发", true);
            return;
        }

        _broadcast = enabled;
        UpdateToolbar();
        int count = BroadcastTargets().Count();
        SetStatus(enabled ? $"多会话群发已开启（{count} 个会话）" : "多会话群发已关闭");
    }

    private IEnumerable<TabEntry> BroadcastTargets() =>
        _tabs.Where(t => t.Session.IsConnected && !t.Locked && !t.Session.IsTransferActive);

    private void UpdateBroadcastRoutes()
    {
        foreach (var tab in _tabs)
        {
            if (_broadcast)
            {
                tab.View.BroadcastText = BroadcastText;
                tab.View.BroadcastBytes = BroadcastBytes;
            }
            else
            {
                tab.View.BroadcastText = null;
                tab.View.BroadcastBytes = null;
            }
        }
    }

    private void BroadcastText(string text)
    {
        foreach (var tab in BroadcastTargets().ToList())
        {
            tab.Session.SendText(text);
        }
    }

    private void BroadcastBytes(byte[] bytes)
    {
        foreach (var tab in BroadcastTargets().ToList())
        {
            tab.Session.SendBytes(bytes);
        }
    }

    private void LockMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (_active is not null) ToggleSessionLock(_active);
    }

    private void ToggleSessionLock(TabEntry tab)
    {
        tab.Locked = !tab.Locked;
        tab.View.InputLocked = tab.Locked;
        tab.Session.InputLocked = tab.Locked;
        if (tab.Locked)
        {
            tab.Session.CancelScript();
            tab.Session.AbortFileTransfer();
            tab.Session.CancelPaste();
            // Drop pending expect input without re-arming once-only rules.
            tab.Session.Automation.ClearBuffer();
        }
        UpdateTabVisual(tab);
        UpdateToolbar();
        SetStatus(tab.Locked ? $"会话已锁定：{tab.Profile.Name}" : $"会话已解锁：{tab.Profile.Name}");
    }

}