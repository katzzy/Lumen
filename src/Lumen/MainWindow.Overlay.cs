using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Lumen.Views;

namespace Lumen;

/// <summary>Modal overlay host: show/hide, sized dialogs and the confirm dialog.</summary>
public partial class MainWindow
{
    private void ShowOverlay(FrameworkElement content)
    {
        OverlayHost.Children.Clear();
        ApplyOverlaySize(content);
        content.HorizontalAlignment = HorizontalAlignment.Center;
        content.VerticalAlignment = VerticalAlignment.Center;
        var translate = new TranslateTransform(0, 12);
        content.RenderTransform = translate;
        OverlayHost.Children.Add(content);
        OverlayHost.Visibility = Visibility.Visible;
        OverlayHost.Opacity = 0;

        // Animate from transparent, then drop the animation: leaving it attached
        // keeps the host driven by an animation clock for the rest of the session.
        var fade = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(140));
        fade.Completed += (_, _) =>
        {
            OverlayHost.BeginAnimation(OpacityProperty, null);
            OverlayHost.Opacity = 1;
        };
        OverlayHost.BeginAnimation(OpacityProperty, fade);

        var slide = new DoubleAnimation(12, 0, TimeSpan.FromMilliseconds(180))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        slide.Completed += (_, _) =>
        {
            translate.BeginAnimation(TranslateTransform.YProperty, null);
            translate.Y = 0;
        };
        translate.BeginAnimation(TranslateTransform.YProperty, slide);

        // Move keyboard focus into the dialog. TabNavigation="Cycle" on the host
        // then keeps every key inside it instead of reaching the terminal.
        content.Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
        {
            if (OverlayHost.Visibility != Visibility.Visible) return;
            if (OverlayHost.IsKeyboardFocusWithin) return;
            if (!content.Focus())
            {
                content.MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
            }
        }));
    }

    private void HideOverlay()
    {
        OverlayHost.Visibility = Visibility.Collapsed;
        OverlayHost.Children.Clear();
        if (_active is not null)
        {
            if (_active.HexMode) _active.HexView.Focus();
            else _active.View.Focus();
        }
    }

    private async Task<bool> ConfirmAsync(string title, string message, string confirmText)
    {
        var tcs = new TaskCompletionSource<bool>();
        var view = new ConfirmView(title, message, confirmText);
        view.Confirmed += () =>
        {
            tcs.TrySetResult(true);
            HideOverlay();
        };
        view.Cancelled += () =>
        {
            tcs.TrySetResult(false);
            HideOverlay();
        };
        ShowOverlay(view);
        return await tcs.Task;
    }
}