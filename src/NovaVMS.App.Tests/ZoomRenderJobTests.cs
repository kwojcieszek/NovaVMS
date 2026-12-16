using Avalonia;
using NovaVMS.App.Models;
using NovaVMS.App.Services;
using Xunit;

namespace NovaVMS.App.Tests;

public sealed class ZoomRenderJobTests
{
    [Fact]
    public void BufferOfARetiredJobIsReusedOnlyWhenItFits()
    {
        var first = new ZoomRenderJob(new PixelRect(0, 0, 32, 24), ZoomEffect.Laplacian);
        var second = new ZoomRenderJob(new PixelRect(4, 4, 32, 24), ZoomEffect.UnsharpMask);
        var smaller = new ZoomRenderJob(new PixelRect(0, 0, 16, 12), ZoomEffect.UnsharpMask);

        Assert.False(first.EnsureBuffer(null));

        var buffer = first.TakeBuffer();

        Assert.Empty(first.Buffer);
        Assert.False(smaller.EnsureBuffer(buffer));
        Assert.True(second.EnsureBuffer(buffer));
        Assert.Same(buffer, second.Buffer);
    }

    [Fact]
    public void JobCanBeAcquiredOnlyOnceUntilReleased()
    {
        var job = new ZoomRenderJob(new PixelRect(0, 0, 8, 8), ZoomEffect.None);

        Assert.True(job.TryAcquire());
        Assert.False(job.TryAcquire());

        job.Release();

        Assert.True(job.TryAcquire());
    }
}
