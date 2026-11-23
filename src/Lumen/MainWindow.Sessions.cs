using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Lumen.Controls;
using Lumen.Models;
using Lumen.Serial;
using Lumen.Services;
using Lumen.Terminal;
using Lumen.Views;
using Microsoft.Win32;

namespace Lumen;


public partial class MainWindow
{
    private void SessionList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        // Only a double-click on an entry opens it: the handler sits on the list,
        // so a double-click on a group header or empty space would otherwise
        // connect whatever happened to be selected before.
        if (FindAncestor<ListBoxItem>(e.OriginalSource as DependencyObject) is null) return;
        if (SessionList.SelectedItem is SessionProfile profile)
        {
            _ = StartSessionAsync(profile, CreateTransport(profile));
        }
    }

    /// <summary>Keyboard equivalent of the double-click: Enter connects, F2 edits.</summary>
    private void SessionList_KeyDown(object sender, KeyEventArgs e)
    {
        if (SessionList.SelectedItem is not SessionProfile profile) return;
        if (e.Key == Key.Enter)
        {
            _ = StartSessionAsync(profile, CreateTransport(profile));
            e.Handled = true;
        }
        else if (e.Key == Key.F2)
        {
            ShowSessionEditor(profile, false);
            e.Handled = true;
        }
    }

    private void SessionList_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        var item = FindAncestor<ListBoxItem>(e.OriginalSource as DependencyObject);
        if (item is not null) item.IsSelected = true;
    }

    private void SessionContext_Connect(object sender, RoutedEventArgs e)
    {
        if (SessionList.SelectedItem is SessionProfile profile)
        {
            _ = StartSessionAsync(profile, CreateTransport(profile));
        }
    }

    private void SessionContext_Edit(object sender, RoutedEventArgs e)
    {
        if (SessionList.SelectedItem is SessionProfile profile) ShowSessionEditor(profile, false);
    }

    private void SessionContext_Automation(object sender, RoutedEventArgs e)
    {
        if (SessionList.SelectedItem is SessionProfile profile)
        {
            OpenAutomationForProfile(profile, persist: true);
        }
    }

    private void SessionContext_Duplicate(object sender, RoutedEventArgs e)
    {
        if (SessionList.SelectedItem is not SessionProfile profile) return;
        var copy = profile.Clone();
        copy.Id = Guid.NewGuid().ToString("N");
        copy.Name = profile.Name + " 副本";
        _store.Add(copy);
        _sessions.Add(copy);
        _sessionsView.Refresh();
        UpdateSessionCount();
        SetStatus($"已复制会话：{copy.Name}");
    }

    private async void SessionContext_Delete(object sender, RoutedEventArgs e)
    {
        if (SessionList.SelectedItem is not SessionProfile profile) return;
        bool ok = await ConfirmAsync("删除会话", $"确定删除「{profile.Name}」吗？此操作不会删除已经保存的日志文件。", "删除");
        if (!ok) return;

        var open = _tabs.FirstOrDefault(t => t.Profile.Id == profile.Id);
        if (open is not null) CloseTab(open);
        _store.Remove(profile);
        _sessions.Remove(profile);
        _sessionsView.Refresh();
        UpdateSessionCount();
        SetStatus($"已删除会话：{profile.Name}");
    }

    private void SessionSearch_TextChanged(object sender, TextChangedEventArgs e)
    {
        SearchPlaceholder.Visibility = SessionSearch.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        _sessionsView.Refresh();
        UpdateSessionCount();
    }

    private bool FilterSession(SessionProfile? profile)
    {
        if (profile is null) return false;
        var query = SessionSearch.Text.Trim();
        if (query.Length == 0) return true;
        return profile.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
               || profile.Group.Contains(query, StringComparison.OrdinalIgnoreCase)
               || profile.DisplayPort.Contains(query, StringComparison.OrdinalIgnoreCase);
    }

    private void Settings_Click(object sender, RoutedEventArgs e)
    {
        var view = new SettingsView(_settings.Clone());
        view.Saved += settings =>
        {
            _settings = settings;
            SettingsService.Save(settings);
            foreach (var tab in _tabs)
            {
                tab.View.TerminalFontSize = settings.FontSize;
                tab.View.TerminalFontFamily = settings.FontFamily;
                tab.HexView.HexFontSize = Math.Max(10, settings.FontSize - 1.5);
                tab.Session.Buffer.ScrollbackLimit = Math.Max(1000, settings.ScrollbackLines);
            }
            HideOverlay();
            SetStatus("设置已保存");
        };
        view.Cancelled += HideOverlay;
        ShowOverlay(view);
    }

    private void ShowSessionEditor(SessionProfile profile, bool isNew)
    {
        var view = new SessionEditorView(profile.Clone(), _ports, isNew);
        view.Saved += updated =>
        {
            SessionProfile stored;
            if (isNew)
            {
                stored = updated;
                _store.Add(stored);
                _sessions.Add(stored);
            }
            else
            {
                // Apply into the live instance instead of replacing it: tabs and
                // the session list share this object, and replacing it orphaned
                // the tab (reconnect used stale settings and later edits were not
                // persisted because _sessions no longer contained it).
                stored = _sessions.FirstOrDefault(s => s.Id == updated.Id) ?? profile;
                stored.ApplyFrom(updated);
                if (!_sessions.Contains(stored)) _sessions.Add(stored);
                _store.Update(stored);
            }

            _sessionsView.Refresh();
            UpdateSessionCount();
            var tab = _tabs.FirstOrDefault(t => t.Profile.Id == stored.Id);
            if (tab is not null)
            {
                tab.Profile.ApplyFrom(stored);

                // Runtime session settings that can change without reconnecting.
                tab.Session.ApplyLiveSettings(stored);

                tab.View.TerminalFontSize = stored.FontSize;
                tab.View.FixedColumns = stored.TerminalColumns;
                tab.HexView.HexFontSize = Math.Max(10, stored.FontSize - 1.5);
                UpdateTabVisual(tab);
                if (ReferenceEquals(_active, tab))
                {
                    ActiveSubtitle.Text = BuildSubtitle(tab);
                    EncodingText.Text = stored.Encoding.ToUpperInvariant();
                }
            }
            HideOverlay();
            SetStatus(isNew
                ? $"已创建会话：{stored.Name}"
                : tab is not null
                    ? $"已保存会话：{stored.Name}（连接参数、编码与初始化命令将在重新连接后生效）"
                    : $"已保存会话：{stored.Name}");
        };
        view.Cancelled += HideOverlay;
        ShowOverlay(view);
    }

}
