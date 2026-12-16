using Avalonia.Controls;
using Avalonia.Input;

namespace NovaVMS.App.Views;

/// <summary>A video input surface, never an owner for application dialogs.</summary>
internal sealed class VideoOverlayWindow : Window
{
    public VideoOverlayWindow()
    {
        // The overlay follows its tile; a fade when it is closed, e.g. on leaving a settings page,
        // would show the tile disappearing over the next page.
        NativeWindowTransitions.Disable(this);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);

        // The overlay is a separate input root and may hold the keyboard focus after a click
        // on the video. Keys its own controls do not use must reach the grid's window.
        if (e.Handled || Owner is not Window owner)
        {
            return;
        }

        var forwarded = new KeyEventArgs
        {
            RoutedEvent = KeyDownEvent,
            Key = e.Key,
            KeyModifiers = e.KeyModifiers,
            PhysicalKey = e.PhysicalKey,
            KeySymbol = e.KeySymbol,
            KeyDeviceType = e.KeyDeviceType
        };

        owner.RaiseEvent(forwarded);

        e.Handled = forwarded.Handled;
    }
}
