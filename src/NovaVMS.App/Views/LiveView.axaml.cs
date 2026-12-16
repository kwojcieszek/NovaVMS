using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using NovaVMS.App.ViewModels;

namespace NovaVMS.App.Views;

public partial class LiveView : UserControl
{
    private WindowState _lastWindowState = WindowState.Maximized;

    public LiveView()
    {
        InitializeComponent();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);

        if (e.Root is Window owner)
        {
            owner.AddHandler(KeyDownEvent, OnOwnerKeyDown, RoutingStrategies.Tunnel);
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (e.Root is Window owner)
        {
            owner.RemoveHandler(KeyDownEvent, OnOwnerKeyDown);
        }

        base.OnDetachedFromVisualTree(e);
    }

    // Tunnel, so Escape restores the split before the window leaves full screen or video-only mode.
    // A text box keeps Escape for itself.
    private void OnOwnerKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || e.Source is TextBox || !IsEffectivelyVisible
            || DataContext is not LiveViewViewModel { IsMaximized: true } live)
        {
            return;
        }

        live.RestoreLayout();

        e.Handled = true;
    }

    private void OnFullScreenClick(object? sender, RoutedEventArgs e)
    {
        if (TopLevel.GetTopLevel(this) is not Window window)
        {
            return;
        }

        if (window.WindowState != WindowState.FullScreen)
        {
            _lastWindowState = window.WindowState;
        }

        window.WindowState = window.WindowState == WindowState.FullScreen
            ? _lastWindowState
            : WindowState.FullScreen;
    }
}
