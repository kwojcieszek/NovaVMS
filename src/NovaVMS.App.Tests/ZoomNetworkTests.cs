using Avalonia;
using NovaVMS.App.Services;
using Xunit;

namespace NovaVMS.App.Tests;

public sealed class ZoomNetworkTests
{
    [Fact]
    public void FsrcnnDoublesTheSelectedRegionAndPreservesColor()
    {
        const int scale = 2;
        var area = new PixelRect(5, 6, 48, 36);
        var input = new ZoomInput(area);
        var pixels = new int[64 * 48];
        for (var y = area.Y; y < area.Bottom; y++)
        {
            Array.Fill(pixels, 0xC05030, y * 64 + area.X, area.Width);
        }

        input.Capture(pixels, 64, 0);
        Assert.Equal(new PixelSize(48 * scale, 36 * scale), input.OutputSize);
        var output = new int[48 * 36 * scale * scale];
        using var network = new ZoomNetwork();
        network.Process(input, output);
        var center = output[18 * scale * input.OutputSize.Width + 24 * scale];
        Assert.Equal(255, center >>> 24);
        Assert.InRange((center >> 16) & 255, 155, 225);
        Assert.InRange((center >> 8) & 255, 45, 115);
        Assert.InRange(center & 255, 15, 85);
    }
}
