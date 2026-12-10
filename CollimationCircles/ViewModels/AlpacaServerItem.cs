using CollimationCircles.Models;
using CommunityToolkit.Mvvm.ComponentModel;
using System.Threading;

namespace CollimationCircles.ViewModels
{
    // One entry of the Alpaca server list: its endpoint and connection state.
    public partial class AlpacaServerItem : ObservableObject
    {
        public AlpacaServerItem()
            : this(AlpacaServerSetting.DefaultAddress, AlpacaServerSetting.DefaultPort)
        {
        }

        public AlpacaServerItem(string address, int port)
        {
            this.address = address;
            this.port = port;
        }

        [ObservableProperty]
        private string address;

        [ObservableProperty]
        private int port;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(CanEdit))]
        private bool isConnected;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(CanEdit))]
        private bool isBusy;

        public bool CanEdit => !IsConnected && !IsBusy;

        // Cancelled when this server is disconnected, so only its own status polling stops.
        internal CancellationTokenSource? MonitorCancellation { get; set; }

        internal string TrimmedAddress => (Address ?? string.Empty).Trim();

        public bool Matches(DiscoveredDevice device) => device.IsOnServer(TrimmedAddress, Port);

        internal bool IsSameEndpoint(string otherAddress, int otherPort) =>
            Port == otherPort && string.Equals(DiscoveredDevice.NormalizeServerAddress(Address), DiscoveredDevice.NormalizeServerAddress(otherAddress), System.StringComparison.OrdinalIgnoreCase);
    }
}
