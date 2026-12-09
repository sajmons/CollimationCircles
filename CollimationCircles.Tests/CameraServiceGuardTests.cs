using CollimationCircles.Messages;
using CollimationCircles.Services;
using CommunityToolkit.Mvvm.Messaging;
using OpenCvSharp;

namespace CollimationCircles.Tests;

public class CameraServiceGuardTests
{
    [Fact]
    public async Task EmptyFrameBuffer_ReturnsNullFrameAndNullSnapshot()
    {
        var service = new CameraService();

        using var latest = service.GetLatestFrame();
        var snapshot = await service.TakeSnapshotImageAsync();

        Assert.Null(latest);
        Assert.Null(snapshot);
    }

    [Fact]
    public async Task LatestFrame_IsReplacedWithNewestFrame()
    {
        var (service, control, camera) = await FrameLifecycleTests.StartAsync();

        using var first = NewMonoFrame(3);
        WeakReferenceMessenger.Default.Send(new MatMessage(first, control.Generation));

        using var second = NewMonoFrame(9);
        WeakReferenceMessenger.Default.Send(new MatMessage(second, control.Generation));

        using var latest = service.GetLatestFrame();

        Assert.NotNull(latest);
        Assert.Equal(9, latest!.At<byte>(0, 0));
        await service.Stop(camera);
    }

    [Fact]
    public async Task GetLatestFrame_ReturnsCloneNotSharedBuffer()
    {
        var (service, control, camera) = await FrameLifecycleTests.StartAsync();

        using var source = NewMonoFrame(12);
        WeakReferenceMessenger.Default.Send(new MatMessage(source, control.Generation));

        using var firstRead = service.GetLatestFrame();
        Assert.NotNull(firstRead);
        firstRead!.Set(0, 0, (byte)99);

        using var secondRead = service.GetLatestFrame();
        Assert.NotNull(secondRead);
        Assert.Equal(12, secondRead!.At<byte>(0, 0));
        await service.Stop(camera);
    }

    [Fact]
    public async Task Snapshot_UsesLatestFrameData()
    {
        var (service, control, camera) = await FrameLifecycleTests.StartAsync();

        using var frame = NewMonoFrame(42);
        WeakReferenceMessenger.Default.Send(new MatMessage(frame, control.Generation));

        var snapshotBytes = await service.TakeSnapshotImageAsync();

        Assert.NotNull(snapshotBytes);
        using var decoded = Cv2.ImDecode(snapshotBytes!, ImreadModes.Grayscale);
        Assert.False(decoded.Empty());
        Assert.Equal(42, decoded.At<byte>(0, 0));
        await service.Stop(camera);
    }

    private static Mat NewMonoFrame(byte value)
    {
        var mat = new Mat(1, 1, MatType.CV_8UC1);
        mat.Set(0, 0, value);
        return mat;
    }
}
