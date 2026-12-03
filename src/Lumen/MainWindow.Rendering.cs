using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Threading;
using Lumen.Core;

namespace Lumen;

public partial class MainWindow
{
    private readonly DispatcherTimer render = new(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(16) };
    private Session? displayedSession;
    private const int RefreshStopped = 0;
    private const int RefreshRunning = 1;
    private const int RefreshPending = 2;
    private int refreshState;
    private readonly record struct SessionStatus(SessionProfile Profile, bool Demo, SessionState State,
        bool Hex, bool Locked, string Detail, string Feedback, string? LogError);
    private SessionStatus? displayedStatus;
    private long displayedReceived = -1;
    private TransferProgress? displayedProgress;
    private bool changingScroll;

    private void BindTerminal(Workspace tab)
    {
        if (displayedSession != tab.Session)
        {
            if (displayedSession is not null) displayedSession.Changed -= RequestRefresh;
            displayedSession = tab.Session;
            displayedSession.Changed += RequestRefresh;
        }
        Console.Bind(tab.Session, tab.Hex, tab.Profile.Highlights, tab.Offset);
    }

    private void RequestRefresh()
    {
        // Changes can arrive from a transport thread. Only the idle-to-pending transition starts the UI timer.
        if (Interlocked.Exchange(ref refreshState, RefreshPending) != RefreshStopped) return;
        Dispatcher.InvokeAsync(() => { if (!closing) render.Start(); }, DispatcherPriority.Input);
    }

    private void RenderPending(object? sender, EventArgs args)
    {
        if (Interlocked.CompareExchange(ref refreshState, RefreshRunning, RefreshPending) == RefreshPending)
            Refresh();
        else if (Interlocked.CompareExchange(ref refreshState, RefreshStopped, RefreshRunning) == RefreshRunning)
            render.Stop();
    }

    private void Refresh(bool force = false)
    {
        if (active is not { } tab || closing) return;
        if (Console.UpdateViewport(force)) SyncScroll();
        UpdateRemoteFilesButton(tab);
        var session = tab.Session;
        var state = session.State;
        long received = session.Received;
        DrawPrompt(tab);
        bool showStart = state == SessionState.Offline && received == 0 && tab.IsStart && tab.Input.Mode == PromptMode.None;
        EmptyState.Visibility = showStart ? Visibility.Visible : Visibility.Collapsed;
        StatusBar.Visibility = showStart ? Visibility.Collapsed : Visibility.Visible;
        var status = new SessionStatus(tab.Profile, tab.Demo, state, tab.Hex, session.Locked, session.Detail, tab.Feedback, session.LogError);
        if (displayedStatus != status)
        {
            displayedStatus = status;
            UpdateStatus(status);
        }
        if (displayedReceived != received)
        {
            displayedReceived = received;
            Counters.Text = $"RX {received:N0} B";
        }
        UpdateTransferBar(tab.Transfer is null ? null : tab.Progress);
    }

    private void UpdateTransferBar(TransferProgress? progress)
    {
        if (displayedProgress == progress) return;
        displayedProgress = progress;
        TransferBar.Visibility = progress is null ? Visibility.Collapsed : Visibility.Visible;
        if (progress is null) return;
        TransferProgressBar.IsIndeterminate = progress.Total is null;
        TransferProgressBar.Maximum = Math.Max(1, progress.Total ?? 1);
        TransferProgressBar.Value = Math.Min(TransferProgressBar.Maximum, progress.Bytes);
        TransferText.Text = $"{progress.Bytes:N0} B · {progress.Retries} retries";
    }

    private void UpdateStatus(SessionStatus values)
    {
        var (profile, demo, state, hex, locked, detail, feedback, logError) = values;
        string target = profile.Ssh is { } endpoint ? "SSH " + endpoint.Display : demo ? "Memory loopback" : profile.Port;
        if (profile.Ssh is null && !demo && profile.Port.Length != 0)
        {
            var settings = profile.Settings;
            string stop = settings.StopBits switch { StopBits.OneAndHalf => "1.5", StopBits.Two => "2", _ => "1" };
            target += $" · {settings.Baud} baud · {settings.DataBits}{settings.Parity.ToString()[0]}{stop}";
        }
        string status = state == SessionState.Online ? $"Connected · {target} · {profile.Encoding}" :
            target.Length == 0 ? state.ToString() : $"{state} · {target}";
        if (hex) status += " · Hex";
        if (locked) status += " · Locked";
        string details = string.Join("   ·   ", new[] { detail, feedback, logError }
            .Where(x => !string.IsNullOrWhiteSpace(x)));
        string message = details.Length == 0 ? status : status + "   ·   " + details;
        string tone = state switch
        {
            SessionState.Online => "Online",
            SessionState.Connecting or SessionState.Retrying => "Warning",
            _ when detail.Length > 0 => "Error",
            _ => "Muted"
        };
        if (!Equals(StatusDot.Tag, tone))
        {
            StatusDot.Tag = tone;
            StatusDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, tone);
        }
        if (Status.Text != message)
        {
            Status.Text = message;
            if (AutomationPeer.ListenerExists(AutomationEvents.LiveRegionChanged))
                UIElementAutomationPeer.CreatePeerForElement(Status)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
        }
    }

    private void SyncScroll()
    {
        if (changingScroll || Scroll is null) return;
        changingScroll = true;
        try
        {
            var (first, last) = Console.Bounds();
            Scroll.Minimum = first;
            Scroll.Maximum = last;
            Scroll.ViewportSize = Console.VisibleRows;
            Scroll.LargeChange = Console.VisibleRows;
            Scroll.Value = Console.Offset;
            Scroll.Visibility = first == last ? Visibility.Hidden : Visibility.Visible;
        }
        finally { changingScroll = false; }
    }

    private void ScrollChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!changingScroll && Console is not null) Console.ScrollTo((long)e.NewValue);
    }
}
