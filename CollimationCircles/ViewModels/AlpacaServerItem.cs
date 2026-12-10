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

        public AlpacaServerItem(string address, int port, string provider = AlpacaServerSetting.AlpacaProvider)
        {
            this.address = address;
            this.port = port;
            Provider = string.Equals(provider, AlpacaServerSetting.IndiProvider, System.StringComparison.Ordinal)
                ? AlpacaServerSetting.IndiProvider
                : AlpacaServerSetting.AlpacaProvider;
        }

        public string Provider { get; }

        public bool IsIndi => Provider == AlpacaServerSetting.IndiProvider;

        public bool IsAlpaca => !IsIndi;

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

        // Discovered devices only come from Alpaca servers.
        public bool Matches(DiscoveredDevice device) => IsAlpaca ? device.IsOnServer(TrimmedAddress, Port) : device.IsOnIndiServer(TrimmedAddress, Port);

        internal bool IsSameEndpoint(string otherAddress, int otherPort, string otherProvider = AlpacaServerSetting.AlpacaProvider) =>
            Provider == (otherProvider ?? AlpacaServerSetting.AlpacaProvider) && Port == otherPort && string.Equals(DiscoveredDevice.NormalizeServerAddress(Address), DiscoveredDevice.NormalizeServerAddress(otherAddress), System.StringComparison.OrdinalIgnoreCase);
    }
}
