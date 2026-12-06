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
