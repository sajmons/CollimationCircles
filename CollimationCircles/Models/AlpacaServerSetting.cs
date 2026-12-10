namespace CollimationCircles.Models
{
    // One persisted device server entry; settings written before INDI support have no provider and are Alpaca.
    public class AlpacaServerSetting
    {
        public const string DefaultAddress = "127.0.0.1";
        public const int DefaultPort = 11111;
        public const int DefaultIndiPort = 7624;
        public const string AlpacaProvider = "alpaca";
        public const string IndiProvider = "indi";

        public AlpacaServerSetting()
        {
        }

        public AlpacaServerSetting(string address, int port, string provider = AlpacaProvider)
        {
            Address = address;
            Port = port;
            Provider = provider;
        }

        public string Address { get; set; } = DefaultAddress;
        public int Port { get; set; } = DefaultPort;
        public string Provider { get; set; } = AlpacaProvider;
    }
}
