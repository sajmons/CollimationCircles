using CommunityToolkit.Mvvm.Messaging.Messages;
using OpenCvSharp;

namespace CollimationCircles.Messages
{
    // The sender owns the Mat through synchronous delivery; recipients retaining it must clone it.
    public class MatMessage(Mat mat, long generation, bool display = true, long sequence = 0) : ValueChangedMessage<Mat>(mat)
    {
        public long Generation { get; } = generation;
        public long Sequence { get; } = sequence;

        /// <summary>
        /// Gets whether the frame should be shown in the stream window. Frames that are not displayed
        /// are still available for analysis and only the overlay is drawn.
        /// </summary>
        public bool Display { get; } = display;
    }
}
