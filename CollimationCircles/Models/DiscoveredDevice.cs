using CommunityToolkit.Mvvm.ComponentModel;

namespace CollimationCircles.Models
{
    public abstract partial class DiscoveredDevice : ObservableObject
    {
        public string Name { get; set; } = string.Empty;
        public int DeviceNumber { get; set; }

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(IsDeviceOk))]
        [NotifyPropertyChangedFor(nameof(IsDeviceBusy))]
        [NotifyPropertyChangedFor(nameof(IsDeviceAlert))]
        [NotifyPropertyChangedFor(nameof(IsDeviceIdle))]
        [NotifyPropertyChangedFor(nameof(IsConnected))]
        [NotifyPropertyChangedFor(nameof(IsDisconnected))]
        [NotifyPropertyChangedFor(nameof(IsConnectionUnknown))]
        private bool? connectionStatus;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(IsDeviceOk))]
        [NotifyPropertyChangedFor(nameof(IsDeviceBusy))]
        [NotifyPropertyChangedFor(nameof(IsDeviceAlert))]
        [NotifyPropertyChangedFor(nameof(IsDeviceIdle))]
        private bool activityInProgress;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(IsDeviceOk))]
        [NotifyPropertyChangedFor(nameof(IsDeviceBusy))]
        [NotifyPropertyChangedFor(nameof(IsDeviceAlert))]
        [NotifyPropertyChangedFor(nameof(IsDeviceIdle))]
        private bool localOperationInProgress;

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
        public bool IsDeviceBusy => !IsDeviceAlert && (ActivityInProgress || LocalOperationInProgress);
        public bool IsDeviceOk => !IsDeviceAlert && !IsDeviceBusy && ConnectionStatus is true;
        public bool IsDeviceIdle => !IsDeviceAlert && !IsDeviceBusy && ConnectionStatus is not true;
        public bool IsConnected => ConnectionStatus is true;
        public bool IsDisconnected => ConnectionStatus is false;
        public bool IsConnectionUnknown => ConnectionStatus is null;
    }
}
