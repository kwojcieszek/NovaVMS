using Avalonia.Platform;
using LibVLCSharp.Avalonia;

namespace NovaVMS.App.Views;

// Layout must not query a VLC player that may be stopping on a worker thread.
public sealed class TileVideoView : VideoView
{
    internal IntPtr SurfaceHandle { get; private set; }

    protected override IPlatformHandle CreateNativeControlCore(IPlatformHandle parent)
    {
        var control = base.CreateNativeControlCore(parent);
        SurfaceHandle = control.Handle;
        return control;
    }

    protected override void DestroyNativeControlCore(IPlatformHandle control)
    {
        SurfaceHandle = IntPtr.Zero;
        base.DestroyNativeControlCore(control);
    }
}
