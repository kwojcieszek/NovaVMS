using NovaVMS.App.Models;
using NovaVMS.App.Services;
using NovaVMS.App.ViewModels;
using NovaVMS.Core.Models;
using NovaVMS.Infrastructure.Storage;
using Xunit;

namespace NovaVMS.App.Tests;

public sealed class ActiveViewTests
{
    [Fact]
    public void AddCameraUsesFirstFreeTileAndClearsItsEmptyMark()
    {
        var first = NewReference();
        var added = NewReference();
        var view = new SavedCameraView
        {
            Layout = new GroupLiveView { LayoutCount = 4, Cameras = [first, null], EmptySlots = [1] }
        };

        var result = SavedViewChanges.AddCamera(view, added);

        Assert.Equal(SavedViewAddResult.Added, result);
        Assert.Equal(added, view.Layout.Cameras[1]);
        Assert.DoesNotContain(1, view.Layout.EmptySlots);
    }

    [Fact]
    public void AddCameraExtendsShortCameraList()
    {
        var added = NewReference();
        var view = new SavedCameraView
        {
            Layout = new GroupLiveView { LayoutCount = 4, Cameras = [NewReference()] }
        };

        var result = SavedViewChanges.AddCamera(view, added);

        Assert.Equal(SavedViewAddResult.Added, result);
        Assert.Equal(2, view.Layout.Cameras.Count);
        Assert.Equal(added, view.Layout.Cameras[1]);
    }

    [Fact]
    public void AddCameraReportsCameraAlreadyInView()
    {
        var camera = NewReference();
        var view = new SavedCameraView
        {
            Layout = new GroupLiveView { LayoutCount = 4, Cameras = [camera] }
        };

        var result = SavedViewChanges.AddCamera(view, camera);

        Assert.Equal(SavedViewAddResult.AlreadyInView, result);
        Assert.Single(view.Layout.Cameras);
    }

    [Fact]
    public void AddCameraReportsFullView()
    {
        var view = new SavedCameraView
        {
            Layout = new GroupLiveView { LayoutCount = 1, Cameras = [NewReference()] }
        };

        var result = SavedViewChanges.AddCamera(view, NewReference());

        Assert.Equal(SavedViewAddResult.ViewFull, result);
    }

    [Fact]
    public async Task TreeMarksOnlyActiveSavedView()
    {
        var (configuration, tree) = await CreateAsync();
        var activeId = configuration.Current.Views[1].Id;

        tree.ActiveViewId = activeId;

        var views = tree.Groups.Single(group => group.IsViewsFolder).Views;

        Assert.True(tree.HasActiveView);
        Assert.False(views[0].IsActiveView);
        Assert.True(views[1].IsActiveView);
    }

    [Fact]
    public async Task SetActiveViewCommandChangesActiveView()
    {
        var (_, tree) = await CreateAsync();
        var views = tree.Groups.Single(group => group.IsViewsFolder).Views;

        tree.SetActiveViewCommand.Execute(views[0]);

        Assert.Equal(views[0].Id, tree.ActiveViewId);
        Assert.True(views[0].IsActiveView);
    }

    [Fact]
    public async Task DeletedActiveViewIsNoLongerAvailable()
    {
        var (configuration, tree) = await CreateAsync();
        var view = configuration.Current.Views[0];

        tree.ActiveViewId = view.Id;
        configuration.Current.Views.Remove(view);

        await configuration.SaveAsync();

        Assert.False(tree.HasActiveView);
    }

    private static CameraReference NewReference()
    {
        return new CameraReference { DeviceId = Guid.NewGuid(), ChannelId = Guid.NewGuid() };
    }

    private static async Task<(ConfigurationService, ResourceTreeViewModel)> CreateAsync()
    {
        var config = new AppConfiguration
        {
            Views = [new SavedCameraView { Name = "Entrance" }, new SavedCameraView { Name = "Parking" }]
        };
        var configuration = new ConfigurationService(new MemoryConfigurationStore(config), new JsonConfigurationSerializer());
        var session = TestSessions.Create(configuration);
        var tree = new ResourceTreeViewModel(configuration, new DeviceSyncService(configuration, null!), null!, session);

        await configuration.LoadAsync();
        TestSessions.LogInAsDefaultAdmin(session);

        return (configuration, tree);
    }
}
