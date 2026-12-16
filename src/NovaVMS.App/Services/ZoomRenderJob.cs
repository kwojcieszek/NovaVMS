using Avalonia;
using NovaVMS.App.Models;

namespace NovaVMS.App.Services;

/// <summary>
/// One crop and effect with its own output buffer. A slow result from a previous selection cannot
/// overwrite a newly selected region or block returning to unfiltered video. The buffer belongs to
/// whoever acquired the job: the video thread while filtering, then the inference queue or the UI
/// thread until the result has been presented.
/// </summary>
internal sealed class ZoomRenderJob
{
    private int _isBusy;
    private volatile bool _isReady;

    public PixelRect Area { get; }

    public ZoomEffect Mode { get; }

    public ZoomInput? Input { get; }

    public PixelSize Size => Input?.OutputSize ?? Area.Size;

    public int[] Buffer { get; private set; } = [];

    /// <summary>True once a processed frame has been presented, so the loading preview stops.</summary>
    public bool IsReady
    {
        get => _isReady;
        set => _isReady = value;
    }

    public bool IsWarmedUp { get; set; }

    public ZoomRenderJob(PixelRect area, ZoomEffect mode)
    {
        Area = area;
        Mode = mode;
        Input = mode == ZoomEffect.Fsrcnn ? new ZoomInput(area) : null;
    }

    public bool TryAcquire()
    {
        return Interlocked.Exchange(ref _isBusy, 1) == 0;
    }

    public void Release()
    {
        Volatile.Write(ref _isBusy, 0);
    }

    /// <summary>Allocates the output buffer once, reusing <paramref name="spare"/> when it fits.</summary>
    /// <returns>True when <paramref name="spare"/> was taken.</returns>
    public bool EnsureBuffer(int[]? spare)
    {
        var length = Size.Width * Size.Height;

        if (Buffer.Length == length)
        {
            return false;
        }

        if (spare?.Length == length)
        {
            Buffer = spare;

            return true;
        }

        Buffer = GC.AllocateUninitializedArray<int>(length);

        return false;
    }

    /// <summary>Detaches the buffer of a job that will never be used again.</summary>
    public int[] TakeBuffer()
    {
        var buffer = Buffer;

        Buffer = [];

        return buffer;
    }
}
