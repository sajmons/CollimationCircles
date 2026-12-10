using CollimationCircles.Services.Alpaca;

namespace CollimationCircles.Tests;

public class AlpacaDownloadLifetimeTests
{
    [Fact]
    public async Task Cancellation_WaitsForInFlightDownloadAndDoesNotReturnItsImage()
    {
        var download = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancellation = new CancellationTokenSource();
        var progressCalls = 0;
        var operation = AlpacaCameraCaptureSession.AwaitDownloadAsync(download.Task, () =>
        {
            progressCalls++;
            cancellation.Cancel();
        }, cancellation.Token);
        Assert.Equal(1, progressCalls);
        Assert.False(operation.IsCompleted);
        download.SetResult(42);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation);
        Assert.Equal(1, progressCalls);
    }

    [Fact]
    public async Task CompletedDownload_ReturnsImageWithoutProgress()
    {
        var calls = 0;
        var result = await AlpacaCameraCaptureSession.AwaitDownloadAsync(Task.FromResult(42), () => calls++, CancellationToken.None);
        Assert.Equal(42, result);
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task CancelledBeforeCompletedDownload_DoesNotReturnImage()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var operation = AlpacaCameraCaptureSession.AwaitDownloadAsync(Task.FromResult(42), () => throw new InvalidOperationException(), cancellation.Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation);
    }

    [Fact]
    public async Task CancelledDownloadFailure_IsObservedInsteadOfBeingAbandoned()
    {
        var download = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancellation = new CancellationTokenSource();
        var operation = AlpacaCameraCaptureSession.AwaitDownloadAsync(download.Task, cancellation.Cancel, cancellation.Token);
        Assert.False(operation.IsCompleted);
        var failure = new InvalidOperationException("download failed");
        download.SetException(failure);
        Assert.Same(failure, await Assert.ThrowsAsync<InvalidOperationException>(() => operation));
    }

    [Fact]
    public async Task ProgressFailure_StillDrainsDownloadBeforePropagating()
    {
        var download = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var failure = new InvalidOperationException("progress failed");
        var operation = AlpacaCameraCaptureSession.AwaitDownloadAsync(download.Task, () => throw failure, CancellationToken.None);
        Assert.False(operation.IsCompleted);
        download.SetResult(42);
        Assert.Same(failure, await Assert.ThrowsAsync<InvalidOperationException>(() => operation));
    }
}
