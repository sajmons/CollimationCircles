using CollimationCircles.Devices;
using CollimationCircles.Services;
using CollimationCircles.Services.Alpaca;
using CollimationCircles.Services.Indi;

namespace CollimationCircles.Tests;

// The same safety contract of IFocuserMotionCommands, exercised against every provider adapter with its own fake server.
[Collection("FocuserQuarantine")]
public sealed class FocuserAdapterContractTests
{
    private const string AbortSwitch = "<defSwitchVector device=\"Focuser Simulator\" name=\"FOCUS_ABORT_MOTION\" state=\"Idle\"><defSwitch name=\"ABORT\">Off</defSwitch></defSwitchVector>";

    public static TheoryData<string> Providers => new() { "Alpaca", "Indi" };

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task MoveCancelledBeforeDispatch_IsNotSent(string provider)
    {
        await using var harness = await OpenAsync(provider, quarantined: false);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        Assert.Equal(DeviceCommandDispatch.NotSent, await harness.Motion.RequestMoveAsync(Inward, cancellation.Token));
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task AcceptedMove_IsStoppedByAHaltThatIsConfirmedByAFreshObservation(string provider)
    {
        await using var harness = await OpenAsync(provider, quarantined: false);

        Assert.Equal(DeviceCommandDispatch.Accepted, await harness.Motion.RequestMoveAsync(Inward, CancellationToken.None));
        Assert.Equal(FocuserHaltOutcome.Confirmed, await FocuserHaltCoordinator.HaltAsync(harness.Motion, CancellationToken.None));

        Assert.Equal(DeviceCommandDispatch.Accepted, await harness.Motion.RequestMoveAsync(Inward, CancellationToken.None));
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task QuarantinedFocuser_RefusesMovesUntilSafelyReadoptedByAConfirmedHalt(string provider)
    {
        var settle = FocuserQuarantine.SettleTime;
        var interval = FocuserQuarantine.ProbeInterval;
        await using var harness = await OpenAsync(provider, quarantined: true);
        try
        {
            Assert.Equal(DeviceCommandDispatch.NotSent, await harness.Motion.RequestMoveAsync(Inward, CancellationToken.None));

            FocuserQuarantine.SettleTime = TimeSpan.FromMinutes(5);
            Assert.Equal(FocuserHaltOutcome.Unconfirmed, await FocuserHaltCoordinator.HaltAsync(harness.Motion, CancellationToken.None));
            Assert.Equal(DeviceCommandDispatch.NotSent, await harness.Motion.RequestMoveAsync(Inward, CancellationToken.None));

            FocuserQuarantine.SettleTime = TimeSpan.Zero;
            FocuserQuarantine.ProbeInterval = TimeSpan.FromMilliseconds(1);
            Assert.Equal(FocuserHaltOutcome.Confirmed, await FocuserHaltCoordinator.HaltAsync(harness.Motion, CancellationToken.None));
            Assert.Equal(DeviceCommandDispatch.Accepted, await harness.Motion.RequestMoveAsync(Inward, CancellationToken.None));
        }
        finally
        {
            FocuserQuarantine.SettleTime = settle;
            FocuserQuarantine.ProbeInterval = interval;
        }
    }

    private static readonly FocuserMoveRequest Inward = new FocuserMoveRequest.Relative(FocuserDirection.Inward, 5);

    private static Task<Harness> OpenAsync(string provider, bool quarantined) => provider switch
    {
        "Alpaca" => OpenAlpacaAsync(quarantined),
        "Indi" => OpenIndiAsync(quarantined),
        _ => throw new ArgumentOutOfRangeException(nameof(provider))
    };

    private static async Task<Harness> OpenAlpacaAsync(bool quarantined)
    {
        var device = AlpacaDeviceProvider.Identity(AlpacaDeviceProvider.Identity("localhost", 11111), DeviceStatusKind.Focuser, 1);
        FocuserQuarantine.Clear(device);
        if (quarantined) FocuserQuarantine.Mark(device);
        var fixture = await AlpacaFocuserMotionFeatureTests.Fixture.OpenAsync(new AlpacaFocuserMotionFeatureTests.FocuserServer(), resetQuarantine: false);
        return new Harness(fixture.Focuser, async () =>
        {
            await fixture.DisposeAsync();
            FocuserQuarantine.Clear(device);
        });
    }

    private static async Task<Harness> OpenIndiAsync(bool quarantined)
    {
        var server = new IndiProviderTests.FakeIndiServer { FocusPosition = 50, FocuserExtras = AbortSwitch };
        var device = new DeviceIdentity(server.Identity, "Focuser Simulator");
        FocuserQuarantine.Clear(device);
        if (quarantined) FocuserQuarantine.Mark(device);
        var connection = await new IndiDeviceProvider(TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(5)).OpenConnectionAsync(server.Identity, CancellationToken.None);
        using var discovery = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await foreach (var change in connection.ReadChangesAsync(discovery.Token))
        {
            if (change is DeviceChange.Snapshot snapshot && snapshot.States.Any(s => s.Name == "Focuser Simulator")) break;
        }

        var registry = new DeviceFeatureRegistry<IFocuserMotionCommands>([new IndiFocuserMotionFeatureAdapter()]);
        Assert.True(registry.TryCreate(connection, device, out var motion));
        return new Harness(motion!.Value, async () =>
        {
            await connection.DisposeAsync();
            await server.DisposeAsync();
            FocuserQuarantine.Clear(device);
        });
    }

    private sealed class Harness(IFocuserMotionCommands motion, Func<ValueTask> dispose) : IAsyncDisposable
    {
        public IFocuserMotionCommands Motion { get; } = motion;

        public ValueTask DisposeAsync() => dispose();
    }
}
