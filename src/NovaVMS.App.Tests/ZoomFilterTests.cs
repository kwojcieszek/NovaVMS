using Avalonia;
using NovaVMS.App.Models;
using NovaVMS.App.Services;
using Xunit;

namespace NovaVMS.App.Tests;

public sealed class ZoomFilterTests
{
    [Theory]
    [InlineData(ZoomEffect.None, 140, 100)]
    [InlineData(ZoomEffect.Laplacian, 220, 100)]
    [InlineData(ZoomEffect.UnsharpMask, 170, 97)]
    [InlineData(ZoomEffect.Threshold, 162, 100)]
    public void FiltersSharpenDetailInsideAnOffsetCrop(ZoomEffect mode, int expected, int expectedCorner)
    {
        var source = Enumerable.Repeat(100 * 0x010101, 25).ToArray();
        var result = new int[9];

        source[12] = 140 * 0x010101;

        ZoomFilter.Apply(source, new PixelSize(5, 5), 5, new PixelRect(1, 1, 3, 3), result, mode);

        Assert.Equal(expected * 0x010101, result[4] & 0xffffff);
        // The crop's corner has neighbors in the full frame, including the bright center diagonally.
        Assert.Equal(expectedCorner * 0x010101, result[0] & 0xffffff);
        Assert.All(result, pixel => Assert.Equal(255, pixel >>> 24));
    }

    [Fact]
    public void ThresholdLeavesSmallVariationsUntouched()
    {
        var source = Enumerable.Repeat(100 * 0x010101, 9).ToArray();
        var result = new int[9];

        source[4] = 104 * 0x010101;

        ZoomFilter.Apply(source, new PixelSize(3, 3), 3, new PixelRect(0, 0, 3, 3), result, ZoomEffect.Threshold);

        Assert.Equal(source, result.Select(pixel => pixel & 0xffffff));
    }

    [Fact]
    public void FrameBorderStaysUnfilteredWhileTheCropEdgeIsSharpened()
    {
        var source = Enumerable.Repeat(100 * 0x010101, 16).ToArray();
        var result = new int[4];

        source[5] = 140 * 0x010101;

        ZoomFilter.Apply(source, new PixelSize(4, 4), 4, new PixelRect(0, 0, 2, 2), result, ZoomEffect.Laplacian);

        Assert.Equal(100 * 0x010101, result[0] & 0xffffff);
        Assert.Equal(220 * 0x010101, result[3] & 0xffffff);
    }
}
