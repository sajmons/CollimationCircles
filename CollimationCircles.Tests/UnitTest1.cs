using CollimationCircles.Models;

namespace CollimationCircles.Tests;

public class DeviceStateGuardTests
{
    [Fact]
    public void ConnectedDevice_ReportsOperationalState()
    {
        var mount = new TelescopeMount
        {
            ConnectionStatus = true
        };

        Assert.True(mount.IsConnected);
        Assert.False(mount.IsDisconnected);
        Assert.False(mount.IsConnectionUnknown);
        Assert.True(mount.CanOperate);
        Assert.True(mount.IsDeviceOk);
        Assert.False(mount.IsDeviceBusy);
        Assert.False(mount.IsDeviceAlert);
    }

    [Fact]
    public void UnknownConnection_ReportsIdleButNotOperational()
    {
        var focuser = new Focuser
        {
            ConnectionStatus = null
        };

        Assert.False(focuser.IsConnected);
        Assert.False(focuser.IsDisconnected);
        Assert.True(focuser.IsConnectionUnknown);
        Assert.False(focuser.CanOperate);
        Assert.True(focuser.IsDeviceIdle);
    }

    [Fact]
    public void ConnectionChangeInProgress_DisablesOperationsAndMarksBusy()
    {
        var mount = new TelescopeMount
        {
            ConnectionStatus = true,
            ConnectionChangeInProgress = true
        };

        Assert.False(mount.CanOperate);
        Assert.False(mount.CanChangeConnection);
        Assert.False(mount.CanDisconnect);
        Assert.True(mount.IsDeviceBusy);
    }

    [Fact]
    public void CameraPlaying_DisablesConnectionChange()
    {
        var camera = new Camera
        {
            ConnectionStatus = true,
            IsPlaying = true
        };

        Assert.False(camera.CanChangeConnection);

        camera.IsPlaying = false;

        Assert.True(camera.CanChangeConnection);
    }

    [Fact]
    public void DisconnectGuard_DiffersForCameraAndNonCameraWhenActivityIsRunning()
    {
        var camera = new Camera
        {
            ConnectionStatus = true,
            ActivityInProgress = true
        };

        var mount = new TelescopeMount
        {
            ConnectionStatus = true,
            ActivityInProgress = true
        };

        Assert.True(camera.CanDisconnect);
        Assert.False(mount.CanDisconnect);
    }
}
