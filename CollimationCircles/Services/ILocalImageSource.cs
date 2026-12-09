using System.Threading.Tasks;

namespace CollimationCircles.Services;

// The generation identifies the consuming image session; the source does not require a camera.
internal interface ILocalImageSource
{
    Task Start(long generation);
    Task Stop();
}