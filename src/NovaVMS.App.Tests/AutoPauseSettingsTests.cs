using NovaVMS.App.Services;
using NovaVMS.App.ViewModels;
using NovaVMS.Core.Models;
using NovaVMS.Infrastructure.Storage;
using Xunit;

namespace NovaVMS.App.Tests;

public sealed class AutoPauseSettingsTests
{
    [Fact]
    public async Task AutoPauseIsOptInAndSavesMinutes()
    {
        var store = new MemoryConfigurationStore();
        var configuration = new ConfigurationService(store, new JsonConfigurationSerializer());
        using var settings = new GeneralSettingsViewModel(configuration,
            new LocalSettingsService(new MemoryLocalSettingsStore()), null!, null!, null!);

        Assert.Equal(0m, settings.AutoPauseMinutes);
        Assert.True(settings.ResumeOnMouseMove);
        Assert.True(settings.ResumeOnKeyDown);

        settings.AutoPauseMinutes = 15;
        settings.ResumeOnMouseMove = false;
        settings.ResumeOnKeyDown = false;

        await configuration.FlushAsync();

        Assert.Equal(15, store.Saved!.Settings.AutoPauseMinutes);
        Assert.False(store.Saved.Settings.ResumeOnMouseMove);
        Assert.False(store.Saved.Settings.ResumeOnKeyDown);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void OnlyEnabledInputResumesAfterTimeout(bool mouse, bool keyboard)
    {
        var settings = new AppSettings { ResumeOnMouseMove = mouse, ResumeOnKeyDown = keyboard };
        var controller = new AutoPauseController();
        var timeout = TimeSpan.FromMinutes(30);

        Assert.Equal(AutoPauseAction.None, controller.OnTick(settings, timeout));

        settings.AutoPauseMinutes = 30;

        Assert.Equal(AutoPauseAction.None, controller.OnTick(settings, timeout - TimeSpan.FromSeconds(1)));
        Assert.Equal(AutoPauseAction.Pause, controller.OnTick(settings, timeout));
        Assert.Equal(AutoPauseAction.None, controller.OnActivity(settings, 0, false));
        Assert.Equal(AutoPauseAction.None, controller.OnTick(settings, TimeSpan.Zero));

        var expectedMouse = mouse ? AutoPauseAction.Resume : AutoPauseAction.None;

        Assert.Equal(expectedMouse, controller.OnActivity(settings, AutoPauseController.MouseResumeDistance, false));
        Assert.Equal(expectedMouse, controller.OnTick(settings, TimeSpan.FromSeconds(1)));

        controller.ResumeHandled();

        Assert.Equal(AutoPauseAction.None, controller.OnTick(settings, TimeSpan.FromSeconds(2)));
        Assert.Equal(AutoPauseAction.Pause, controller.OnTick(settings, timeout));

        var expectedKey = keyboard ? AutoPauseAction.Resume : AutoPauseAction.None;

        Assert.Equal(expectedKey, controller.OnActivity(settings, 0, true));
        Assert.Equal(expectedKey, controller.OnTick(settings, TimeSpan.FromSeconds(1)));
    }

    [Fact]
    public void SmallMouseMovementsDoNotResume()
    {
        var settings = new AppSettings { AutoPauseMinutes = 1 };
        var controller = new AutoPauseController();
        var step = AutoPauseController.MouseResumeDistance / 4;

        Assert.Equal(AutoPauseAction.Pause, controller.OnTick(settings, TimeSpan.FromMinutes(1)));
        Assert.Equal(AutoPauseAction.None, controller.OnActivity(settings, step, false));
        Assert.Equal(AutoPauseAction.None, controller.OnActivity(settings, step, false));
        Assert.Equal(AutoPauseAction.None, controller.OnActivity(settings, step, false));

        // Movement from an earlier tick does not count; the full distance within one tick resumes.
        Assert.Equal(AutoPauseAction.None, controller.OnTick(settings, TimeSpan.FromSeconds(1)));
        Assert.Equal(AutoPauseAction.None, controller.OnActivity(settings, step, false));
        Assert.Equal(AutoPauseAction.None, controller.OnActivity(settings, step, false));
        Assert.Equal(AutoPauseAction.None, controller.OnActivity(settings, step, false));
        Assert.Equal(AutoPauseAction.Resume, controller.OnActivity(settings, step, false));
    }
}
