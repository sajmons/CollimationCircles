using CommunityToolkit.Mvvm.ComponentModel;
using System;

namespace CollimationCircles.Models
{
    public abstract partial class DiscoveredDevice : ObservableObject
    {
        public string Name { get; set; } = string.Empty;
        public string ServerAddress { get; set; } = string.Empty;
        public int ServerPort { get; set; }

        // Alpaca is the default; INDI devices are identified by name on their server.
        public string ProviderId { get; init; } = DeviceServerSetting.AlpacaProvider;

        public bool IsIndi => ProviderId == DeviceServerSetting.IndiProvider;

        public bool IsAlpaca => ProviderId == DeviceServerSetting.AlpacaProvider;

        public bool HasServer => !string.IsNullOrEmpty(ServerAddress);

        public string ServerLabel => HasServer ? $"{ServerAddress}:{ServerPort}" : string.Empty;
        private readonly object endpointLock = new();
        private int deviceNumber;
        private long endpointRevision;

        public int DeviceNumber
        {
            get { lock (endpointLock) return deviceNumber; }
            set
            {
                lock (endpointLock)
                {
                    if (deviceNumber == value) return;
                    deviceNumber = value;
                    endpointRevision++;
                }
            }
        }

        // Devices on different servers are different devices even when their numbers or unique IDs match.
        // Alpaca servers only: an INDI device on the same endpoint is not served by Alpaca.
        public bool IsOnServer(string address, int port) => !IsIndi && IsOnEndpoint(address, port);

        public bool IsOnIndiServer(string address, int port) => IsIndi && IsOnEndpoint(address, port);

        public bool IsOnEndpoint(string address, int port) =>
            ServerPort == port && string.Equals(NormalizeServerAddress(ServerAddress), NormalizeServerAddress(address), StringComparison.OrdinalIgnoreCase);

        public static string NormalizeServerAddress(string? address) => (address ?? string.Empty).Trim().Trim('[', ']');

        internal (int Number, long Revision) CaptureEndpoint()
        {
            lock (endpointLock) return (deviceNumber, endpointRevision);
        }

        internal bool IsCurrentEndpoint(long revision)
        {
            lock (endpointLock) return endpointRevision == revision;
        }

        internal bool TryUseEndpoint(long revision, Action action)
        {
            lock (endpointLock)
            {
                if (endpointRevision != revision) return false;
                action();
                return true;
            }
        }

        internal void ChangeEndpointAndInvalidate(int number)
        {
            lock (endpointLock)
            {
                DeviceNumber = number;
                ConnectionStatus = null;
            }
        }

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(IsDeviceOk))]
        [NotifyPropertyChangedFor(nameof(IsDeviceBusy))]
        [NotifyPropertyChangedFor(nameof(IsDeviceAlert))]
        [NotifyPropertyChangedFor(nameof(IsDeviceIdle))]
        [NotifyPropertyChangedFor(nameof(IsConnected))]
        [NotifyPropertyChangedFor(nameof(IsDisconnected))]
        [NotifyPropertyChangedFor(nameof(IsConnectionUnknown))]
        [NotifyPropertyChangedFor(nameof(CanOperate))]
        private bool? connectionStatus;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(IsDeviceOk))]
        [NotifyPropertyChangedFor(nameof(IsDeviceBusy))]
        [NotifyPropertyChangedFor(nameof(IsDeviceAlert))]
        [NotifyPropertyChangedFor(nameof(IsDeviceIdle))]
        [NotifyPropertyChangedFor(nameof(CanChangeConnection))]
        [NotifyPropertyChangedFor(nameof(CanDisconnect))]
        private bool activityInProgress;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(IsDeviceOk))]
        [NotifyPropertyChangedFor(nameof(IsDeviceBusy))]
        [NotifyPropertyChangedFor(nameof(IsDeviceAlert))]
        [NotifyPropertyChangedFor(nameof(IsDeviceIdle))]
        [NotifyPropertyChangedFor(nameof(CanChangeConnection))]
        [NotifyPropertyChangedFor(nameof(CanDisconnect))]
        private bool localOperationInProgress;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(CanChangeConnection))]
        [NotifyPropertyChangedFor(nameof(CanDisconnect))]
        [NotifyPropertyChangedFor(nameof(CanOperate))]
        [NotifyPropertyChangedFor(nameof(IsDeviceBusy))]
        [NotifyPropertyChangedFor(nameof(IsDeviceOk))]
        [NotifyPropertyChangedFor(nameof(IsDeviceIdle))]
        private bool connectionChangeInProgress;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(IsDeviceOk))]
        [NotifyPropertyChangedFor(nameof(IsDeviceBusy))]
        [NotifyPropertyChangedFor(nameof(IsDeviceAlert))]
        [NotifyPropertyChangedFor(nameof(IsDeviceIdle))]
        private bool statusError;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(IsDeviceOk))]
        [NotifyPropertyChangedFor(nameof(IsDeviceBusy))]
        [NotifyPropertyChangedFor(nameof(IsDeviceAlert))]
        [NotifyPropertyChangedFor(nameof(IsDeviceIdle))]
        private bool operationError;

        public bool IsDeviceAlert => StatusError || OperationError;
        public bool IsDeviceBusy => !IsDeviceAlert && (ActivityInProgress || LocalOperationInProgress || ConnectionChangeInProgress);
        public bool IsDeviceOk => !IsDeviceAlert && !IsDeviceBusy && ConnectionStatus is true;
        public bool IsDeviceIdle => !IsDeviceAlert && !IsDeviceBusy && ConnectionStatus is not true;
        public bool CanChangeConnection => !ActivityInProgress && !LocalOperationInProgress && !ConnectionChangeInProgress && (this is not Camera camera || !camera.IsPlaying);
        public bool CanDisconnect => !LocalOperationInProgress && !ConnectionChangeInProgress && (this is Camera || !ActivityInProgress);
        public bool CanOperate => ConnectionStatus is true && !ConnectionChangeInProgress;
        public bool IsConnected => ConnectionStatus is true;
        public bool IsDisconnected => ConnectionStatus is false;
        public bool IsConnectionUnknown => ConnectionStatus is null;
    }
}
