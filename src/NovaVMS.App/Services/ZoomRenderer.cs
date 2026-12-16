using System.Diagnostics;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using LibVLCSharp.Shared;
using NovaVMS.App.Models;

namespace NovaVMS.App.Services;

/// <summary>Software video output used only while inspecting a zoomed camera.</summary>
internal sealed class ZoomRenderer : IDisposable
{
    private const int PlaneAlignment = 32;
    private const int RowAlignmentPixels = 8;

    private static readonly TimeSpan WarmUpLimit = TimeSpan.FromSeconds(1);
    private static readonly Vector Dpi = new(96, 96);

    private readonly int _width;
    private readonly int _height;
    private readonly int _stride;
    private readonly int _offset;
    private readonly int[] _pixels;
    private readonly Action<WriteableBitmap, bool> _present;
    private readonly Action _failed;
    private readonly AsyncWorkQueue _inference = new();
    private readonly ZoomNetwork _network = new();
    private int _previewPending;
    private int[] _preview = [];
    private int[]? _spareBuffer;
    private volatile ZoomRenderJob? _job;
    private WriteableBitmap? _bitmap;

    public PixelSize FrameSize => new(_width, _height);

    public ZoomRenderer(MediaPlayer player, PixelSize frameSize, Action<WriteableBitmap, bool> present, Action failed)
    {
        _width = frameSize.Width;
        _height = frameSize.Height;
        _present = present;
        _failed = failed;

        // LibVLC requires a 32-byte aligned plane. Leave room for the first aligned
        // pixel and pad each row to a multiple of eight 32-bit pixels.
        _stride = (_width + RowAlignmentPixels - 1) & ~(RowAlignmentPixels - 1);
        _pixels = GC.AllocateUninitializedArray<int>(checked(_stride * _height + RowAlignmentPixels - 1), pinned: true);

        var address = Marshal.UnsafeAddrOfPinnedArrayElement(_pixels, 0);

        _offset = (int)((-address.ToInt64()) & (PlaneAlignment - 1)) / sizeof(int);

        player.SetVideoFormat("RV32", (uint)_width, (uint)_height, (uint)_stride * sizeof(int));
        player.SetVideoCallbacks(Lock, Unlock, null);
    }

    /// <summary>True when a frame of <paramref name="size"/> fits the software buffer.</summary>
    public static bool CanRender(PixelSize size)
    {
        var length = ((ulong)size.Width + RowAlignmentPixels) * (ulong)size.Height + RowAlignmentPixels;

        return size.Width >= 2 && size.Height >= 2 && length <= (ulong)Array.MaxLength;
    }

    public void Update(VideoZoom zoom, ZoomEffect mode)
    {
        var area = zoom.PixelRegion(_width, _height);

        if (_job is { } current && current.Area == area && current.Mode == mode)
        {
            return;
        }

        var previous = _job;

        _job = new ZoomRenderJob(area, mode);

        if (previous is null)
        {
            return;
        }

        Retire(previous);

        if (previous.Input is not null && mode != ZoomEffect.Fsrcnn)
        {
            _ = _inference.RunAsync(_network.Dispose);
        }
    }

    public void Dispose()
    {
        var job = _job;

        _job = null;

        if (job is not null)
        {
            Retire(job);
        }

        _ = _inference.RunAsync(_network.Dispose);
        _bitmap?.Dispose();
        _bitmap = null;
    }

    private static void CopyPixels(int[] pixels, PixelSize size, WriteableBitmap bitmap)
    {
        using var buffer = bitmap.Lock();

        if (buffer.RowBytes == size.Width * sizeof(int))
        {
            Marshal.Copy(pixels, 0, buffer.Address, size.Width * size.Height);

            return;
        }

        for (var y = 0; y < size.Height; y++)
        {
            Marshal.Copy(pixels, y * size.Width, buffer.Address + y * buffer.RowBytes, size.Width);
        }
    }

    private IntPtr Lock(IntPtr opaque, IntPtr planes)
    {
        Marshal.WriteIntPtr(planes, Marshal.UnsafeAddrOfPinnedArrayElement(_pixels, _offset));

        return IntPtr.Zero;
    }

