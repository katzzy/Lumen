using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using Microsoft.Win32;

namespace Lumen;

/// <summary>Printing the transcript and importing/exporting the session list.</summary>
public partial class MainWindow
{
    private async void Print_Click(object sender, RoutedEventArgs e)
    {
        var tab = _active;
        if (tab is null) return;

        var text = tab.View.GetPrintableText();
        if (string.IsNullOrWhiteSpace(text))
        {
            SetStatus("终端没有可打印内容", true);
            return;
        }

        var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        if (lines.Length > 5000)
        {
            bool proceed = await ConfirmAsync(
                "打印内容较长",
                $"当前终端有 {lines.Length:N0} 行，打印可能需要较长时间。\n\n是否继续？",
                "继续打印");
            if (!proceed) return;
        }

        try
        {
            var dialog = new PrintDialog();
            if (dialog.ShowDialog() != true) return;

            var document = new FlowDocument
            {
                FontFamily = new FontFamily("Consolas"),
                FontSize = 9,
                PagePadding = new Thickness(36),
                // PagePadding is inside PrintableAreaWidth; adding it back to
                // ColumnWidth would push every line past the right margin.
                ColumnWidth = Math.Max(1, dialog.PrintableAreaWidth - 72)
            };
            document.PageWidth = dialog.PrintableAreaWidth;
            document.PageHeight = dialog.PrintableAreaHeight;
            document.Blocks.Add(new Paragraph(new Run(
                $"{tab.Profile.Name} · {DateTime.Now:yyyy-MM-dd HH:mm:ss}"))
            {
                FontSize = 11,
                FontWeight = FontWeights.Bold,
                Margin = new Thickness(0, 0, 0, 8)
            });

            // Split the transcript into bounded paragraphs instead of one giant
            // Run; FlowDocument paginates large blocks much more predictably.
            const int LinesPerParagraph = 200;
            for (int start = 0; start < lines.Length; start += LinesPerParagraph)
            {
                int count = Math.Min(LinesPerParagraph, lines.Length - start);
                string chunk = string.Join('\n', lines, start, count);
                document.Blocks.Add(new Paragraph(new Run(chunk))
                {
                    Margin = new Thickness(0),
                    LineHeight = 12
                });
            }

            dialog.PrintDocument(
                ((IDocumentPaginatorSource)document).DocumentPaginator,
                $"Lumen - {tab.Profile.Name}");
            SetStatus("已发送到打印机");
        }
        catch (Exception ex)
        {
            SetStatus($"打印失败：{ex.Message}", true);
        }
    }

    private void ImportSessions_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "导入会话",
            Filter = "Lumen 会话 (*.json)|*.json|所有文件|*.*",
            CheckFileExists = true
        };
        if (dialog.ShowDialog(this) != true) return;

        try
        {
            var imported = _store.Import(dialog.FileName);
            foreach (var profile in imported) _sessions.Add(profile);
            _sessionsView.Refresh();
            UpdateSessionCount();
            SetStatus($"已导入 {imported.Count} 个会话");
        }
        catch (Exception ex)
        {
            SetStatus($"导入失败：{ex.Message}", true);
        }
    }

    private void ExportSessions_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog
        {
            Title = "导出全部会话",
            Filter = "Lumen 会话 (*.json)|*.json",
            FileName = $"lumen-sessions-{DateTime.Now:yyyyMMdd}.json",
            OverwritePrompt = true
        };
        if (dialog.ShowDialog(this) != true) return;

        try
        {
            _store.Export(dialog.FileName);
            SetStatus($"已导出 {_store.Sessions.Count} 个会话");
        }
        catch (Exception ex)
        {
            SetStatus($"导出失败：{ex.Message}", true);
        }
    }

}