using CollimationCircles.Devices;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace CollimationCircles.Services.Alpaca;

internal sealed class AlpacaImageSourceProvider(IAlpacaCameraDiscovery discovery, IAlpacaCameraControlsSource controlsSource, IImageFrameSink sink) : IImageSourceProvider
{
    internal const string ImageStreamId = "image";
    private readonly IAlpacaCameraDiscovery discovery = discovery ?? throw new ArgumentNullException(nameof(discovery));
    private readonly IAlpacaCameraControlsSource controlsSource = controlsSource ?? throw new ArgumentNullException(nameof(controlsSource));
    private readonly IImageFrameSink sink = sink ?? throw new ArgumentNullException(nameof(sink));

    public string ProviderId => AlpacaDeviceProvider.Id;

    public Task<IImageSourceSession> OpenAsync(ImageSourceIdentity identity, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (identity is not ImageSourceIdentity.DeviceSource source || source.StreamId != ImageStreamId ||
            source.Device.Connection.ProviderId != ProviderId ||
            !AlpacaCameraIdentity.TryParseTarget(source.Device, out var target))
            throw new ArgumentException("Unknown Alpaca image source.", nameof(identity));
        return Task.FromResult<IImageSourceSession>(new AlpacaCameraCaptureSession(source, target, controlsSource, discovery, sink));
    }
}
