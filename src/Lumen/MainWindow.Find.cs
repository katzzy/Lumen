using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Lumen.Controls;

namespace Lumen;

/// <summary>Find bar: search, step through hits, close.</summary>
public partial class MainWindow
{
    private void Find_Click(object sender, RoutedEventArgs e) => ShowFind();

    private void ShowFind()
    {
        if (_active is null) return;
        FindBar.Visibility = Visibility.Visible;
        FindBox.Focus();
        FindBox.SelectAll();
        if (FindBox.Text.Length > 0) FindBox_TextChanged(FindBox, null!);
    }

    private void HideFind()
    {
        _findSearchCts?.Cancel();
        _findSearchCts = null;
        _findQuery = null;
        _findScope = null;
        if (FindBar.Visibility != Visibility.Visible) return;
        FindBar.Visibility = Visibility.Collapsed;
        _active?.View.ClearSearch();
    }

    private async void FindBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        _findSearchCts?.Cancel();
        var cts = new CancellationTokenSource();
        _findSearchCts = cts;
        var tab = _active;
        if (tab is null)
        {
            FindCount.Text = "0 项";
            return;
        }

        _findQuery = null;
        _findScope = null;
        try
        {
            await Task.Delay(150, cts.Token);
            int count = await tab.View.SetSearchAsync(FindBox.Text, cts.Token);
            if (cts.IsCancellationRequested || !ReferenceEquals(tab, _active)) return;
            FindCount.Text = $"{count} 项";
            _findQuery = FindBox.Text;
            _findScope = tab;
            if (count > 0) tab.View.FindNext(true);
        }
        catch (OperationCanceledException)
        {
            // A newer keystroke superseded this search.
        }
    }

    private async void FindPrev_Click(object sender, RoutedEventArgs e) => await FindStepAsync(false);

    private async void FindNext_Click(object sender, RoutedEventArgs e) => await FindStepAsync(true);

    /// <summary>
    /// Steps through the existing match list. Re-searching on every click reset the
    /// match index, so "next" always reported the first hit and "previous" the last.
    /// </summary>
    private async Task FindStepAsync(bool forward)
    {
        var tab = _active;
        if (tab is null) return;

        bool needsSearch =
            !ReferenceEquals(_findScope, tab) ||
            !string.Equals(_findQuery, FindBox.Text, StringComparison.Ordinal) ||
            tab.View.IsSearchStale;

        if (!needsSearch)
        {
            tab.View.FindNext(forward);
            return;
        }

        _findSearchCts?.Cancel();
        var cts = new CancellationTokenSource();
        _findSearchCts = cts;
        try
        {
            int count = await tab.View.SetSearchAsync(FindBox.Text, cts.Token);
            if (cts.IsCancellationRequested || !ReferenceEquals(tab, _active)) return;
            FindCount.Text = $"{count} 项";
            _findQuery = FindBox.Text;
            _findScope = tab;
            if (count > 0) tab.View.FindNext(forward);
        }
        catch (OperationCanceledException)
        {
            // A newer search superseded this one.
        }
    }

    private void FindClose_Click(object sender, RoutedEventArgs e)
    {
        HideFind();
        _active?.View.Focus();
    }

    private void FindBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            HideFind();
            _active?.View.Focus();
            e.Handled = true;
        }
        else if (e.Key == Key.Enter)
        {
            FindNext_Click(sender, e);
            e.Handled = true;
        }
    }
}