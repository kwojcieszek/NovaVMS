using System.Diagnostics;

namespace NovaVMS.App.Services;

/// <summary>
/// Ends the process when closing the application does not finish in time, for example when a device
/// connection or a native player never returns from its stop call.
/// </summary>
internal static class ShutdownWatchdog
{
    private static readonly TimeSpan LogFlushTimeout = TimeSpan.FromSeconds(2);
    private static int _armed;

    /// <summary>
    /// Starts the deadline for the whole shutdown. It runs on its own thread, so it also fires
    /// when the UI thread or the thread pool is blocked.
    /// </summary>
    public static void Arm(TimeSpan deadline)
    {
        if (Interlocked.Exchange(ref _armed, 1) != 0)
        {
            return;
        }

        var thread = new Thread(() =>
        {
            Thread.Sleep(deadline);

            Terminate($"Application shutdown did not finish within {deadline.TotalSeconds:0} s");
        })
        {
            IsBackground = true,
            Name = "Shutdown watchdog"
        };

        thread.Start();
    }

    /// <summary>
    /// Logs the reason and ends the process without waiting for native libraries to unload.
    /// </summary>
    public static void Terminate(string reason)
    {
        try
        {
            UnhandledExceptionLogger.Log("Forced application exit", new TimeoutException(reason));

            UnhandledExceptionLogger.FlushAsync().Wait(LogFlushTimeout);
        }
        finally
        {
            // Environment.Exit would run library unload handlers, which may wait for the stuck connection.
            Process.GetCurrentProcess().Kill();
        }
    }
}
