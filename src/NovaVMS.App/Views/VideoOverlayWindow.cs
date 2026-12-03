using Avalonia.Controls;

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
}
