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

    private async Task PasteIntoSessionAsync(TabEntry tab, string text)
    {
        if (!tab.Session.IsConnected)
        {
            SetStatus("会话未连接，无法粘贴", true);
            return;
        }
        if (tab.Locked)
        {
            SetStatus("会话已锁定，无法粘贴", true);
            return;
        }
        if (tab.Session.IsTransferActive)
        {
            SetStatus("文件传输进行中，无法粘贴", true);
            return;
        }

        if (tab.Profile.ConfirmDangerousPaste && ContainsDangerousCommand(text))
        {
            bool ok = await ConfirmAsync(
                "确认粘贴",
                "剪贴板中包含可能影响设备运行状态的命令。\n\n" + PreviewText(text),
                "仍然粘贴");
            if (!ok) return;
        }

        int delay = tab.Profile.PasteLineDelayMs > 0
            ? tab.Profile.PasteLineDelayMs
            : _settings.DefaultPasteDelayMs;
        delay = Math.Clamp(delay, 0, 5000);
        int charDelay = Math.Clamp(tab.Profile.SendCharDelayMs, 0, 1000);
        int echoTimeout = Math.Clamp(tab.Profile.EchoTimeoutMs, 200, 60000);
        var echoHint = tab.Profile.WaitForEcho ? $"，每行等待回显（最多 {echoTimeout} ms）" : "";

        if (_broadcast)
        {
            var targets = BroadcastTargets().ToList();
            if (targets.Count == 0)
            {
                SetStatus("没有可群发的已连接会话", true);
                return;
            }

            SetStatus($"正在群发粘贴到 {targets.Count} 个会话…");
            var tasks = targets
                .Select(target => target.Session.PasteAsync(text, delay, charDelay, false, echoTimeout))
                .ToArray();
            bool[] results = await Task.WhenAll(tasks);
            SetStatus($"群发粘贴完成：{results.Count(ok => ok)}/{targets.Count}");
            return;
        }

        SetStatus($"正在粘贴（字符 {charDelay} ms / 行 {delay} ms{echoHint}，Esc 取消）…");
        bool completed = await tab.Session.PasteAsync(
            text, delay, charDelay, tab.Profile.WaitForEcho, echoTimeout);
        SetStatus(completed ? "粘贴完成" : "粘贴已取消");
    }

    private static bool ContainsDangerousCommand(string text)
    {
        return Regex.IsMatch(
            text,
            @"(?im)^\s*(erase|reload|write\s+erase|delete|format|shutdown|factory-reset|reset\s+saved-configuration)\b");
    }

    private static string PreviewText(string text)
    {
        var lines = text.Replace("\r\n", "\n").Split('\n')
            .Where(l => !string.IsNullOrWhiteSpace(l))
            .Take(3)
            .Select(l => l.Length > 80 ? l[..80] + "…" : l);
        return string.Join(Environment.NewLine, lines);
    }

    private void NamedPipe_Click(object sender, RoutedEventArgs e)
    {
        var view = new NamedPipeConnectView();
        view.ConnectRequested += name =>
        {
            HideOverlay();
            ConnectNamedPipe(name);
        };
        view.Cancelled += HideOverlay;
        ShowOverlay(view);
    }

    private void ConnectNamedPipe(string pipeName)
    {
        pipeName = NamedPipeTransport.NormalizePipeName(pipeName);
        if (pipeName.Length == 0)
        {
            SetStatus("命名管道名称不能为空", true);
            return;
        }

        var busy = FindBusyTabForEndpoint(SessionTransportKind.NamedPipe, pipeName);
        if (busy is not null)
        {
            ActivateTab(busy);
            SetStatus($"命名管道 {pipeName} 已在标签中打开");
            return;
        }

        var profile = SessionProfile.CreateDefault($"管道 · {pipeName}", "快速连接");
        profile.Id = $"pipe-{pipeName}";
        profile.TransportKind = SessionTransportKind.NamedPipe;
        profile.PipeName = pipeName;
        ApplySettingsDefaults(profile);
        _ = StartSessionAsync(profile, CreateTransport(profile));
    }

    private void Break_Click(object sender, RoutedEventArgs e)
    {
        if (_active is null) return;
        _ = SendBreakAsync(_active);
    }

    private async Task SendBreakAsync(TabEntry tab)
    {
        if (tab.Locked)
        {
            SetStatus("会话已锁定，无法发送 Break", true);
            return;
        }
        await tab.Session.SendBreakAsync();
        SetStatus($"已发送 Break（{tab.Session.BreakDurationMs} ms）");
    }

    private void BreakDuration_Click(object sender, RoutedEventArgs e)
    {
        if (_active is null) return;
        if (sender is not MenuItem { Tag: string value } || !int.TryParse(value, out int duration)) return;

        var tab = _active;
        tab.Session.Profile.Serial.BreakDurationMs = duration;
        tab.Profile.Serial.BreakDurationMs = duration;
        if (_sessions.Contains(tab.Profile)) _store.Update(tab.Profile);
        SetStatus($"Break 脉冲时长已设为 {duration} ms");
    }

    private void SendBytes_Click(object sender, RoutedEventArgs e)
    {
        var tab = _active;
        if (tab is null)
        {
            SetStatus("没有活动会话", true);
            return;
        }
        if (tab.Locked)
        {
            SetStatus("会话已锁定，无法发送字节", true);
            return;
        }
        if (tab.Session.IsTransferActive)
        {
            SetStatus("文件传输进行中，无法发送原始字节", true);
            return;
        }

        var view = new SendBytesView(
            Lumen.Terminal.EncodingUtil.Resolve(tab.Profile.Encoding),
            tab.Session.IsConnected);
        view.SendRequested += bytes =>
        {
            tab.Session.SendBytes(bytes);
            HideOverlay();
            SetStatus($"已发送 {bytes.Length} 字节原始数据");
        };
        view.Cancelled += HideOverlay;
        ShowOverlay(view);
    }

    private void FileTransfer_Click(object sender, RoutedEventArgs e)
    {
        var tab = _active;
        if (tab is null || !tab.Session.IsConnected)
        {
            SetStatus("会话未连接，无法传输文件", true);
            return;
        }
        if (tab.Locked)
        {
            SetStatus("会话已锁定，无法传输文件", true);
            return;
        }
        if (tab.Session.IsScriptRunning)
        {
            SetStatus("脚本正在运行，无法开始文件传输", true);
            return;
        }
        if (tab.Session.IsTransferActive)
        {
            SetStatus("已有文件传输正在进行", true);
            return;
        }

        var view = new FileTransferView(tab.Session, tab.Session.IsConnected);
        view.StatusMessage += message => SetStatus(message);
        view.Cancelled += HideOverlay;
        ShowOverlay(view);
    }

    private void HexToggle_Click(object sender, RoutedEventArgs e) => ToggleHexMode();

    private void Columns_Click(object sender, RoutedEventArgs e)
    {
        var tab = _active;
        if (tab is null) return;
        ApplyColumns(tab.Profile.TerminalColumns switch
        {
            0 => 80,
            80 => 132,
            _ => 0
        });
    }

    private void ColumnsMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: string value } || !int.TryParse(value, out int columns)) return;
        ApplyColumns(columns is 80 or 132 ? columns : 0);
    }

    private void ApplyColumns(int columns)
    {
        var tab = _active;
        if (tab is null) return;
        columns = columns is 80 or 132 ? columns : 0;
        tab.Profile.TerminalColumns = columns;
        tab.Session.Profile.TerminalColumns = columns;
        tab.View.FixedColumns = columns;
        if (_sessions.Contains(tab.Profile)) _store.Update(tab.Profile);
        UpdateToolbar();
        SetStatus(columns == 0
            ? "终端列宽已设为自适应窗口"
            : $"终端列宽已设为 {columns} 列");
    }

    private void Log_Click(object sender, RoutedEventArgs e)
    {
        if (_active is null) return;
        var session = _active.Session;
        if (session.IsLogging)
        {
            session.StopLog();
            SetStatus("日志已停止");
        }
        else
        {
            session.StartLog();
            if (session.LogPath is not null)
            {
                StatusText.ToolTip = session.LogPath;
                SetStatus($"日志：{Path.GetFileName(session.LogPath)}");
            }
            else
            {
                SetStatus("无法创建日志文件，请检查日志目录设置", true);
            }
        }
        UpdateToolbar();
    }

    private void Clear_Click(object sender, RoutedEventArgs e)
    {
        if (_active is null) return;
        if (_active.HexMode)
        {
            _active.HexView.ClearBuffer();
            SetStatus("已清空 Hex 缓冲（仅本机）");
        }
        else
        {
            _active.View.ClearScreen();
        }
    }

    private void OpenLogFolder_Click(object sender, RoutedEventArgs e)
    {
        string? directory = null;
        if (_active?.Session.LogPath is { } logPath)
        {
            directory = Path.GetDirectoryName(logPath);
        }
        directory ??= _active?.Profile.LogDirectory;
        if (string.IsNullOrWhiteSpace(directory)) directory = _settings.EffectiveLogRoot;

        try
        {
            Directory.CreateDirectory(directory);
            // ArgumentList passes the path verbatim, so a directory containing
            // quotes or trailing backslashes cannot break the command line.
            var startInfo = new ProcessStartInfo("explorer.exe") { UseShellExecute = true };
            startInfo.ArgumentList.Add(directory);
            Process.Start(startInfo);
        }
        catch (Exception ex)
        {
            SetStatus($"无法打开日志目录：{ex.Message}", true);
        }
    }


    private void DtrToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressToggle || _active?.Session.Transport is not SerialConnection serial) return;
        serial.SetDtr(DtrToggle.IsChecked == true);
        SetStatus(DtrToggle.IsChecked == true ? "DTR 已置位" : "DTR 已复位");
    }

    private void RtsToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressToggle || _active?.Session.Transport is not SerialConnection serial) return;
        serial.SetRts(RtsToggle.IsChecked == true);
        SetStatus(RtsToggle.IsChecked == true ? "RTS 已置位" : "RTS 已复位");
    }

    private void BaudCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressBaud || BaudCombo.SelectedItem is not int baud) return;
        ApplyLiveBaud(baud);
    }

    private void ApplyLiveBaud(int baud)
    {
        var tab = _active;
        if (tab is null || tab.Session.Transport is not SerialConnection serial || !tab.Session.IsConnected)
        {
            RevertBaudSelection();
            SetStatus("当前会话不是已连接的串口，无法修改波特率", true);
            return;
        }
        if (tab.Locked)
        {
            RevertBaudSelection();
            SetStatus("会话已锁定，无法修改波特率", true);
            return;
        }

        if (baud < SerialConfig.MinBaudRate || baud > SerialConfig.MaxBaudRate)
        {
            RevertBaudSelection();
            SetStatus($"波特率需在 {SerialConfig.MinBaudRate} - {SerialConfig.MaxBaudRate} 之间", true);
            return;
        }

        if (baud == tab.Profile.Serial.BaudRate)
        {
            RevertBaudSelection();
            return;
        }

        if (!serial.SetBaudRate(baud))
        {
            RevertBaudSelection();
            SetStatus("切换波特率失败，请检查串口连接", true);
            return;
        }

        tab.Profile.Serial.BaudRate = baud;
        tab.Session.Profile.Serial.BaudRate = baud;
        if (_sessions.Contains(tab.Profile)) _store.Update(tab.Profile);
        ActiveSubtitle.Text = BuildSubtitle(tab);
        SetStatus($"波特率已切换为 {baud} baud");
        _suppressBaud = true;
        BaudCombo.SelectedItem = baud;
        _suppressBaud = false;
    }

    private void RevertBaudSelection()
    {
        int baud = _active?.Profile.Serial.BaudRate ?? 9600;
        EnsureBaudRate(baud);
        _suppressBaud = true;
        BaudCombo.SelectedItem = baud;
        _suppressBaud = false;
    }
}
