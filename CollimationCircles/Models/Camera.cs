using CommunityToolkit.Mvvm.ComponentModel;
using System.Collections.Generic;

namespace CollimationCircles.Models
{
    public partial class Camera : DiscoveredDevice
    {
        public const string ScreenCaptureProvider = "screen-capture";

        public int Index { get; set; }
        public int SensorWidth { get; set; }
        public int SensorHeight { get; set; }
        public bool IsScreenCapture => ProviderId == ScreenCaptureProvider;
        public string AlpacaUniqueId { get; set; } = string.Empty;

        [ObservableProperty]
        public List<ICameraControl> controls = [];

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(CanChangeConnection))]
        private bool isPlaying = false;        

        public void SetDefaultControls()
        {
            Controls.ForEach(c => c.SetDefault());
        }
    }
}
