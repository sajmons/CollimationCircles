using CollimationCircles.Models;
using OpenCvSharp;
using System;
using System.Threading.Tasks;

namespace CollimationCircles.Services
{
    public interface ICameraService
    {
        public string FullAddress { get; set; }
        public bool IsAvailable { get; }
        public bool IsPlaying { get; }
        public Task Play(Camera camera);
        public Task Stop(Camera camera);
        public string DefaultAddress(Camera camera);
        public Task<byte[]?> TakeSnapshotImageAsync();
        // Each non-null result is an independent image owned and disposed by the caller.
        public Mat? GetLatestFrame();
        // The generation and image are captured atomically; the caller owns the returned image.
        public Mat? GetLatestFrame(out long generation);
        public bool TryUseGeneration(long generation, Action action);
        public void ReportCaptureFailure(long generation);
    }
}
