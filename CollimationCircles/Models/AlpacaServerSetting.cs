namespace CollimationCircles.Models
{
    // One persisted Alpaca server entry.
    public class AlpacaServerSetting
    {
        public const string DefaultAddress = "127.0.0.1";
        public const int DefaultPort = 11111;

        public AlpacaServerSetting()
        {
        }

        public AlpacaServerSetting(string address, int port)
        {
            Address = address;
            Port = port;
        }

        public string Address { get; set; } = DefaultAddress;
        public int Port { get; set; } = DefaultPort;
    }
}
