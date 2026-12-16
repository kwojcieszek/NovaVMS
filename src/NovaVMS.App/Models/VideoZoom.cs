using Avalonia;

namespace NovaVMS.App.Models;

/// <summary>Region in fractions of the original picture, independent of stream resolution.</summary>
internal readonly record struct VideoZoom
{
    private const double MinimumSelectionSide = 6;

    public static VideoZoom FullFrame { get; } = new(new Rect(0, 0, 1, 1));

    public Rect Region { get; }

    public VideoZoom(Rect region)
    {
        Region = region;
    }

    public static Rect SelectionBounds(Rect picture, Point start, Point end)
    {
        var area = new Rect(start, end).Normalize().Intersect(picture);

        if (area.Width < MinimumSelectionSide || area.Height < MinimumSelectionSide || area == picture)
        {
            return default;
        }

        return area;
    }

    // Expand only the shorter dimension. At an edge, take the missing context
    // from the opposite side without cutting into the selected area.
    public VideoZoom ExpandToFill(Size viewport, string? aspectRatio)
    {
        if (this == FullFrame || viewport.Width <= 0 || viewport.Height <= 0)
        {
            return this;
        }

        var target = viewport.Width / viewport.Height / FullFrameRatio(viewport, aspectRatio);
        var width = Math.Min(1, Math.Max(Region.Width, Region.Height * target));
        var height = Math.Min(1, Math.Max(Region.Height, Region.Width / target));

        return Centered(Region.Center, width, height);
    }

    public Rect PictureBounds(Size viewport, string? aspectRatio)
    {
        if (viewport.Width <= 0 || viewport.Height <= 0)
        {
            return default;
        }

        var ratio = FullFrameRatio(viewport, aspectRatio) * Region.Width / Region.Height;
        var pictureWidth = Math.Min(viewport.Width, viewport.Height * ratio);
        var pictureHeight = Math.Min(viewport.Height, viewport.Width / ratio);

        return new Rect((viewport.Width - pictureWidth) / 2, (viewport.Height - pictureHeight) / 2,
            pictureWidth, pictureHeight);
    }

    public VideoZoom Select(Rect picture, Rect selection)
    {
        var area = picture.Intersect(selection);

        if (area.Width <= 0 || area.Height <= 0 || area == picture)
        {
            return this;
        }

        // Rect.Intersect recomputes the size from its edges, so a selection spanning the whole
        // picture can exceed it by a rounding error. Clamp to keep the region inside the frame.
        var width = Math.Min(1, area.Width / picture.Width * Region.Width);
        var height = Math.Min(1, area.Height / picture.Height * Region.Height);
        var left = Math.Clamp(Region.X + (area.X - picture.X) / picture.Width * Region.Width, 0, 1 - width);
        var top = Math.Clamp(Region.Y + (area.Y - picture.Y) / picture.Height * Region.Height, 0, 1 - height);

        return new VideoZoom(new Rect(left, top, width, height));
    }

    public VideoZoom ScaleAround(Point center, double factor)
    {
        var width = Math.Min(1, Region.Width / factor);
        var height = Math.Min(1, Region.Height / factor);

        return Centered(center, width, height);
    }

    public string CropGeometry(uint width, uint height)
    {
        if (this == FullFrame || width < 2 || height < 2)
        {
            return string.Empty;
        }

        var pixels = PixelRegion((int)width, (int)height);

        return FormattableString.Invariant($"{pixels.X}+{pixels.Y}+{width - pixels.Right}+{height - pixels.Bottom}");
    }

    public PixelRect PixelRegion(int width, int height)
    {
        // LibVLC 3 treats the size in WxH+X+Y as absolute right/bottom coordinates.
        // Pass the four margins instead, rounding each edge in source pixels.
        var left = Math.Min((int)Math.Round(Region.Left * width), width - 2);
        var top = Math.Min((int)Math.Round(Region.Top * height), height - 2);
        var right = Math.Max(left + 2, (int)Math.Round(Region.Right * width));
        var bottom = Math.Max(top + 2, (int)Math.Round(Region.Bottom * height));

        return new PixelRect(left, top, right - left, bottom - top);
    }

    private static double FullFrameRatio(Size viewport, string? aspectRatio)
    {
        if (aspectRatio?.Split(':') is not [var horizontal, var vertical]
            || !uint.TryParse(horizontal, out var width) || !uint.TryParse(vertical, out var height)
            || width == 0 || height == 0)
        {
            return viewport.Width / viewport.Height;
        }

        return (double)width / height;
    }

    private static VideoZoom Centered(Point center, double width, double height)
    {
        var clampedWidth = Math.Min(1, width);
        var clampedHeight = Math.Min(1, height);
        var left = Math.Clamp(center.X - clampedWidth / 2, 0, 1 - clampedWidth);
        var top = Math.Clamp(center.Y - clampedHeight / 2, 0, 1 - clampedHeight);

        return new VideoZoom(new Rect(left, top, clampedWidth, clampedHeight));
    }
}
