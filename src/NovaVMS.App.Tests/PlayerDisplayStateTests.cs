using NovaVMS.App.ViewModels;
using Xunit;

namespace NovaVMS.App.Tests;

public sealed class PlayerDisplayStateTests
{
    [Fact]
    public void OnlyChangedValuesAreReportedForSending()
    {
        var state = new PlayerDisplayState();

        Assert.True(state.ChangeAspectRatio(null));
        Assert.False(state.ChangeAspectRatio(null));
        Assert.True(state.ChangeAspectRatio("16:9"));
        Assert.False(state.ChangeAspectRatio("16:9"));

        Assert.True(state.ChangeCropGeometry(string.Empty));
        Assert.False(state.ChangeCropGeometry(string.Empty));
        Assert.True(state.ChangeCropGeometry("0+0+32+24"));
        Assert.False(state.ChangeCropGeometry("0+0+32+24"));
    }
}
