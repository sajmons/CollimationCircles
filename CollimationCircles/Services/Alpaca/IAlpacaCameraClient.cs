using CollimationCircles.Models;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace CollimationCircles.Services.Alpaca;

internal interface IAlpacaCameraClient
{
    bool IsConnected { get; }
    Task<List<Camera>> Connect(string address, int port);
    Task Disconnect();
    Task Start(Camera camera, long generation);
    Task Stop(Camera camera);
    void SetControl(Camera camera, ControlType controlName, double value);
}