using Avalonia;
using NovaVMS.App.Models;
using Xunit;

namespace NovaVMS.App.Tests;

public sealed class VideoZoomTests
{
    [Theory]
    [InlineData(350, 150, 100, 300, "200+150+200+150")]
    [InlineData(200, 250, 400, 100, "200+150+200+150")]
    [InlineData(750, 300, 50, 300, "400+300+0+0")]
    [InlineData(0, 0, 400, 50, "0+0+400+300")]
    public void AddsContextAroundSelectionAndShiftsAtEdges(int x, int y, int width, int height, string margins)
    {
        var viewport = new Size(800, 600);
        var selected = VideoZoom.FullFrame.Select(new Rect(viewport), new Rect(x, y, width, height));
        var displayed = selected.ExpandToFill(viewport, "4:3");
        Assert.Equal(margins, displayed.CropGeometry(800, 600));
        Assert.Equal(new Rect(viewport), displayed.PictureBounds(viewport, "4:3"));
    }

    [Fact]
    public void WideCameraAddsVerticalContextToFillSquareWindowUpToCameraBounds()
    {
        var viewport = new Size(600, 600);
        var selected = new VideoZoom(new Rect(0.25, 0.25, 0.5, 0.5));
        Assert.Equal("480+60+480+60", selected.ExpandToFill(viewport, "16:9").CropGeometry(1920, 1080));
        var wide = new VideoZoom(new Rect(0.125, 0.25, 0.75, 0.5));
        Assert.Equal("240+0+240+0", wide.ExpandToFill(viewport, "16:9").CropGeometry(1920, 1080));
    }

    [Fact]
    public void SelectionExcludesBlackBarsAndTracksTheSameRegionAcrossResolutions()
    {
        var full = VideoZoom.FullFrame;
        var picture = full.PictureBounds(new Size(800, 600), "16:9");
        Assert.Equal(new Rect(0, 75, 800, 450), picture);

        var area = VideoZoom.SelectionBounds(picture, new Point(850, 600), new Point(400, 300));
        var zoom = full.Select(picture, area);
        Assert.Equal("320+180+0+0", zoom.CropGeometry(640, 360));
        Assert.Equal("960+540+0+0", zoom.CropGeometry(1920, 1080));
        Assert.Equal(string.Empty, full.CropGeometry(1920, 1080));
    }

    [Fact]
    public void SecondZoomUsesTheDisplayedCropAndItsOwnProportions()
    {
        var size = new Size(800, 600);
        var picture = VideoZoom.FullFrame.PictureBounds(size, "4:3");
        var first = VideoZoom.FullFrame.Select(picture, new Rect(200, 0, 400, 600));
        var cropped = first.PictureBounds(size, "4:3");
        Assert.Equal(new Rect(200, 0, 400, 600), cropped);

        var next = first.Select(cropped, new Rect(300, 150, 200, 300));
        Assert.Equal("300+150+300+150", next.CropGeometry(800, 600));
    }

    [Fact]
    public void ZoomOutAtTheEdgeKeepsTheOriginalCenterForZoomingBackIn()
    {
        var selected = new VideoZoom(new Rect(0.5, 0.5, 0.5, 0.5));
        var center = selected.Region.Center;
        var wider = selected.ScaleAround(center, 0.8);
        Assert.Equal("24+18+0+0", wider.CropGeometry(64, 48));
        Assert.Equal(selected, wider.ScaleAround(center, 1.25));
    }

    [Fact]
    public void OffCenterSelectionUsesFourIndependentMargins()
    {
        var picture = new Rect(0, 0, 640, 480);
        var zoom = VideoZoom.FullFrame.Select(picture, new Rect(120, 80, 200, 160));
        Assert.Equal("12+8+32+24", zoom.CropGeometry(64, 48));
    }

    [Fact]
    public void ClicksAndDragsOutsideThePictureKeepTheCurrentZoom()
    {
        var zoom = new VideoZoom(new Rect(0.25, 0.25, 0.5, 0.5));
        var picture = zoom.PictureBounds(new Size(800, 600), "1:1");
        Assert.Equal(default, VideoZoom.SelectionBounds(picture, new Point(200, 200), new Point(202, 203)));
        Assert.Equal(default, VideoZoom.SelectionBounds(picture, new Point(10, 10), new Point(90, 210)));
        Assert.Equal(default, VideoZoom.SelectionBounds(picture, picture.TopLeft, picture.BottomRight));
    }

    [Fact]
    public void SelectionAcrossTheWholePictureStaysInsideTheFrame()
    {
        var random = new Random(1);

        for (var i = 0; i < 2000; i++)
        {
            var picture = new Rect(random.NextDouble() * 200, random.NextDouble() * 50,
                300 + random.NextDouble() * 900, 200 + random.NextDouble() * 500);
            var strip = VideoZoom.SelectionBounds(picture, new Point(picture.X - 5, picture.Y + 20),
                new Point(picture.Right + 5, picture.Y + 60));
            var column = VideoZoom.SelectionBounds(picture, new Point(picture.X + 20, picture.Y - 5),
                new Point(picture.X + 60, picture.Bottom + 5));

            foreach (var selection in new[] { strip, column })
            {
                var zoom = VideoZoom.FullFrame.Select(picture, selection);
                var displayed = zoom.ExpandToFill(new Size(1600, 900), "16:9");

                Assert.InRange(zoom.Region.Left, 0, 1);
                Assert.InRange(zoom.Region.Top, 0, 1);
                Assert.InRange(zoom.Region.Right, 0, 1);
                Assert.InRange(zoom.Region.Bottom, 0, 1);
                Assert.InRange(displayed.Region.Right, 0, 1);
                Assert.InRange(displayed.Region.Bottom, 0, 1);
            }
        }
    }
}
