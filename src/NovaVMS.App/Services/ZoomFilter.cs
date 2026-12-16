using Avalonia;
using NovaVMS.App.Models;

namespace NovaVMS.App.Services;

/// <summary>Luminance sharpening of a crop taken from a full RV32 frame.</summary>
internal static class ZoomFilter
{
    // RV32 leaves the high byte unspecified. The transparent overlay needs opaque BGRA.
    private const int Opaque = unchecked((int)0xff000000);

    private const int ParallelPixelCount = 256 * 256;
    private const int NoiseThreshold = 8;

    /// <summary>
    /// Filters <paramref name="area"/> of a frame into <paramref name="output"/>. Pixels next to the crop
    /// edges use their neighbors from the full frame; only the frame's own border stays unfiltered.
    /// </summary>
    internal static void Apply(int[] source, PixelSize frame, int stride, PixelRect area, int[] output,
        ZoomEffect mode, int offset = 0)
    {
        if (area.Width * area.Height < ParallelPixelCount)
        {
            for (var row = 0; row < area.Height; row++)
            {
                FilterRow(source, frame, stride, area, output, mode, offset, row);
            }

            return;
        }

        Parallel.For(0, area.Height, row => FilterRow(source, frame, stride, area, output, mode, offset, row));
    }

    private static void FilterRow(int[] source, PixelSize frame, int stride, PixelRect area, int[] output,
        ZoomEffect mode, int offset, int row)
    {
        var y = area.Y + row;
        var input = offset + y * stride + area.X;
        var target = row * area.Width;
        var canFilterRow = mode != ZoomEffect.None && y > 0 && y < frame.Height - 1;

        for (var column = 0; column < area.Width; column++)
        {
            var x = area.X + column;
            var color = source[input + column];

            if (!canFilterRow || x == 0 || x >= frame.Width - 1)
            {
                output[target + column] = Opaque | color;

                continue;
            }

            var correction = Correction(source, input + column, stride, mode);

            output[target + column] = Opaque | (Adjust(color >> 16, correction) << 16)
                | (Adjust(color >> 8, correction) << 8) | Adjust(color, correction);
        }
    }

    // Apply the same luminance correction to all three channels to avoid colored outlines.
    private static int Correction(int[] source, int index, int stride, ZoomEffect mode)
    {
        var center = Luma(source[index]);
        var adjacent = Luma(source[index - 1]) + Luma(source[index + 1])
            + Luma(source[index - stride]) + Luma(source[index + stride]);

        if (mode == ZoomEffect.Laplacian)
        {
            return (4 * center - adjacent) / 2;
        }

        // Separable [1 2 1] Gaussian kernel, evaluated in a single pass.
        var corners = Luma(source[index - stride - 1]) + Luma(source[index - stride + 1])
            + Luma(source[index + stride - 1]) + Luma(source[index + stride + 1]);
        var detail = center - ((4 * center + 2 * adjacent + corners + 8) >> 4);

        if (mode != ZoomEffect.Threshold)
        {
            return detail;
        }

        return Math.Sign(detail) * Math.Max(0, Math.Abs(detail) - NoiseThreshold);
    }

    private static int Luma(int pixel)
    {
        return (77 * ((pixel >> 16) & 255) + 150 * ((pixel >> 8) & 255) + 29 * (pixel & 255)) >> 8;
    }

    private static int Adjust(int channel, int correction)
    {
        return Math.Clamp((channel & 255) + correction, 0, 255);
    }
}
