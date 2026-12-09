using CollimationCircles.Models;
using CollimationCircles.ViewModels;

namespace CollimationCircles.Tests;

public class ViewModelCommandGuardsTests
{
    [Fact]
    public void CanToggleServer_FollowsBusyPlayingAndScreenCaptureRules()
    {
        var alpacaCamera = new Camera { APIType = APIType.Alpaca };
        var screenCamera = new Camera { APIType = APIType.ScreenCapture };

        Assert.False(ViewModelCommandGuards.CanToggleServer(true, false, null));
        Assert.True(ViewModelCommandGuards.CanToggleServer(false, false, null));
        Assert.False(ViewModelCommandGuards.CanToggleServer(false, true, alpacaCamera));
        Assert.True(ViewModelCommandGuards.CanToggleServer(false, true, screenCamera));
    }

    [Fact]
    public void CanStartTelescopeMotion_RequiresControlAndIdleAndUnparkedState()
    {
        Assert.True(ViewModelCommandGuards.CanStartTelescopeMotion(true, false, false, false));
        Assert.False(ViewModelCommandGuards.CanStartTelescopeMotion(false, false, false, false));
        Assert.False(ViewModelCommandGuards.CanStartTelescopeMotion(true, true, false, false));
        Assert.False(ViewModelCommandGuards.CanStartTelescopeMotion(true, false, true, false));
        Assert.False(ViewModelCommandGuards.CanStartTelescopeMotion(true, false, false, true));
    }

    [Fact]
    public void CanStopTelescopeMotion_AllowsWhileStartInProgressOrMoving()
    {
        Assert.True(ViewModelCommandGuards.CanStopTelescopeMotion(true, false));
        Assert.True(ViewModelCommandGuards.CanStopTelescopeMotion(false, true));
        Assert.True(ViewModelCommandGuards.CanStopTelescopeMotion(true, true));
        Assert.False(ViewModelCommandGuards.CanStopTelescopeMotion(false, false));
    }

    [Fact]
    public void CanControlFocuser_RequiresConnectedNotBusyOperableAndAvailable()
    {
        var operableFocuser = new Focuser { ConnectionStatus = true };
        var nonOperableFocuser = new Focuser { ConnectionStatus = false };

        Assert.True(ViewModelCommandGuards.CanControlFocuser(true, false, false, operableFocuser, true));
        Assert.False(ViewModelCommandGuards.CanControlFocuser(false, false, false, operableFocuser, true));
        Assert.False(ViewModelCommandGuards.CanControlFocuser(true, true, false, operableFocuser, true));
        Assert.False(ViewModelCommandGuards.CanControlFocuser(true, false, true, operableFocuser, true));
        Assert.False(ViewModelCommandGuards.CanControlFocuser(true, false, false, nonOperableFocuser, true));
        Assert.False(ViewModelCommandGuards.CanControlFocuser(true, false, false, operableFocuser, false));
    }

    [Fact]
    public void CanMoveAndHaltFocuser_FollowMovementState()
    {
        var operableFocuser = new Focuser { ConnectionStatus = true };

        Assert.True(ViewModelCommandGuards.CanMoveFocuser(true, false));
        Assert.False(ViewModelCommandGuards.CanMoveFocuser(true, true));
        Assert.False(ViewModelCommandGuards.CanMoveFocuser(false, false));

        Assert.True(ViewModelCommandGuards.CanHaltFocuser(true, operableFocuser, true));
        Assert.False(ViewModelCommandGuards.CanHaltFocuser(true, operableFocuser, false));
        Assert.False(ViewModelCommandGuards.CanHaltFocuser(false, operableFocuser, true));
    }
}
