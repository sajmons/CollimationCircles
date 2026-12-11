using CollimationCircles.Services;
using OpenCvSharp;

namespace CollimationCircles.Tests;

public class CameraServiceGuardTests
{
    [Fact]
    public async Task EmptyFrameBuffer_ReturnsNullFrameAndNullSnapshot()
    {
        var service = new CameraService(new FrameLifecycleTests.FakeControl());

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
        service.PublishFrame(control.Generation, first);

        using var second = NewMonoFrame(9);
        service.PublishFrame(control.Generation, second);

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
        service.PublishFrame(control.Generation, source);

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
        service.PublishFrame(control.Generation, frame);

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
