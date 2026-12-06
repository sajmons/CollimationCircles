using CollimationCircles.Messages;
using CollimationCircles.Models;
using CollimationCircles.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.DependencyInjection;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using System.ComponentModel;

namespace CollimationCircles.ViewModels
{
    public partial class CameraControlsViewModel : BaseViewModel
    {
        private static readonly NLog.Logger logger = NLog.LogManager.GetCurrentClassLogger();
        private readonly ICameraService cameraService;
        private readonly StreamViewModel streamViewModel;

        [ObservableProperty]
        private Camera camera = new();        

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(CanEditCameraControls))]
        private bool isPlaying;

        [ObservableProperty]
        private bool hasCameraControls;

        public bool CanEditCameraControls => IsPlaying && streamViewModel.CanControlCamera;

        public CameraControlsViewModel()
        {
            this.cameraService = Ioc.Default.GetRequiredService<ICameraService>();
            this.streamViewModel = Ioc.Default.GetRequiredService<StreamViewModel>();

            RefreshCameraContext();

            this.streamViewModel.PropertyChanged += StreamViewModel_PropertyChanged;

            WeakReferenceMessenger.Default.Register<CameraStateMessage>(this, (r, m) =>
            {
                IsPlaying = m.Value == CameraState.Playing;
                RefreshCameraContext();
            });

            Title = $"{ResSvc.TryGetString("CollimationCircles")} - {ResSvc.TryGetString("CameraControls")}";
        }

        private void StreamViewModel_PropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(StreamViewModel.SelectedCamera) ||
                e.PropertyName == nameof(StreamViewModel.IsPlaying))
            {
                RefreshCameraContext();
            }
            if (e.PropertyName == nameof(StreamViewModel.CanControlCamera))
            {
                OnPropertyChanged(nameof(CanEditCameraControls));
            }
        }

        private void RefreshCameraContext()
        {
            Camera = streamViewModel.SelectedCamera ?? new Camera();
            IsPlaying = Camera.IsPlaying;
            HasCameraControls = Camera.Controls is not null && Camera.Controls.Count > 0;
        }

        [RelayCommand]
        private void Default()
        {
            Camera.SetDefaultControls();
            logger.Info("Default camera controls buton clicked");
        }

        [RelayCommand]
        private void Apply()
        {
            cameraService.Play(Camera);

            if (!cameraService.IsAvailable)
            {
                logger.Warn("Cannot apply camera controls because CameraService is not available.");
                return;
            }

            logger.Info("Apply camera controls buton clicked");
        }
    }
}