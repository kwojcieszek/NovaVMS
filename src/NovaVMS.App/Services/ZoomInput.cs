using Avalonia;

namespace NovaVMS.App.Services;

/// <summary>One RGB crop in FSRCNN input order (NCHW).</summary>
internal sealed class ZoomInput
{
    private const int Scale = 2;
    private const double MaximumSide = 640;

    private readonly PixelRect _area;
    private readonly PixelSize _size;

    public float[] Data { get; }

    public long[] Shape { get; }

    public PixelSize OutputSize { get; }

    public ZoomInput(PixelRect area)
    {
        _area = area;

        var factor = Math.Min(1, MaximumSide / Math.Max(area.Width, area.Height));

        _size = new PixelSize(Math.Max(1, (int)Math.Round(factor * area.Width)),
            Math.Max(1, (int)Math.Round(factor * area.Height)));
        Shape = [1, 3, _size.Height, _size.Width];
        Data = new float[3 * _size.Width * _size.Height];
        OutputSize = new PixelSize(Scale * _size.Width, Scale * _size.Height);
    }

    /// <summary>Area-averages the crop of an RV32 frame into the normalized input planes.</summary>
    public void Capture(int[] pixels, int stride, int offset)
    {
        var plane = _size.Width * _size.Height;
        var index = 0;

        for (var y = 0; y < _size.Height; y++)
        {
            var startY = _area.Y + y * _area.Height / _size.Height;
            var endY = _area.Y + (y + 1) * _area.Height / _size.Height;

            for (var x = 0; x < _size.Width; x++, index++)
            {
                var startX = _area.X + x * _area.Width / _size.Width;
                var endX = _area.X + (x + 1) * _area.Width / _size.Width;

                CaptureBlock(pixels, stride, offset, startX, endX, startY, endY, index, plane);
            }
        }
    }

    private void CaptureBlock(int[] pixels, int stride, int offset, int startX, int endX, int startY, int endY,
        int index, int plane)
    {
        var red = 0;
        var green = 0;
        var blue = 0;

        for (var row = startY; row < endY; row++)
        {
            var source = offset + row * stride;

            for (var column = startX; column < endX; column++)
            {
                var pixel = pixels[source + column];

                red += (pixel >> 16) & 255;
                green += (pixel >> 8) & 255;
                blue += pixel & 255;
            }
        }

        var divisor = 255f * (endX - startX) * (endY - startY);

        Data[index] = red / divisor;
        Data[index + plane] = green / divisor;
        Data[index + 2 * plane] = blue / divisor;
    }
}
