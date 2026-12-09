using Avalonia;
using OpenCvSharp;
using System;

namespace CollimationCircles.Services;

// Owns at most one pending frame; a successful enqueue tells the caller to schedule a drain.
internal sealed class PendingFrameRenderQueue
{
    internal sealed record Item(Mat? Frame, PixelSize Size, long Generation) : IDisposable
    {
        public void Dispose() => Frame?.Dispose();
    }

    private readonly object sync = new();
    private Item? pending;
    private bool scheduled;
    private bool closed;

    public bool Enqueue(Item item)
    {
        ArgumentNullException.ThrowIfNull(item);
        lock (sync)
        {
            if (closed)
            {
                item.Dispose();
                return false;
            }
            pending?.Dispose();
            pending = item;
            if (scheduled) return false;
            scheduled = true;
            return true;
        }
    }

    public Item? Take()
    {
        lock (sync)
        {
            scheduled = false;
            var item = pending;
            pending = null;
            return item;
        }
    }

    // Keep an already-scheduled drain so it can also handle a frame arriving after Clear.
    public void Clear()
    {
        lock (sync)
        {
            pending?.Dispose();
            pending = null;
        }
    }

    public void Close()
    {
        lock (sync)
        {
            closed = true;
            pending?.Dispose();
            pending = null;
        }
    }
}
