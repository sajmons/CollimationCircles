using CollimationCircles.Models;
using CollimationCircles.ViewModels;

namespace CollimationCircles.Tests;

public class DeviceGroupConnectionCoordinatorTests
{
    [Fact]
    public async Task UnknownPeerConnectionState_BlocksSwitchAsConflict()
    {
        var coordinator = new DeviceGroupConnectionCoordinator();
        var target = new TelescopeMount { Name = "Target", ConnectionStatus = false };
        var unknownPeer = new TelescopeMount { Name = "Peer", ConnectionStatus = null };

        var disconnectCalls = 0;
        var result = await coordinator.EnsureExclusiveConnectAsync(
            target,
            [target, unknownPeer],
            _ =>
            {
                disconnectCalls++;
                return Task.FromResult(true);
            });

        Assert.Equal(ExclusiveConnectOutcome.Conflict, result.Outcome);
        Assert.Same(target, result.ConflictDevice);
        Assert.Equal(0, disconnectCalls);
    }

    [Fact]
    public async Task DisconnectFailure_BlocksSwitchAndReturnsFailingDevice()
    {
        var coordinator = new DeviceGroupConnectionCoordinator();
        var target = new Focuser { Name = "Target", ConnectionStatus = false };
        var connectedA = new Focuser { Name = "A", ConnectionStatus = true };
        var connectedB = new Focuser { Name = "B", ConnectionStatus = true };

        var disconnected = new List<DiscoveredDevice>();
        var result = await coordinator.EnsureExclusiveConnectAsync(
            target,
            [target, connectedA, connectedB],
            device =>
            {
                disconnected.Add(device);
                return Task.FromResult(!ReferenceEquals(device, connectedA));
            });

        Assert.Equal(ExclusiveConnectOutcome.Conflict, result.Outcome);
        Assert.Same(connectedA, result.ConflictDevice);
        Assert.Single(disconnected);
        Assert.Same(connectedA, disconnected[0]);
    }

    [Fact]
    public async Task AllPeersDisconnected_AllowsConnect()
    {
        var coordinator = new DeviceGroupConnectionCoordinator();
        var target = new Camera { Name = "Target", ConnectionStatus = false };
        var peer1 = new Camera { Name = "Peer1", ConnectionStatus = true };
        var peer2 = new Camera { Name = "Peer2", ConnectionStatus = true };

        var disconnected = new List<DiscoveredDevice>();
        var result = await coordinator.EnsureExclusiveConnectAsync(
            target,
            [target, peer1, peer2],
            device =>
            {
                disconnected.Add(device);
                return Task.FromResult(true);
            });

        Assert.Equal(ExclusiveConnectOutcome.ReadyToConnect, result.Outcome);
        Assert.Null(result.ConflictDevice);
        Assert.Equal(2, disconnected.Count);
        Assert.Contains(peer1, disconnected);
        Assert.Contains(peer2, disconnected);
    }

    [Fact]
    public async Task NoConnectedPeers_AllowsConnectWithoutDisconnectCalls()
    {
        var coordinator = new DeviceGroupConnectionCoordinator();
        var target = new TelescopeMount { Name = "Target", ConnectionStatus = false };
        var idlePeer = new TelescopeMount { Name = "Idle", ConnectionStatus = false };

        var disconnectCalls = 0;
        var result = await coordinator.EnsureExclusiveConnectAsync(
            target,
            [target, idlePeer],
            _ =>
            {
                disconnectCalls++;
                return Task.FromResult(true);
            });

        Assert.Equal(ExclusiveConnectOutcome.ReadyToConnect, result.Outcome);
        Assert.Null(result.ConflictDevice);
        Assert.Equal(0, disconnectCalls);
    }

    [Fact]
    public async Task DisconnectFailureOnSecondPeer_StopsFurtherDisconnects()
    {
        var coordinator = new DeviceGroupConnectionCoordinator();
        var target = new Focuser { Name = "Target", ConnectionStatus = false };
        var connectedA = new Focuser { Name = "A", ConnectionStatus = true };
        var connectedB = new Focuser { Name = "B", ConnectionStatus = true };
        var connectedC = new Focuser { Name = "C", ConnectionStatus = true };

        var disconnected = new List<DiscoveredDevice>();
        var result = await coordinator.EnsureExclusiveConnectAsync(
            target,
            [target, connectedA, connectedB, connectedC],
            device =>
            {
                disconnected.Add(device);
                return Task.FromResult(!ReferenceEquals(device, connectedB));
            });

        Assert.Equal(ExclusiveConnectOutcome.Conflict, result.Outcome);
        Assert.Same(connectedB, result.ConflictDevice);
        Assert.Equal(2, disconnected.Count);
        Assert.Same(connectedA, disconnected[0]);
        Assert.Same(connectedB, disconnected[1]);
    }
}