    private void Unlock(IntPtr opaque, IntPtr picture, IntPtr planes)
    {
        // Never queue a backlog of old frames if the UI is still presenting the previous one.
        if (_job is not { } job)
        {
            return;
        }

        var acquired = job.TryAcquire();

        try
        {
            if (!acquired)
            {
                if (!job.IsReady && job.Input is not null)
                {
                    PreviewWhileLoading(job);
                }

                return;
            }

            UseSpareBuffer(job);

            if (job.Input is { } input)
            {
                input.Capture(_pixels, _stride, _offset);
                _ = _inference.RunAsync(() => Enhance(job, input));

                return;
            }

            ZoomFilter.Apply(_pixels, FrameSize, _stride, job.Area, job.Buffer, job.Mode, _offset);
            Dispatcher.UIThread.Post(() => Present(job), DispatcherPriority.Render);
        }
        catch (Exception exception)
        {
            // No managed exception may escape a native video callback.
            if (acquired)
            {
                Finish(job);
            }
            else
            {
                Volatile.Write(ref _previewPending, 0);
            }

            UnhandledExceptionLogger.Log("Zoom filter", exception);
        }
    }

    private void UseSpareBuffer(ZoomRenderJob job)
    {
        var spare = Interlocked.Exchange(ref _spareBuffer, null);

        if (!job.EnsureBuffer(spare) && spare is not null)
        {
            Interlocked.CompareExchange(ref _spareBuffer, spare, null);
        }
    }

    private void PreviewWhileLoading(ZoomRenderJob job)
    {
        if (Interlocked.Exchange(ref _previewPending, 1) != 0)
        {
            return;
        }

        var area = job.Area;

        if (_preview.Length < area.Width * area.Height)
        {
            _preview = new int[area.Width * area.Height];
        }

        ZoomFilter.Apply(_pixels, FrameSize, _stride, area, _preview, ZoomEffect.None, _offset);
        Dispatcher.UIThread.Post(() => Present(job, preview: true), DispatcherPriority.Render);
    }

    private void Enhance(ZoomRenderJob job, ZoomInput input)
    {
        if (job != _job)
        {
            Recycle(job);

            return;
        }

        try
        {
            var start = Stopwatch.GetTimestamp();

            _network.Process(input, job.Buffer);

            // DirectML may compile shaders for several seconds on the first frame.
            // Do not jump back to that old frame after showing a live preview.
            if (!job.IsWarmedUp)
            {
                job.IsWarmedUp = true;

                if (Stopwatch.GetElapsedTime(start) > WarmUpLimit)
                {
                    Finish(job);

                    return;
                }
            }

            Dispatcher.UIThread.Post(() => Present(job), DispatcherPriority.Render);
        }
        catch (Exception exception)
        {
            // The job stays acquired, so a failing model is not run again for every frame.
            UnhandledExceptionLogger.Log("Zoom super-resolution", exception);
            Dispatcher.UIThread.Post(() =>
            {
                if (job == _job)
                {
                    _failed();
                }
            });
        }
    }

    private void Present(ZoomRenderJob job, bool preview = false)
    {
        try
        {
            if (job != _job || (preview && job.IsReady))
            {
                return;
            }

            var size = preview ? job.Area.Size : job.Size;
            var pixels = preview ? _preview : job.Buffer;
            var bitmap = EnsureBitmap(size);

            CopyPixels(pixels, size, bitmap);

            job.IsReady = !preview;
            _present(bitmap, preview);
        }
        finally
        {
            if (preview)
            {
                Volatile.Write(ref _previewPending, 0);
            }
            else
            {
                Finish(job);
            }
        }
    }

    private WriteableBitmap EnsureBitmap(PixelSize size)
    {
        if (_bitmap is { } bitmap && bitmap.PixelSize == size)
        {
            return bitmap;
        }

        _bitmap?.Dispose();
        _bitmap = new WriteableBitmap(size, Dpi, PixelFormat.Bgra8888, AlphaFormat.Opaque);

        return _bitmap;
    }

    // A job that is no longer current gives its buffer to the next one instead of releasing it.
    private void Finish(ZoomRenderJob job)
    {
        if (job != _job)
        {
            Recycle(job);

            return;
        }

        job.Release();
    }

    private void Retire(ZoomRenderJob job)
    {
        if (job.TryAcquire())
        {
            Recycle(job);
        }
    }

    private void Recycle(ZoomRenderJob job)
    {
        var buffer = job.TakeBuffer();

        if (buffer.Length > 0)
        {
            Volatile.Write(ref _spareBuffer, buffer);
        }
    }
}
