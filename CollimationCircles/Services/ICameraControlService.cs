using CollimationCircles.Models;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace CollimationCircles.Services
{
    public interface ICameraControlService
    {
        public void Set(ControlType propertyname, double value, Camera camera);
        public void SetAuto(ControlType propertyname, bool isAuto, Camera camera);

        // Any server is connected.
        public bool IsServerConnected { get; }
        public bool IsServerConnectedTo(string address, int port);
        public Task<List<Camera>> ConnectServer(string address, int port);
        // Disconnects one server; the active capture session is stopped only when it belongs to that server.
        public Task DisconnectServer(string address, int port);
        public Task StartCamera(Camera camera, long generation);
        public Task StopCamera(Camera camera);
    }
}
