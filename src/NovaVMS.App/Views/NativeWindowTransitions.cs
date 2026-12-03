using System.Runtime.InteropServices;
using Avalonia.Controls;

namespace NovaVMS.App.Views;

internal static class NativeWindowTransitions
{
    private const int DwmwaTransitionsForceDisabled = 3;

    /// <summary>
    /// Turns off the desktop window manager animations shown when the window is shown, hidden or closed.
    /// </summary>
    internal static bool Disable(Window window)
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        var handle = window.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;

        if (handle == IntPtr.Zero)
        {
            return false;
        }

        var disabled = 1;

        return DwmSetWindowAttribute(handle, DwmwaTransitionsForceDisabled, ref disabled, sizeof(int)) == 0;
    }

    [DllImport("dwmapi.dll", ExactSpelling = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
}
