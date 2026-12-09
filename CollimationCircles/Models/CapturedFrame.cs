using OpenCvSharp;
using System;
using System.Threading;

namespace CollimationCircles.Models;

// Owns the image; borrowers must finish before disposal and must not dispose or retain it.
// Access and disposal must not overlap. The generation remains available after disposal.
internal sealed class CapturedFrame : IDisposable
{
    private Mat? image;

    public CapturedFrame(Mat image, long sourceGeneration, long sequence = 0)
    {
        ArgumentNullException.ThrowIfNull(image);
        ArgumentOutOfRangeException.ThrowIfNegative(sequence);
        this.image = image;
        SourceGeneration = sourceGeneration;
        Sequence = sequence;
    }

    public long SourceGeneration { get; }
    public long Sequence { get; }

    public Mat Image => image ?? throw new ObjectDisposedException(nameof(CapturedFrame));

    public void Dispose() => Interlocked.Exchange(ref image, null)?.Dispose();
}
