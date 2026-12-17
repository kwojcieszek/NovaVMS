using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Threading;
using Avalonia.VisualTree;
using LibVLCSharp.Shared;
using NovaVMS.App.Models;
using NovaVMS.App.Services;
using NovaVMS.App.ViewModels;
using NovaVMS.App.Views;
using NovaVMS.Core.Models;
using NovaVMS.Infrastructure.Storage;
using Xunit;

namespace NovaVMS.App.Tests;

[Collection("Tile attachment")]
public sealed class VideoTilePointerTests
{
    [AvaloniaFact]
    public async Task IdleResumeRestoresMaximizedCameraAndRespectsManualPause()
    {
        await using var scene = await Scene.CreateAsync();
        var live = scene.Live;
        var tile = live.Tiles[0];

        await StartVideoAsync(tile);

        var camera = tile.Camera;

        live.ToggleMaximize(tile);
        live.SetIdle(true);

        Assert.True(live.IsPaused);
        Assert.All(live.Tiles, item => Assert.False(item.IsVisibleInGrid));

        live.SetIdle(false);

        Assert.False(live.IsPaused);
        Assert.Same(tile, Assert.Single(live.Tiles, item => item.IsVisibleInGrid));
        Assert.Same(camera, tile.Camera);

        await WaitUntilAsync(() => !tile.IsVideoCovered && tile.PrimaryPlayer!.Time > 0);

        live.TogglePauseCommand.Execute(null);
        live.SetIdle(true);
        live.SetIdle(false);

        Assert.True(live.IsPaused);

        live.TogglePauseCommand.Execute(null);

        Assert.False(live.IsPaused);
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EscapeRestoresPreviousSplitBeforeLeavingFullScreen(bool fromOverlay)
    {
        await using var scene = await Scene.CreateAsync();
        var layout = scene.Live.SelectedLayout;
        scene.Owner.Content = null;
        scene.Owner.Content = new LiveView { Content = scene.View, DataContext = scene.Live };
        scene.Owner.WindowState = WindowState.FullScreen;
        scene.Live.IsVideoOnly = true;
        Dispatcher.UIThread.RunJobs();

        var overlay = Assert.IsType<VideoOverlayWindow>(Assert.Single(scene.Owner.OwnedWindows));
        for (var i = 0; i < 2; i++)
        {
            overlay.MouseDown(new Point(80, 80), MouseButton.Left);
            overlay.MouseUp(new Point(80, 80), MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
        }

        Assert.True(scene.Live.IsMaximized);
        var input = fromOverlay ? overlay : scene.Owner;
        if (!fromOverlay)
        {
            scene.View.FindControl<Button>("HeaderButton")!.Focus();
        }

        input.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
        input.KeyRelease(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
        Dispatcher.UIThread.RunJobs();

        Assert.False(scene.Live.IsMaximized);
        Assert.Same(layout, scene.Live.SelectedLayout);
        Assert.All(scene.Live.Tiles, tile => Assert.True(tile.IsVisibleInGrid));
        Assert.Equal(WindowState.FullScreen, scene.Owner.WindowState);
        Assert.True(scene.Live.IsVideoOnly);
    }

    [AvaloniaFact]
    public async Task SplitDisablesSelectionAndRestoresFullFrameAfterMaximizing()
    {
        await using var scene = await Scene.CreateAsync();
        var tile = scene.Live.Tiles[0];
        var window = Assert.IsType<VideoOverlayWindow>(TopLevel.GetTopLevel(scene.Overlay));
        await StartVideoAsync(tile);
        var picture = tile.GetPictureBounds(scene.Overlay.Bounds.Size);
        var selection = scene.Overlay.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "ZoomSelection");

        Assert.False(tile.CanZoom);
        Assert.Null(tile.HeaderTip);
        window.MouseDown(picture.Center, MouseButton.Left);
        window.MouseMove(picture.BottomRight);
        Assert.False(selection.IsVisible);
        window.MouseUp(picture.BottomRight, MouseButton.Left);
        Assert.False(tile.IsZoomed);

        scene.Live.ToggleMaximize(tile);
        Assert.True(tile.CanZoom);
        tile.ZoomTo(picture, new Rect(picture.TopLeft, picture.Center));
        await WaitUntilAsync(() => tile.PrimaryPlayer!.CropGeometry == "0+0+32+24");
        scene.Live.RestoreLayout();
        Assert.False(tile.CanZoom);
        Assert.False(tile.IsZoomed);
        tile.ZoomTo(picture, new Rect(picture.TopLeft, picture.Center));
        Assert.False(tile.IsZoomed);
        await WaitUntilAsync(() => string.IsNullOrEmpty(tile.PrimaryPlayer!.CropGeometry));
    }

    [AvaloniaFact]
    public async Task SingleCameraLayoutAllowsZoomUntilSwitchingToSplit()
    {
        await using var scene = await Scene.CreateAsync();
        var layout = scene.Live.SelectedLayout;
        var tile = scene.Live.Tiles[0];
        scene.Live.SelectedLayout = GridLayoutOption.Find(1);
        await WaitUntilAsync(() => scene.Live.Tiles.Count == 1);
        Assert.True(tile.IsZoomEnabled);
        scene.Live.SelectedLayout = layout;
        await WaitUntilAsync(() => scene.Live.Tiles.Count == layout.Count);
        Assert.All(scene.Live.Tiles, item => Assert.False(item.IsZoomEnabled));
    }

    [AvaloniaFact]
    public async Task DragCropsOnlyTheLiveTileAndPlaybackContinues()
    {
        await using var scene = await Scene.CreateAsync();
        var tile = scene.Live.Tiles[0];
        var player = tile.PrimaryPlayer!;
        var window = Assert.IsType<VideoOverlayWindow>(TopLevel.GetTopLevel(scene.Overlay));
        scene.Live.ToggleMaximize(tile);
        await StartVideoAsync(tile);

        var picture = tile.GetPictureBounds(scene.Overlay.Bounds.Size);
        var start = picture.Center;
        var end = picture.TopLeft;
        window.MouseDown(start, MouseButton.Left);
        window.MouseMove(end);
        Dispatcher.UIThread.RunJobs();
        var selection = scene.Overlay.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "ZoomSelection");
        Assert.True(selection.IsVisible);
        window.MouseUp(end, MouseButton.Left);
        Assert.False(selection.IsVisible);
        Assert.True(tile.IsZoomed);
        Assert.False(scene.Live.Tiles[1].IsZoomed);
        Assert.True(scene.Live.IsMaximized);
        await WaitUntilAsync(() => player.CropGeometry == "0+0+32+24");
        var time = player.Time;
        await WaitUntilAsync(() => player.Time > time);

        window.MouseDown(start, MouseButton.Right);
        window.MouseUp(start, MouseButton.Right);
        Assert.False(tile.IsZoomed);
        await WaitUntilAsync(() => string.IsNullOrEmpty(player.CropGeometry));
    }

    [AvaloniaFact]
    public async Task ZoomButtonsAdjustTheSelectedRegionWithoutLeavingMaximizedView()
    {
        await using var scene = await Scene.CreateAsync();
        var tile = scene.Live.Tiles[0];
        var window = Assert.IsType<VideoOverlayWindow>(TopLevel.GetTopLevel(scene.Overlay));
        scene.Live.ToggleMaximize(tile);
        await StartVideoAsync(tile);
        var picture = tile.GetPictureBounds(scene.Overlay.Bounds.Size);
        var offset = new Vector(picture.Width / 4, picture.Height / 4);
        window.MouseDown(picture.Center - offset, MouseButton.Left);
        window.MouseMove(picture.Center + offset);
        window.MouseUp(picture.Center + offset, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();

        var buttons = scene.Overlay.GetVisualDescendants().OfType<Button>().ToList();
        var plus = buttons.Single(button => button.Name == "ZoomInButton");
        var minus = buttons.Single(button => button.Name == "ZoomOutButton");
        void Click(Button button)
        {
            Assert.True(button.IsEffectivelyVisible);
            var center = button.TranslatePoint(new Rect(button.Bounds.Size).Center, window)!.Value;
            window.MouseDown(center, MouseButton.Left);
            window.MouseUp(center, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
        }

        await WaitUntilAsync(() => tile.PrimaryPlayer!.CropGeometry == "16+12+16+12");
        Click(plus);
        await WaitUntilAsync(() => tile.PrimaryPlayer!.CropGeometry == "19+14+19+14");
        Click(minus);
        await WaitUntilAsync(() => tile.PrimaryPlayer!.CropGeometry == "16+12+16+12");
        for (var i = 0; i < 4; i++)
        {
            Click(minus);
        }

        Assert.False(tile.IsZoomed);
        Assert.False(plus.IsEffectivelyVisible);
        Assert.True(scene.Live.IsMaximized);
        await WaitUntilAsync(() => string.IsNullOrEmpty(tile.PrimaryPlayer!.CropGeometry));
    }

    [AvaloniaFact]
    public async Task ResetButtonAndChangingCameraBothRestoreTheFullPicture()
    {
        await using var scene = await Scene.CreateAsync();
        // CropGeometry echoes the input even when VLC renders a different rectangle.
        var renderedCrop = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        scene.Engine.Log += (_, log) =>
        {
            if (log.Message.StartsWith("CROPPED ", StringComparison.Ordinal))
            {
                renderedCrop.TrySetResult(log.Message);
            }
        };
        var tile = scene.Live.Tiles[0];
        var window = Assert.IsType<VideoOverlayWindow>(TopLevel.GetTopLevel(scene.Overlay));
        scene.Live.ToggleMaximize(tile);
        var request = await StartVideoAsync(tile);
        var picture = tile.GetPictureBounds(scene.Overlay.Bounds.Size);

        void Drag()
        {
            window.MouseDown(picture.Center, MouseButton.Left);
            window.MouseMove(picture.BottomRight);
            window.MouseUp(picture.BottomRight, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            Assert.True(tile.IsZoomed);
        }

        Drag();
        var crop = await renderedCrop.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Contains("of (32,24), vsz 32x24", crop);
        var reset = scene.Overlay.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "ResetZoomButton");
        Assert.True(reset.IsEffectivelyVisible);
        var center = reset.TranslatePoint(new Rect(reset.Bounds.Size).Center, window)!.Value;
        window.MouseDown(center, MouseButton.Left);
        window.MouseUp(center, MouseButton.Left);
        Assert.False(tile.IsZoomed);
        Assert.True(scene.Live.IsMaximized);

        Drag();
        await WaitUntilAsync(() => tile.PrimaryPlayer!.CropGeometry == "32+24+0+0");
        tile.Play(new CameraReference { ChannelId = Guid.NewGuid() }, "Other", request);
        Assert.False(tile.IsZoomed);
        await WaitUntilAsync(() => !tile.IsVideoCovered && string.IsNullOrEmpty(tile.PrimaryPlayer!.CropGeometry));
    }

    [AvaloniaFact]
    public async Task SharpeningSwitchesOnLiveFramesAndStopsOnReturnToSplit()
    {
        await using var scene = await Scene.CreateAsync();
        var tile = scene.Live.Tiles[0];
        scene.Live.ToggleMaximize(tile);
        await StartVideoAsync(tile);
        var picture = tile.GetPictureBounds(scene.Overlay.Bounds.Size);
        tile.ZoomTo(picture, new Rect(picture.TopLeft, picture.Center));
        var window = Assert.IsType<VideoOverlayWindow>(TopLevel.GetTopLevel(scene.Overlay));
        var frames = 0;
        tile.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(tile.ZoomFrame) && tile.ZoomFrame != null)
            {
                frames++;
            }
        };

        void Click(string name)
        {
            Dispatcher.UIThread.RunJobs();
            var button = scene.Overlay.GetVisualDescendants().OfType<Button>().Single(b => b.Name == name);
            Assert.True(button.IsEffectivelyVisible);
            var center = button.TranslatePoint(new Rect(button.Bounds.Size).Center, window)!.Value;
            window.MouseDown(center, MouseButton.Left);
            window.MouseUp(center, MouseButton.Left);
        }

        Click("LaplacianButton");
        Assert.True(tile.IsLaplacian);
        await WaitUntilAsync(() => frames >= 2 && tile.CanZoom, () => $"{tile.Status}, {tile.ErrorDetails}, {frames}");
        Assert.Equal(new PixelSize(32, 24), tile.ZoomFrame!.PixelSize);
        Click("UnsharpMaskButton");
        Assert.True(tile.IsUnsharpMask);
        Assert.False(tile.IsLaplacian);
        Click("ThresholdButton");
        Assert.True(tile.IsThreshold);
        Click("ThresholdButton");
        Assert.False(tile.IsThreshold);
        Click("ZoomInButton");
        await WaitUntilAsync(() => tile.ZoomFrame?.PixelSize == new PixelSize(26, 20));
        scene.Live.RestoreLayout();
        Assert.Null(tile.ZoomFrame);
        Assert.False(tile.IsZoomed);
        await WaitUntilAsync(() => tile.PrimaryPlayer!.IsPlaying);
    }

    [AvaloniaFact]
    public async Task FsrcnnTogglesOnLiveVideoAndIgnoresStaleResultsAfterReset()
    {
        await using var scene = await Scene.CreateAsync();
        var tile = scene.Live.Tiles[0];
        scene.Live.ToggleMaximize(tile);
        await StartVideoAsync(tile, 2000);
        var window = Assert.IsType<VideoOverlayWindow>(TopLevel.GetTopLevel(scene.Overlay));
        var picture = tile.GetPictureBounds(scene.Overlay.Bounds.Size);
        tile.ZoomTo(picture, new Rect(picture.TopLeft, picture.Center));

        void Click(string name)
        {
            Dispatcher.UIThread.RunJobs();
            var button = scene.Overlay.GetVisualDescendants().OfType<Button>().Single(b => b.Name == name);
            Assert.True(button.IsEffectivelyVisible);
            var center = button.TranslatePoint(new Rect(button.Bounds.Size).Center, window)!.Value;
            Assert.True(new Rect(scene.Overlay.Bounds.Size).Contains(center));
            window.MouseDown(center, MouseButton.Left);
            window.MouseUp(center, MouseButton.Left);
        }

        Click("FsrcnnButton");
        Assert.True(tile.IsAiLoading);
        await WaitUntilAsync(() => !tile.IsAiLoading, () => $"{tile.Status} {tile.ErrorDetails}", 60);
        Assert.False(tile.IsAiUnavailable);
        Assert.Equal(new PixelSize(64, 48), tile.ZoomFrame!.PixelSize);
        Assert.True(scene.Live.IsMaximized);

        Click("FsrcnnButton");
        await WaitUntilAsync(() => tile.ZoomFrame?.PixelSize == new PixelSize(32, 24));
        Click("FsrcnnButton");
        Click("ResetZoomButton");
        await WaitUntilAsync(() => tile.PrimaryPlayer!.IsPlaying);
        Assert.False(tile.IsZoomed);
        Assert.False(tile.IsAiLoading);
        Assert.Null(tile.ZoomFrame);
    }

    [AvaloniaFact]
    public async Task NarrowSelectionShowsNeighborsAndSecondSelectionUsesTheExpandedFrame()
    {
        await using var scene = await Scene.CreateAsync();
        var tile = scene.Live.Tiles[0];
        scene.Live.ToggleMaximize(tile);
        await StartVideoAsync(tile);
        var size = scene.Overlay.Bounds.Size;
        var picture = tile.GetPictureBounds(size);
        tile.ZoomTo(picture, new Rect(280, 120, 80, 240));
        await WaitUntilAsync(() => tile.PrimaryPlayer!.CropGeometry == "16+12+16+12");
        scene.Owner.Width = 480;
        Dispatcher.UIThread.RunJobs();
        await WaitUntilAsync(() => tile.PrimaryPlayer!.CropGeometry == "20+12+20+12");
        scene.Owner.Width = 640;
        Dispatcher.UIThread.RunJobs();
        await WaitUntilAsync(() => tile.PrimaryPlayer!.CropGeometry == "16+12+16+12");
        Assert.Equal(new Rect(size), tile.GetPictureBounds(size));
        tile.ZoomTo(tile.GetPictureBounds(size), new Rect(0, 0, 320, 240));
        await WaitUntilAsync(() => tile.PrimaryPlayer!.CropGeometry == "16+12+32+24");
    }

    [AvaloniaFact]
    public async Task FullScreenDoubleClicksWorkWhileOpeningStreamAndLateResultIsIgnored()
    {
        await using var scene = await Scene.CreateAsync();
        scene.Owner.WindowState = WindowState.FullScreen;
        var tile = scene.Live.Tiles[0];
        var overlay = Assert.IsType<VideoOverlayWindow>(TopLevel.GetTopLevel(scene.Overlay));
        using var resume = new ManualResetEventSlim();
        var opening = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stream = new MemoryStream(NativePlaybackLifecycleTests.CreateVideo(), writable: false);
        var source = VideoSource.FromStream(() =>
        {
            opening.TrySetResult();
            if (!resume.Wait(TimeSpan.FromSeconds(5)))
            {
                throw new TimeoutException();
            }

            return stream;
        });

        tile.SetViewReady(true);
        tile.Play(new CameraReference(), "Slow", new TilePlayRequest(source, StreamType.Sub, "", "", 0, null));
        try
        {
            await opening.Task.WaitAsync(TimeSpan.FromSeconds(5));
            for (var press = 0; press < 4; press++)
            {
                overlay.MouseDown(new Point(80, 80), MouseButton.Left);
                overlay.MouseUp(new Point(80, 80), MouseButton.Left);
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(press is 1 or 2, scene.Live.IsMaximized);
            }

            Assert.Equal(WindowState.FullScreen, scene.Owner.WindowState);
            Assert.True(stream.CanRead);
            tile.Close();
        }
        finally
        {
            resume.Set();
        }

        await WaitUntilAsync(() => !stream.CanRead);
        Assert.Null(tile.Camera);
        Assert.Equal(TileStatus.Idle, tile.Status);
    }

    [AvaloniaFact]
    public async Task HidingPressedTileReleasesMouseBeforeNextCameraClick()
    {
        await using var scene = await Scene.CreateAsync();
        scene.Owner.WindowState = WindowState.FullScreen;
        Dispatcher.UIThread.RunJobs();
        var overlay = Assert.IsType<VideoOverlayWindow>(TopLevel.GetTopLevel(scene.Overlay));
        IPointer? mouse = null;
        overlay.AddHandler(InputElement.PointerPressedEvent, (_, e) => mouse = e.Pointer,
            Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);

        overlay.MouseDown(new Point(80, 80), MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
        Assert.NotNull(mouse);
        try
        {
            scene.Live.ToggleMaximize(scene.Live.Tiles[1]);
            Dispatcher.UIThread.RunJobs();
            Assert.False(overlay.IsVisible);
            Assert.Null(mouse.Captured);
        }
        finally
        {
            scene.Owner.MouseUp(new Point(80, 80), MouseButton.Left);
        }
    }

    [AvaloniaFact]
    public async Task MaximizingAfterMinimizationRestoresVideoInput()
    {
        await using var scene = await Scene.CreateAsync();
        scene.Owner.WindowState = WindowState.Minimized;

        Dispatcher.UIThread.RunJobs();
        Assert.Null(TopLevel.GetTopLevel(scene.Overlay));

        scene.Owner.WindowState = WindowState.Maximized;

        Dispatcher.UIThread.RunJobs();

        var overlay = Assert.IsType<VideoOverlayWindow>(TopLevel.GetTopLevel(scene.Overlay));

        Assert.True(overlay.IsVisible);

        for (var press = 0; press < 2; press++)
        {
            overlay.MouseDown(new Point(80, 80), MouseButton.Left);
            overlay.MouseUp(new Point(80, 80), MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
        }

        Assert.True(scene.Live.IsMaximized);
    }

    [AvaloniaFact]
    public async Task OverlayGeometryRecoversAfterWindowSystemChangesWithoutSwitchingGroups()
    {
        await using var scene = await Scene.CreateAsync();
        var overlay = Assert.IsType<VideoOverlayWindow>(TopLevel.GetTopLevel(scene.Overlay));
        var host = scene.View.FindControl<Panel>("VideoHost")!;
        var expectedPosition = host.PointToScreen(default);
        var expectedSize = host.Bounds.Size;
        // Native window resizing/moving can change actual geometry without changing the tile layout.
        overlay.Position = new PixelPoint(expectedPosition.X + 300, expectedPosition.Y + 200);
        overlay.Width = 1;
        overlay.Height = 1;

        Dispatcher.UIThread.RunJobs();
        Assert.Equal(expectedPosition, overlay.Position);
        Assert.Equal(expectedSize.Width, overlay.Width);
        Assert.Equal(expectedSize.Height, overlay.Height);

        for (var press = 0; press < 2; press++)
        {
            overlay.MouseDown(new Point(80, 80), MouseButton.Left);
            overlay.MouseUp(new Point(80, 80), MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
        }

        Assert.True(scene.Live.IsMaximized);
    }

    [AvaloniaFact]
    public async Task ClosingSettingsRestoresRealMouseDoubleClicksAfterNativeTeardown()
    {
        await using var scene = await Scene.CreateAsync();

        for (var cycle = 0; cycle < 4; cycle++)
        {
            var previous = Assert.IsType<VideoOverlayWindow>(TopLevel.GetTopLevel(scene.Overlay));
            var settings = new Window();
            var result = ModalDialog.ShowAsync<object?>(settings, scene.Owner);

            Dispatcher.UIThread.RunJobs();
            Assert.False(previous.IsVisible);
            Assert.Null(TopLevel.GetTopLevel(scene.Overlay));

            var suppressedDuringClose = false;

            settings.Closed += (_, _) => suppressedDuringClose = scene.Owner.GetValue(ModalDialog.DepthProperty) > 0;

            settings.Close();
            Assert.True(suppressedDuringClose);
            await result;
            Dispatcher.UIThread.RunJobs();

            var restored = Assert.IsType<VideoOverlayWindow>(TopLevel.GetTopLevel(scene.Overlay));

            Assert.NotSame(previous, restored);
            Assert.True(restored.IsVisible);
            Assert.Same(scene.Owner, restored.Owner);

            for (var pair = 0; pair < 2; pair++)
            {
                for (var press = 0; press < 2; press++)
                {
                    restored.MouseDown(new Point(80, 80), MouseButton.Left);
                    restored.MouseUp(new Point(80, 80), MouseButton.Left);
                    Dispatcher.UIThread.RunJobs();
                }

                Assert.Equal(pair == 0, scene.Live.IsMaximized);
            }
        }
    }

    [AvaloniaFact]
    public async Task TileReattachedUnderSettingsRestoresItsInputWindowAfterClosing()
    {
        await using var scene = await Scene.CreateAsync();
        var settings = new Window();
        var result = ModalDialog.ShowAsync<object?>(settings, scene.Owner);

        Dispatcher.UIThread.RunJobs();

        scene.Owner.Content = null;
        scene.Owner.Content = scene.View;

        Dispatcher.UIThread.RunJobs();
        Assert.Null(TopLevel.GetTopLevel(scene.Overlay));
        settings.Close();
        await result;
        Dispatcher.UIThread.RunJobs();

        var restored = Assert.IsType<VideoOverlayWindow>(TopLevel.GetTopLevel(scene.Overlay));

        for (var press = 0; press < 2; press++)
        {
            restored.MouseDown(new Point(80, 80), MouseButton.Left);
            restored.MouseUp(new Point(80, 80), MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
        }

        Assert.True(scene.Live.IsMaximized);
    }

    [AvaloniaFact]
    public async Task RapidClickSequenceTogglesOncePerPairRatherThanUndoingMaximize()
    {
        await using var scene = await Scene.CreateAsync();

        for (var count = 1; count <= 6; count++)
        {
            scene.Press(scene.Overlay, new Point(80, 80), (ulong)(1000 + count * 80), count);
            Assert.Equal((count / 2) % 2 == 1, scene.Live.IsMaximized);
        }
    }

    [AvaloniaFact]
    public async Task OverlayMovementAndResetNativeClickCountDoNotLoseDoubleClick()
    {
        await using var scene = await Scene.CreateAsync();
        var screen = scene.Overlay.PointToScreen(new Point(120, 100));

        scene.Press(scene.Overlay, scene.Overlay.PointToClient(screen), 1000, 1);

        scene.Owner.Position = new PixelPoint(scene.Owner.Position.X + 20, scene.Owner.Position.Y + 10);

        Dispatcher.UIThread.RunJobs();
        scene.Press(scene.Overlay, scene.Overlay.PointToClient(screen), 1100, 1);
        Assert.True(scene.Live.IsMaximized);
        Assert.Same(scene.Live.Tiles[0], scene.Live.MaximizedTile);
    }

    [AvaloniaFact]
    public async Task DoubleClickSurvivesHitTestTargetChangingBetweenPanelAndWindow()
    {
        await using var scene = await Scene.CreateAsync();
        var window = Assert.IsType<VideoOverlayWindow>(TopLevel.GetTopLevel(scene.Overlay));
        var screen = scene.Overlay.PointToScreen(new Point(80, 80));

        scene.Press(scene.Overlay, scene.Overlay.PointToClient(screen), 1000, 1);
        scene.Press(window, window.PointToClient(screen), 1100, 1);
        Assert.True(scene.Live.IsMaximized);
        scene.Press(window, window.PointToClient(screen), 1200, 1);
        Assert.True(scene.Live.IsMaximized);
        scene.Press(scene.Overlay, scene.Overlay.PointToClient(screen), 1300, 1);
        Assert.False(scene.Live.IsMaximized);
    }

    [AvaloniaFact]
    public async Task ChildControlCannotSwallowTheOverlayDoubleClick()
    {
        await using var scene = await Scene.CreateAsync();
        var child = new Button { Content = "Overlay" };

        ((Panel)scene.Overlay).Children.Add(child);
        Dispatcher.UIThread.RunJobs();
        scene.Press(child, new Point(10, 10), 1000, 1);
        scene.Press(child, new Point(10, 10), 1100, 2);
        Assert.True(scene.Live.IsMaximized);
    }

    [AvaloniaFact]
    public async Task SeparateLocationsAndChangedTileDoNotReuseAnEarlierClick()
    {
        await using var scene = await Scene.CreateAsync();

        scene.Press(scene.Overlay, new Point(40, 40), 1000, 1);
        scene.Press(scene.Overlay, new Point(160, 140), 1100, 2);
        Assert.False(scene.Live.IsMaximized);

        scene.View.DataContext = scene.Live.Tiles[1];

        scene.Press(scene.Overlay, new Point(160, 140), 1200, 3);
        Assert.False(scene.Live.IsMaximized);
        Assert.Same(scene.Live.Tiles[1], scene.Live.SelectedTile);
        scene.Press(scene.Overlay, new Point(160, 140), 1300, 4);
        Assert.Same(scene.Live.Tiles[1], scene.Live.MaximizedTile);
    }

    [AvaloniaFact]
    public async Task HeaderDoubleClickAlsoIgnoresThirdClick()
    {
        await using var scene = await Scene.CreateAsync();
        var header = scene.View.FindControl<Button>("HeaderButton")!;

        scene.Press(header, new Point(20, 10), 1000, 1);
        scene.Press(header, new Point(20, 10), 1100, 2);
        scene.Press(header, new Point(20, 10), 1200, 3);
        Assert.True(scene.Live.IsMaximized);
        scene.Press(header, new Point(20, 10), 1300, 4);
        Assert.False(scene.Live.IsMaximized);
    }

    private static async Task<TilePlayRequest> StartVideoAsync(VideoTileViewModel tile, int frames = 250)
    {
        // Match the test window's 640x480 video area to the 64x48 stream.
        tile.ShowTitle = false;
        Dispatcher.UIThread.RunJobs();
        var video = NativePlaybackLifecycleTests.CreateVideo(frames);
        var source = VideoSource.FromStream(() => new MemoryStream(video, writable: false));
        var request = new TilePlayRequest(source, StreamType.Sub, "", "", 0, "4:3");
        var player = tile.PrimaryPlayer!;
        tile.SetViewReady(true);
        tile.Play(new CameraReference(), "Test", request);
        await WaitUntilAsync(() => !tile.IsVideoCovered && player.Time > 0,
            () => $"{tile.Status}, {tile.ErrorDetails}, {player.State}, time={player.Time}");

        return request;
    }

    private static async Task WaitUntilAsync(Func<bool> condition, Func<string>? details = null, int seconds = 5)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
        while (!condition())
        {
            Assert.False(timeout.IsCancellationRequested, details?.Invoke());
            await Task.Delay(20);
            Dispatcher.UIThread.RunJobs();
        }
    }

    private sealed class Scene : IAsyncDisposable
    {
        private readonly LibVLC _vlc;
        private readonly Pointer _pointer = new(1, PointerType.Mouse, true);

        internal LiveViewViewModel Live { get; }
        internal LibVLC Engine => _vlc;
        internal VideoTileView View { get; }
        internal Window Owner { get; }
        internal Control Overlay { get; }

        private Scene(LibVLC vlc, LiveViewViewModel live)
        {
            _vlc = vlc;
            Live = live;
            View = new VideoTileView { DataContext = live.Tiles[0] };

            View.FindControl<Panel>("VideoHost")!.Children.Clear();

            Owner = new Window { Width = 640, Height = 480, Content = View };

            Owner.Show();
            Dispatcher.UIThread.RunJobs();

            Overlay = (Control)Assert.Single(Owner.OwnedWindows).Content!;
        }

        internal static async Task<Scene> CreateAsync()
        {
            var configuration = new ConfigurationService(new MemoryConfigurationStore(new()), new JsonConfigurationSerializer());

            await configuration.LoadAsync();

            var vlc = new LibVLC("--vout=dummy", "--aout=dummy", "--avcodec-hw=none");
            var live = new LiveViewViewModel(vlc, configuration, new FakeDeviceClientFactory(), new StatusBarService(), null!, TestSessions.Create(configuration));

            return new Scene(vlc, live);
        }

        internal void Press(Control source, Point position, ulong timestamp, int nativeClickCount)
        {
            var root = TopLevel.GetTopLevel(source)!;
            var args = new PointerPressedEventArgs(source, _pointer, root, source.TranslatePoint(position, root)!.Value,
                timestamp, new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed),
                KeyModifiers.None, nativeClickCount);

            source.RaiseEvent(args);
            Dispatcher.UIThread.RunJobs();
        }

        public async ValueTask DisposeAsync()
        {
            Owner.Content = null;

            Owner.Close();
            Live.Dispose();
            await Live.Disposal;
            _pointer.Dispose();
            _vlc.Dispose();
        }
    }
}
