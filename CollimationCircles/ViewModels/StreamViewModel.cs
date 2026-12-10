using Avalonia.Threading;
using CollimationCircles.Messages;
using CollimationCircles.Models;
using CollimationCircles.Services;
using CollimationCircles.Services.Indi;
using CollimationCircles.Services.ScreenCapturing;
using CommunityToolkit.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.DependencyInjection;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using HanumanInstitute.MvvmDialogs;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace CollimationCircles.ViewModels
{
    public partial class StreamViewModel : BaseViewModel, IViewClosed
    {
        private static readonly NLog.Logger logger = NLog.LogManager.GetCurrentClassLogger();
        private readonly ICameraControlService cameraControlService;
        private readonly IIndiServerService? indiServerService;
        private readonly ICameraService cameraService;
        private readonly ITelescopeControlService telescopeControlService;
        private int telescopeMotionStartInProgress;
        private CancellationTokenSource? telescopeMotionStartCancellation;
        private bool telescopeMotionStopRequested;
        private bool telescopeMotionTransition;
        private TaskCompletionSource? telescopeMotionCompletion;
        private readonly SemaphoreSlim telescopeSettingsGate = new(1, 1);
        private static readonly TimeSpan TelescopeTrackingReadbackDelay = TimeSpan.FromMilliseconds(700);
        private const int TelescopeTrackingReadbackAttempts = 4;
        private bool suppressTelescopeStateDispatch;
        private long telescopeSelectionVersion;
        private Task? telescopeSelectionTask;
        private long? telescopeBusySelectionVersion;
        private ObservableCollection<TelescopeMount>? trackedTelescopeMounts;

        [ObservableProperty]
        [NotifyCanExecuteChangedFor(nameof(PlayPauseCommand))]
        //[RegularExpression(
        //    Constraints.MurlRegEx,
        //    ErrorMessage = "Invalid URL address")]
        private string fullAddress = string.Empty;

        public bool CanExecutePlayPause
        {
            get => SelectedCamera?.LocalOperationInProgress is not true &&
                (IsPlaying || (SelectedCamera is not null && !string.IsNullOrEmpty(SelectedCamera.Name) && CanControlCamera));
        }

        public bool CanControlCamera => SelectedCamera?.CanOperate is true &&
            (SelectedCamera.APIType is not (APIType.Alpaca or APIType.Indi) || ServerOf(SelectedCamera)?.IsConnected is true);

        [ObservableProperty]
        [NotifyCanExecuteChangedFor(nameof(BinningIncreaseCommand))]
        [NotifyCanExecuteChangedFor(nameof(BinningDecreaseCommand))]
        [NotifyCanExecuteChangedFor(nameof(ResetControlsCommand))]
        [NotifyCanExecuteChangedFor(nameof(PlayPauseCommand))]
        private bool isPlaying = false;

        [ObservableProperty]
        public SettingsViewModel settingsViewModel;

        [ObservableProperty]
        private bool pinVideoWindowToMainWindow = true;

        [ObservableProperty]
        private INotifyPropertyChanged? settingsDialogViewModel;

        [ObservableProperty]
        private ObservableCollection<Camera> cameraList = [];

        public bool HasCameras => CameraList.Count > 0;

        public IEnumerable<Camera> AlpacaCameras => CameraList.Where(camera => camera.APIType is APIType.Alpaca);

        [ObservableProperty]
        [NotifyCanExecuteChangedFor(nameof(PlayPauseCommand))]
        private Camera? selectedCamera;

        private readonly Camera? screenCaptureCamera;

        public ObservableCollection<AlpacaServerItem> AlpacaServers { get; } = [];

        // At least one server is connected.
        public bool IsServerConnected => AlpacaServers.Any(server => server.IsConnected);

        public bool HasMultipleConnectedServers => AlpacaServers.Count(server => server.IsConnected) > 1;

        // A device belongs to the server it was discovered on; the same device number on another server is another device.
        private AlpacaServerItem? ServerOf(DiscoveredDevice? device) =>
            device is null ? null : AlpacaServers.FirstOrDefault(server => server.Matches(device));

        private bool IsServerReadyFor(DiscoveredDevice? device) =>
            ServerOf(device) is { IsConnected: true, IsBusy: false };

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(HasTelescopeMounts))]
        [NotifyPropertyChangedFor(nameof(CanControlTelescope))]
        private ObservableCollection<TelescopeMount> telescopeMounts = [];

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(CanControlTelescope))]
        private TelescopeMount? selectedTelescopeMount;

        [ObservableProperty]
        private bool telescopeTracking;

        [ObservableProperty]
        private bool telescopeParked;

        [ObservableProperty]
        private bool invertTelescopeUpDown;

        [ObservableProperty]
        private bool invertTelescopeLeftRight;

        [ObservableProperty]
        private ObservableCollection<double> telescopeSpeeds = [.. TelescopeSpeedScale.Multipliers];

        [ObservableProperty]
        private double selectedTelescopeSpeed = 64d;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(CanControlTelescope))]
        private bool isTelescopeBusy;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(CanControlTelescope))]
        private bool isTelescopeMoving;

        [ObservableProperty]
        private bool isCaptureProgressVisible;

        [ObservableProperty]
        private bool isCaptureProgressIndeterminate;

        [ObservableProperty]
        private double captureProgressValue;

        [ObservableProperty]
        private string captureProgressText = string.Empty;

        public bool HasTelescopeMounts => TelescopeMounts.Count > 0;

        private readonly INotificationService notificationService;

        public bool CanControlTelescope =>
            IsServerReadyFor(SelectedTelescopeMount)
            && (!IsTelescopeBusy || telescopeMotionTransition)
            && SelectedTelescopeMount?.CanOperate is true
            && HasTelescopeMounts;

        public bool CanHoldTelescopeDirection => CanControlTelescope && !TelescopeParked;

        public bool CanStopTelescope => CanExecuteStopTelescopeMotion();

        public StreamViewModel(INotificationService notificationService)
            : this(notificationService, Ioc.Default.GetRequiredService<ITelescopeControlService>(), Ioc.Default.GetRequiredService<IDeviceStatusService>(), Ioc.Default.GetRequiredService<ICameraService>())
        {
        }

        internal StreamViewModel(INotificationService notificationService, ITelescopeControlService telescopeClient, IDeviceStatusService statusService)
            : this(notificationService, telescopeClient, statusService, Ioc.Default.GetRequiredService<ICameraService>())
        {
        }


        internal StreamViewModel(INotificationService notificationService, ITelescopeControlService telescopeClient, IDeviceStatusService statusService, ICameraService cameraService)
            : this(notificationService, telescopeClient, statusService, cameraService, Ioc.Default.GetRequiredService<IFocuserControlService>())
        {
        }

        internal StreamViewModel(INotificationService notificationService, ITelescopeControlService telescopeClient, IDeviceStatusService statusService, ICameraService cameraService, IFocuserControlService focuserControlService, ICameraControlService? cameraControlService = null, IIndiServerService? indiServerService = null)
        {
            this.notificationService = notificationService;
            this.indiServerService = indiServerService ?? Ioc.Default.GetService<IIndiServerService>();
            telescopeControlService = telescopeClient ?? throw new ArgumentNullException(nameof(telescopeClient));
            deviceStatusService = statusService ?? throw new ArgumentNullException(nameof(statusService));
            this.focuserControlService = focuserControlService ?? throw new ArgumentNullException(nameof(focuserControlService));
            captureProgressText = ResSvc.TryGetString("WaitingForFrame");
            this.cameraService = cameraService ?? throw new ArgumentNullException(nameof(cameraService));
            this.settingsViewModel = Ioc.Default.GetRequiredService<SettingsViewModel>();
            this.cameraControlService = cameraControlService ?? Ioc.Default.GetRequiredService<ICameraControlService>();
            FullAddress = this.cameraService.FullAddress;

            PinVideoWindowToMainWindow = settingsViewModel.PinVideoWindowToMainWindow;
            AlpacaServers.CollectionChanged += AlpacaServers_CollectionChanged;
            foreach (var server in settingsViewModel.GetAlpacaServers())
            {
                if (!AlpacaServers.Any(item => item.IsSameEndpoint(server.Address, server.Port, server.Provider)))
                {
                    AlpacaServers.Add(new AlpacaServerItem(server.Address, server.Port, server.Provider));
                }
            }

            WeakReferenceMessenger.Default.Register<CameraStateMessage>(this, (r, m) =>
            {
                switch (m.Value)
                {
                    case CameraState.Opening:
                        IsCaptureProgressVisible = false;
                        if (SelectedCamera is not null)
                        {
                            SelectedCamera.OperationError = false;
                            SelectedCamera.LocalOperationInProgress = true;
                        }
                        MediaPlayer_Opening();
                        break;
                    case CameraState.Stopping:
                        IsCaptureProgressVisible = false;
                        if (SelectedCamera is not null)
                        {
                            SelectedCamera.LocalOperationInProgress = true;
                        }
                        break;
                    case CameraState.StopFailed:
                        if (SelectedCamera is not null)
                        {
                            SelectedCamera.LocalOperationInProgress = false;
                            SelectedCamera.OperationError = true;
                        }
                        notificationService.ShowError(ResSvc.TryGetString("ImageSource"), ResSvc.TryGetString("CaptureStopUnconfirmed"));
                        break;
                    case CameraState.Stopped:
                        IsCaptureProgressVisible = false;
                        if (SelectedCamera is not null)
                        {
                            SelectedCamera.LocalOperationInProgress = false;
                            SelectedCamera.OperationError = m.Failed;
                        }
                        if (m.Failed)
                        {
                            notificationService.ShowError(ResSvc.TryGetString("ImageSource"), ResSvc.TryGetString("CaptureFailed"));
                        }
                        MediaPlayer_Closed();
                        break;
                    case CameraState.Playing:
                        if (SelectedCamera is not null)
                        {
                            SelectedCamera.LocalOperationInProgress = false;
                        }
                        MediaPlayer_Playing();
                        break;
                }
                PlayPauseCommand.NotifyCanExecuteChanged();
            });

            WeakReferenceMessenger.Default.Register<CameraCaptureProgressMessage>(this, (r, m) =>
            {
                Dispatcher.UIThread.Post(() => cameraService.TryUseGeneration(m.Generation, () =>
                {
                    var progress = m.Value;
                    IsCaptureProgressVisible = true;
                    IsCaptureProgressIndeterminate = progress.Stage == CameraCaptureStage.Downloading;
                    CaptureProgressValue = progress.Progress;
                    CaptureProgressText = progress.Status;
                }));
            });

            if (ScreenCaptureBackendFactory.IsSupported)
            {
                screenCaptureCamera = new Camera
                {
                    Name = ResSvc.TryGetString("BackgroundScreen"),
                    APIType = APIType.ScreenCapture,
                    ConnectionStatus = false
                };
            }
            else
            {
                logger.Info("Background screen capture is not supported on this platform.");
            }

            CameraList = BuildCameraList([]);
            TelescopeMounts.CollectionChanged += TelescopeMounts_CollectionChanged;
            Focusers.CollectionChanged += Focusers_CollectionChanged;
        }

        private ObservableCollection<Camera> BuildCameraList(IEnumerable<Camera> alpacaCameras)
        {
            var cameras = new ObservableCollection<Camera>();
            if (screenCaptureCamera is not null)
            {
                cameras.Add(screenCaptureCamera);
            }

            foreach (var camera in alpacaCameras)
            {
                cameras.Add(camera);
            }

            return cameras;
        }

        partial void OnCameraListChanged(ObservableCollection<Camera>? oldValue, ObservableCollection<Camera> newValue)
        {
            if (oldValue is not null)
            {
                oldValue.CollectionChanged -= CameraList_CollectionChanged;
            }

            if (newValue is not null)
            {
                newValue.CollectionChanged += CameraList_CollectionChanged;
            }

            if (newValue?.LastOrDefault() is Camera camera)
            {
                notificationService.ShowInfo(ResSvc.TryGetString("ImageSourceDiscovered"), camera.Name);
            }

            OnPropertyChanged(nameof(HasCameras));
            OnPropertyChanged(nameof(AlpacaCameras));
        }

        partial void OnTelescopeMountsChanged(ObservableCollection<TelescopeMount> value)
        {
            if (trackedTelescopeMounts is not null)
            {
                trackedTelescopeMounts.CollectionChanged -= TelescopeMounts_CollectionChanged;
            }

            trackedTelescopeMounts = value;

            if (trackedTelescopeMounts is not null)
            {
                trackedTelescopeMounts.CollectionChanged += TelescopeMounts_CollectionChanged;
            }

            OnPropertyChanged(nameof(HasTelescopeMounts));
            OnPropertyChanged(nameof(CanControlTelescope));
            OnPropertyChanged(nameof(CanHoldTelescopeDirection));
        }

        private void CameraList_CollectionChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
        {
            OnPropertyChanged(nameof(HasCameras));
            OnPropertyChanged(nameof(AlpacaCameras));
        }

        private void TelescopeMounts_CollectionChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
        {
            OnPropertyChanged(nameof(HasTelescopeMounts));
            OnPropertyChanged(nameof(CanControlTelescope));
            OnPropertyChanged(nameof(CanHoldTelescopeDirection));
        }

        partial void OnSelectedTelescopeMountChanged(TelescopeMount? oldValue, TelescopeMount? newValue)
        {
            telescopeSelectionVersion++;
            if (oldValue is not null)
            {
                oldValue.PropertyChanged -= SelectedDevice_PropertyChanged;
                oldValue.LocalOperationInProgress = false;
            }
            if (newValue is not null)
            {
                newValue.PropertyChanged += SelectedDevice_PropertyChanged;
            }
            OnPropertyChanged(nameof(CanControlTelescope));
            OnPropertyChanged(nameof(CanHoldTelescopeDirection));
            StartTelescopeMotionCommand.NotifyCanExecuteChanged();
            StopTelescopeMotionCommand.NotifyCanExecuteChanged();

            ResetTelescopeCoordinates();
            if (newValue is null)
            {
                ClearSelectionBusyIfOwned();
                suppressTelescopeStateDispatch = true;
                TelescopeTracking = false;
                TelescopeParked = false;
                suppressTelescopeStateDispatch = false;
                return;
            }

            telescopeSelectionTask = SelectTelescopeMountAsync(newValue);
        }

        private void ClearSelectionBusyIfOwned()
        {
            if (telescopeBusySelectionVersion.HasValue && telescopeMotionCompletion is null && telescopeSettingsGate.CurrentCount == 1)
                IsTelescopeBusy = false;
            telescopeBusySelectionVersion = null;
        }

        partial void OnTelescopeParkedChanged(bool value)
        {
            OnPropertyChanged(nameof(CanHoldTelescopeDirection));
            StartTelescopeMotionCommand.NotifyCanExecuteChanged();

            if (suppressTelescopeStateDispatch || SelectedTelescopeMount is null)
            {
                return;
            }

            _ = SetParkedStateAsync(value);
        }

        partial void OnTelescopeTrackingChanged(bool value)
        {
            if (suppressTelescopeStateDispatch || SelectedTelescopeMount is null)
            {
                return;
            }

            _ = SetTrackingStateAsync(value);
        }

        partial void OnIsTelescopeBusyChanged(bool value)
        {
            UpdateTelescopeOperationStatus();
            OnPropertyChanged(nameof(CanControlTelescope));
            OnPropertyChanged(nameof(CanHoldTelescopeDirection));
            OnPropertyChanged(nameof(CanStopTelescope));
            StartTelescopeMotionCommand.NotifyCanExecuteChanged();
            StopTelescopeMotionCommand.NotifyCanExecuteChanged();
        }

        partial void OnIsTelescopeMovingChanged(bool value)
        {
            UpdateTelescopeOperationStatus();
            OnPropertyChanged(nameof(CanStopTelescope));
            StartTelescopeMotionCommand.NotifyCanExecuteChanged();
            StopTelescopeMotionCommand.NotifyCanExecuteChanged();
        }

        private void UpdateTelescopeOperationStatus()
        {
            if (SelectedTelescopeMount is not null)
            {
                SelectedTelescopeMount.LocalOperationInProgress = IsTelescopeBusy || IsTelescopeMoving;
            }
        }

        private void AlpacaServers_CollectionChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
        {
            if (e.OldItems is not null)
            {
                foreach (AlpacaServerItem server in e.OldItems)
                {
                    server.PropertyChanged -= AlpacaServer_PropertyChanged;
                }
            }
            if (e.NewItems is not null)
            {
                foreach (AlpacaServerItem server in e.NewItems)
                {
                    server.PropertyChanged += AlpacaServer_PropertyChanged;
                }
            }
            RaiseServerStateChanged();
        }

        private void AlpacaServer_PropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (sender is not AlpacaServerItem server)
            {
                return;
            }
            if (e.PropertyName == nameof(AlpacaServerItem.IsConnected))
            {
                RaiseServerStateChanged();
                UpdateServerMonitoring(server, server.IsConnected);
            }
            else if (e.PropertyName == nameof(AlpacaServerItem.IsBusy))
            {
                RaiseServerStateChanged();
            }
        }

        private void RaiseServerStateChanged()
        {
            OnPropertyChanged(nameof(IsServerConnected));
            OnPropertyChanged(nameof(HasMultipleConnectedServers));
            OnPropertyChanged(nameof(CanControlCamera));
            OnPropertyChanged(nameof(CanControlTelescope));
            OnPropertyChanged(nameof(CanHoldTelescopeDirection));
            OnPropertyChanged(nameof(CanControlFocuser));
            OnPropertyChanged(nameof(CanMoveFocuser));
            OnPropertyChanged(nameof(CanHaltFocuser));
            PlayPauseCommand.NotifyCanExecuteChanged();
            BinningIncreaseCommand.NotifyCanExecuteChanged();
            BinningDecreaseCommand.NotifyCanExecuteChanged();
            ResetControlsCommand.NotifyCanExecuteChanged();
            StartTelescopeMotionCommand.NotifyCanExecuteChanged();
            StopTelescopeMotionCommand.NotifyCanExecuteChanged();
        }

        private void MediaPlayer_Opening()
        {
            logger.Trace($"MediaPlayer opening");

            ShowWebCamStream();
            IsPlaying = SelectedCamera?.APIType is APIType.Alpaca or APIType.Indi or APIType.ScreenCapture || cameraService.IsPlaying;
            SelectedCamera?.IsPlaying = IsPlaying;
        }

        private void MediaPlayer_Playing()
        {
            logger.Trace($"MediaPlayer playing");
            IsPlaying = true;
            SelectedCamera?.IsPlaying = IsPlaying;
        }

        private void MediaPlayer_Closed()
        {
            logger.Trace($"MediaPlayer closed");

            CloseWebCamStream();
            IsPlaying = false;
            SelectedCamera?.IsPlaying = IsPlaying;
        }

        [RelayCommand(CanExecute = nameof(CanExecutePlayPause))]
        private async Task PlayPause()
        {
            await StartSelectedCameraAsync();
        }

        private async Task StartSelectedCameraAsync()
        {
            Guard.IsNotNull(SelectedCamera);

            logger.Info($"PlayPause clicked: camera='{SelectedCamera.Name}', APIType={SelectedCamera.APIType}, FullAddress='{FullAddress}'");

            if (!IsPlaying)
            {
                if (SelectedCamera.APIType is APIType.ScreenCapture)
                {
                    notificationService.ShowInfo(ResSvc.TryGetString("ScreenCaptureHintTitle"), ResSvc.TryGetString("ScreenCaptureHintMessage"));
                }

                await cameraService.Play(SelectedCamera);
            }
            else
            {
                var camera = SelectedCamera;
                try
                {
                    await cameraService.Stop(camera);
                }
                catch (Exception ex)
                {
                    logger.Error(ex, "Could not stop the imaging device.");
                    return;
                }
                notificationService.ShowInfo(ResSvc.TryGetString("ImageSource"), ResSvc.TryGetString("VideoSourceStopped"));
            }
        }

        public bool CanExecuteZoom
        {
            get => IsPlaying && CanControlCamera;
        }

        private void ChangeBinning(int delta)
        {
            if (SelectedCamera?.Controls.FirstOrDefault(c => c.Name == ControlType.Binning) is not ICameraControl bin)
            {
                return;
            }

            double next = Math.Clamp(bin.Value + delta, bin.Min, bin.Max);
            if (next != bin.Value)
            {
                bin.Value = next;
            }
        }

        [RelayCommand(CanExecute = nameof(CanExecuteZoom))]
        private void BinningIncrease() => ChangeBinning(1);

        [RelayCommand(CanExecute = nameof(CanExecuteZoom))]
        private void BinningDecrease() => ChangeBinning(-1);

        [RelayCommand(CanExecute = nameof(CanExecuteZoom))]
        private void ResetControls()
        {
            SelectedCamera?.SetDefaultControls();
        }

        private void ShowWebCamStream()
        {
            var request = Interlocked.Increment(ref windowRequest);
            Dispatcher.UIThread.Post(() =>
            {
                if (request != Volatile.Read(ref windowRequest)) return;
                DialogService.Show<StreamViewModel>(null, this);
                logger.Trace($"Opened web camera stream window");
            });
        }

        private int windowRequest;

        private void CloseWebCamStream()
        {
            var request = Interlocked.Increment(ref windowRequest);
            Dispatcher.UIThread.Post(() =>
            {
                if (request != Volatile.Read(ref windowRequest)) return;
                try
                {
                    DialogService.Close(this);
                    logger.Trace($"Closed web camera stream window");
                }
                catch (Exception exc)
                {
                    logger.Warn($"Unable to close video dialog. Probably closed by a user. {exc.Message}");
                }
            });
        }

        partial void OnPinVideoWindowToMainWindowChanged(bool oldValue, bool newValue)
        {
            settingsViewModel.PinVideoWindowToMainWindow = newValue;
        }

        partial void OnIsPlayingChanged(bool oldValue, bool newValue)
        {
            if (SelectedCamera is not null)
            {
                SelectedCamera.IsPlaying = newValue;
            }
        }

        // Always enabled: pressing it while connected stops activity and disconnects every device of that server before the server itself.
        [RelayCommand(AllowConcurrentExecutions = true)]
        private async Task ToggleServerConnection(AlpacaServerItem? server)
        {
            if (server is null)
            {
                return;
            }
            if (server.IsBusy)
            {
                logger.Info("Ignored the server connection request because another one is in progress.");
                return;
            }
            if (server.IsIndi)
            {
                await ToggleIndiServerConnectionAsync(server);
                return;
            }
            var connecting = !server.IsConnected;
            var address = server.TrimmedAddress;
            var port = server.Port;
            server.IsBusy = true;
            try
            {
                if (server.IsConnected)
                {
                    var focuserOnServer = SelectedFocuser is { } focuser && focuser.IsOnServer(address, port);
                    if (IsFocuserBusy && (focuserOnServer || SelectedFocuser is null))
                    {
                        if (SelectedFocuser is not null)
                            ReportDeviceGroupConflict(SelectedFocuser);
                        else
                        {
                            logger.Warn("Cannot disconnect while focuser selection is in progress.");
                            notificationService.ShowError(ResSvc.TryGetString("AlpacaServerNotificationTitle"), ResSvc.TryGetString("DeviceGroupConflict"));
                        }
                        return;
                    }
                    if (focuserOnServer && IsFocuserMoving && !await TryHaltFocuserAsync())
                    {
                        return;
                    }
                    if (SelectedTelescopeMount is { } mount && mount.IsOnServer(address, port))
                    {
                        await StopTelescopeMotion();
                        if (IsTelescopeMoving)
                        {
                            return;
                        }
                    }
                    if (IsPlaying && SelectedCamera is { APIType: APIType.Alpaca } playing && playing.IsOnServer(address, port))
                    {
                        try
                        {
                            await cameraService.Stop(playing);
                        }
                        catch (Exception ex)
                        {
                            logger.Error(ex, "Could not stop the imaging device before disconnecting the server.");
                            return;
                        }
                    }
                    await DisconnectAllDevicesAsync(address, port);
                    UpdateServerMonitoring(server, false);

                    try
                    {
                        await cameraControlService.DisconnectServer(address, port);
                    }
                    catch (Exception ex)
                    {
                        logger.Error(ex, "Could not confirm Alpaca server disconnection.");
                        foreach (var camera in AlpacaCameras.Where(camera => camera.IsOnServer(address, port)))
                        {
                            camera.ConnectionStatus = null;
                            camera.OperationError = true;
                        }
                        UpdateServerMonitoring(server, true);
                        notificationService.ShowError(ResSvc.TryGetString("AlpacaServerNotificationTitle"), ResSvc.TryGetString("AlpacaServerDisconnectionFailure"));
                        return;
                    }
                    RemoveServerCameras(address, port);
                    await ReleaseTelescopeServerAsync(address, port);
                    await ReleaseFocuserServerAsync(address, port);
                    server.IsConnected = false;
                    notificationService.ShowSuccess(ResSvc.TryGetString("AlpacaServerNotificationTitle"), ResSvc.TryGetString("AlpacaServerDisconnectionSuccess"));
                    return;
                }

                if (AlpacaServers.Any(other => !ReferenceEquals(other, server) && other.IsSameEndpoint(address, port)))
                {
                    connecting = false;
                    notificationService.ShowError(ResSvc.TryGetString("AlpacaServerNotificationTitle"), ResSvc.TryGetString("DuplicateServer"));
                    return;
                }
                PersistServers();

                var cameras = await Task.Run(() => cameraControlService.ConnectServer(address, port)).WaitAsync(TimeSpan.FromSeconds(10));
                AddServerCameras(cameras, address, port);
                await RefreshTelescopeMountsAsync(address, port);
                await RefreshFocusersAsync(address, port);
                server.IsConnected = true;
            }
            catch (TimeoutException ex)
            {
                logger.Warn(ex, $"Connection to Alpaca server {address}:{port} timed out");
                await DropServerAsync(server, address, port);
            }
            catch (Exception ex)
            {
                logger.Error(ex, "Alpaca server connect/disconnect failed");
                await DropServerAsync(server, address, port);
            }
            finally
            {
                server.IsBusy = false;
            }

            if (connecting)
            {
                if (server.IsConnected)
                {
                    notificationService.ShowSuccess(ResSvc.TryGetString("AlpacaServerNotificationTitle"), ResSvc.TryGetString("AlpacaServerConnectionSuccess"));
                }
                else
                {
                    notificationService.ShowError(ResSvc.TryGetString("AlpacaServerNotificationTitle"), ResSvc.TryGetString("AlpacaServerConnectionFailure"));
                }
            }
        }

        private async Task ToggleIndiServerConnectionAsync(AlpacaServerItem server)
        {
            var title = ResSvc.TryGetString("IndiServerNotificationTitle");
            var address = server.TrimmedAddress;
            var port = server.Port;
            if (indiServerService is null)
            {
                logger.Error("INDI server service is not registered.");
                notificationService.ShowError(title, ResSvc.TryGetString("IndiServerConnectionFailure"));
                return;
            }

            server.IsBusy = true;
            try
            {
                if (server.IsConnected)
                {
                    var focuserOnServer = SelectedFocuser is { } selectedFocuser && selectedFocuser.IsOnIndiServer(address, port);
                    if (focuserOnServer && IsFocuserBusy)
                    {
                        ReportDeviceGroupConflict(SelectedFocuser!);
                        return;
                    }
                    if (focuserOnServer && IsFocuserMoving && !await TryHaltFocuserAsync())
                    {
                        return;
                    }
                    if (SelectedTelescopeMount is { } mount && mount.IsOnIndiServer(address, port))
                    {
                        await StopTelescopeMotion();
                        if (IsTelescopeMoving)
                        {
                            return;
                        }
                    }
                    if (!await TryStopIndiCameraAsync(address, port))
                    {
                        return;
                    }
                    await DisconnectAllDevicesAsync(address, port, indi: true);
                    await indiServerService.DisconnectAsync(address, port);
                    await ReleaseIndiFocuserServerAsync(address, port);
                    await ReleaseIndiTelescopeServerAsync(address, port);
                    RemoveIndiDevices(address, port);
                    server.IsConnected = false;
                    notificationService.ShowSuccess(title, ResSvc.TryGetString("IndiServerDisconnectionSuccess"));
                    return;
                }

                if (AlpacaServers.Any(other => !ReferenceEquals(other, server) && other.IsSameEndpoint(address, port, server.Provider)))
                {
                    notificationService.ShowError(title, ResSvc.TryGetString("DuplicateServer"));
                    return;
                }
                PersistServers();

                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                var devices = await indiServerService.ConnectAsync(address, port,
                    changed => Dispatcher.UIThread.Post(() => OnIndiDevicesChanged(server, changed)),
                    () => Dispatcher.UIThread.Post(() => OnIndiServerLost(server)), timeout.Token);
                logger.Info("Connected to INDI server {0}:{1}, devices: {2}", address, port, devices.Count == 0 ? "none" : string.Join(", ", devices.Select(device => device.Name)));
                server.IsConnected = true;
                ApplyIndiDevices(address, port, devices);
                notificationService.ShowSuccess(title, ResSvc.TryGetString("IndiServerConnectionSuccess"));
            }
            catch (Exception ex)
            {
                logger.Warn(ex, "Connection to INDI server {0}:{1} failed", address, port);
                server.IsConnected = false;
                notificationService.ShowError(title, ResSvc.TryGetString("IndiServerConnectionFailure"));
            }
            finally
            {
                server.IsBusy = false;
            }
        }

        private async void OnIndiServerLost(AlpacaServerItem server)
        {
            if (!server.IsConnected || server.IsBusy)
            {
                return;
            }
            try
            {
                await indiServerService!.DisconnectAsync(server.TrimmedAddress, server.Port);
            }
            catch (Exception ex)
            {
                logger.Warn(ex, "Could not release the lost INDI server connection.");
            }
            await TryStopIndiCameraAsync(server.TrimmedAddress, server.Port);
            await ReleaseIndiFocuserServerAsync(server.TrimmedAddress, server.Port);
            await ReleaseIndiTelescopeServerAsync(server.TrimmedAddress, server.Port);
            RemoveIndiDevices(server.TrimmedAddress, server.Port);
            server.IsConnected = false;
            notificationService.ShowError(ResSvc.TryGetString("IndiServerNotificationTitle"), ResSvc.TryGetString("IndiServerConnectionLost"));
        }

        private async Task DropServerAsync(AlpacaServerItem server, string address, int port)
        {
            server.IsConnected = false;
            RemoveServerCameras(address, port);
            await ReleaseTelescopeServerAsync(address, port);
            await ReleaseFocuserServerAsync(address, port);
        }

        private void AddServerCameras(IEnumerable<Camera> cameras, string address, int port)
        {
            foreach (var camera in cameras)
            {
                StampServer(camera, address, port);
                CameraList.Add(camera);
            }

            if (CameraList.LastOrDefault() is Camera last)
            {
                notificationService.ShowInfo(ResSvc.TryGetString("ImageSourceDiscovered"), last.Name);
            }
        }

        private void RemoveServerCameras(string address, int port)
        {
            var owned = CameraList.Where(camera => camera.APIType is APIType.Alpaca && camera.IsOnServer(address, port)).ToArray();
            if (SelectedCamera is { } selected && owned.Contains(selected))
            {
                SelectedCamera = null;
            }
            foreach (var camera in owned)
            {
                CameraList.Remove(camera);
            }
        }

        // Discovery services stamp the server; this only covers devices that arrive without it.
        private static void StampServer(DiscoveredDevice device, string address, int port)
        {
            if (string.IsNullOrEmpty(device.ServerAddress))
            {
                device.ServerAddress = address;
                device.ServerPort = port;
            }
        }

        [RelayCommand]
        private void AddServer(string? provider)
        {
            var indi = provider == AlpacaServerSetting.IndiProvider;
            var providerId = indi ? AlpacaServerSetting.IndiProvider : AlpacaServerSetting.AlpacaProvider;
            var port = indi ? AlpacaServerSetting.DefaultIndiPort : AlpacaServerSetting.DefaultPort;
            while (AlpacaServers.Any(server => server.IsSameEndpoint(AlpacaServerSetting.DefaultAddress, port, providerId)))
            {
                port++;
            }
            TryAddServer(AlpacaServerSetting.DefaultAddress, port, providerId);
        }

        internal bool TryAddServer(string address, int port, string provider = AlpacaServerSetting.AlpacaProvider)
        {
            if (AlpacaServers.Any(server => server.IsSameEndpoint(address, port, provider)))
            {
                notificationService.ShowError(ResSvc.TryGetString("AlpacaServerNotificationTitle"), ResSvc.TryGetString("DuplicateServer"));
                return false;
            }
            AlpacaServers.Add(new AlpacaServerItem(address, port, provider));
            PersistServers();
            return true;
        }

        [RelayCommand]
        private void RemoveServer(AlpacaServerItem? server)
        {
            if (server is null || !server.CanEdit)
            {
                return;
            }
            AlpacaServers.Remove(server);
            PersistServers();
        }

        private void PersistServers() =>
            SettingsViewModel.SetAlpacaServers(AlpacaServers.Select(server => new AlpacaServerSetting(server.TrimmedAddress, server.Port, server.Provider)));

        private bool CanExecuteTelescopeMotion() =>
            ViewModelCommandGuards.CanStartTelescopeMotion(CanControlTelescope, IsTelescopeBusy, IsTelescopeMoving, TelescopeParked);

        private bool CanExecuteStopTelescopeMotion() =>
            ViewModelCommandGuards.CanStopTelescopeMotion(telescopeMotionStartInProgress != 0, IsTelescopeMoving);

        [RelayCommand(CanExecute = nameof(CanExecuteTelescopeMotion))]
        private async Task StartTelescopeMotion(TelescopeDirection direction)
        {
            if (Interlocked.CompareExchange(ref telescopeMotionStartInProgress, 1, 0) != 0)
            {
                return;
            }

            if (SelectedTelescopeMount is null)
            {
                Interlocked.Exchange(ref telescopeMotionStartInProgress, 0);
                return;
            }

            var mount = SelectedTelescopeMount;
            var mappedDirection = MapDirection(direction);
            using var cancellation = new CancellationTokenSource();
            telescopeMotionStartCancellation = cancellation;
            telescopeMotionStopRequested = false;
            telescopeMotionTransition = true;
            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            telescopeMotionCompletion = completion;
            mount.OperationError = false;
            IsTelescopeBusy = true;
            StopTelescopeMotionCommand.NotifyCanExecuteChanged();
            try
            {
                await telescopeControlService.StartMotion(mappedDirection, TelescopeSpeedScale.ToDegreesPerSecond(SelectedTelescopeSpeed), cancellation.Token);
                IsTelescopeMoving = true;
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
            }
            catch (MotionNotStartedException ex)
            {
                mount.OperationError = true;
                logger.Warn(ex, "Telescope motion was not started because a safe idle state was not confirmed.");
            }
            catch (Exception ex)
            {
                mount.OperationError = true;
                telescopeMotionStopRequested = true;
                logger.Error(ex, $"Failed to start telescope motion for direction '{mappedDirection}'.");
            }
            finally
            {
                telescopeMotionStartCancellation = null;
                if (telescopeMotionStopRequested)
                {
                    await StopTelescopeMotionCoreAsync(mount);
                }
                Interlocked.Exchange(ref telescopeMotionStartInProgress, 0);
                telescopeMotionTransition = false;
                IsTelescopeBusy = false;
                telescopeMotionCompletion = null;
                completion.TrySetResult();
                StopTelescopeMotionCommand.NotifyCanExecuteChanged();
            }
        }

        [RelayCommand(CanExecute = nameof(CanExecuteStopTelescopeMotion))]
        private async Task StopTelescopeMotion()
        {
            if (telescopeMotionCompletion is { } pending)
            {
                if (telescopeMotionStartInProgress != 0)
                {
                    telescopeMotionStopRequested = true;
                    telescopeMotionStartCancellation?.Cancel();
                }
                await pending.Task;
                return;
            }

            if (!IsTelescopeMoving || SelectedTelescopeMount is not { } mount)
            {
                return;
            }

            telescopeMotionTransition = true;
            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            telescopeMotionCompletion = completion;
            IsTelescopeBusy = true;
            try
            {
                await StopTelescopeMotionCoreAsync(mount);
            }
            finally
            {
                telescopeMotionTransition = false;
                IsTelescopeBusy = false;
                telescopeMotionCompletion = null;
                completion.TrySetResult();
            }
        }

        private async Task StopTelescopeMotionCoreAsync(TelescopeMount mount)
        {
            var endpointRevision = mount.CaptureEndpoint().Revision;
            try
            {
                await telescopeControlService.StopMotion();
                if (!mount.IsCurrentEndpoint(endpointRevision) || !ReferenceEquals(mount, SelectedTelescopeMount))
                {
                    ReportTelescopeStopUnconfirmed(mount);
                    return;
                }
                IsTelescopeMoving = false;
            }
            catch (Exception ex)
            {
                if (!mount.IsCurrentEndpoint(endpointRevision) || !ReferenceEquals(mount, SelectedTelescopeMount))
                {
                    ReportTelescopeStopUnconfirmed(mount);
                    return;
                }
                mount.OperationError = true;
                IsTelescopeMoving = true;
                logger.Error(ex, "Failed to stop telescope motion.");
                notificationService.ShowError(ResSvc.TryGetString("TelescopeControls"), ResSvc.TryGetString("TelescopeStopUnconfirmed"));
            }
        }

        private void ReportTelescopeStopUnconfirmed(TelescopeMount mount)
        {
            IsTelescopeMoving = true;
            logger.Warn("Telescope stop is unconfirmed because its identity or endpoint changed.");
            ReportIdentityChangeManualStop(mount, "TelescopeControls");
        }

        [RelayCommand]
        private async Task StopTelescope()
        {
            await StopTelescopeMotion();
        }

        private async Task SelectTelescopeMountAsync(TelescopeMount mount)
        {
            var selectionVersion = telescopeSelectionVersion;
            var endpoint = mount.CaptureEndpoint();
            bool IsCurrent() => selectionVersion == telescopeSelectionVersion &&
                ReferenceEquals(mount, SelectedTelescopeMount) && mount.IsCurrentEndpoint(endpoint.Revision);
            mount.OperationError = false;
            telescopeBusySelectionVersion = selectionVersion;
            IsTelescopeBusy = true;
            try
            {
                telescopeControlService.SelectMount(mount);
                var tracking = await telescopeControlService.GetTrackingAsync();
                if (!IsCurrent()) return;
                var parked = await telescopeControlService.GetParkedAsync();
                if (!IsCurrent()) return;

                var optics = await telescopeControlService.GetOpticsAsync();
                if (!IsCurrent()) return;
                if (optics.FocalLengthMm is > 0)
                {
                    SettingsViewModel.TelescopeFocalLengthMm = optics.FocalLengthMm.Value;
                }
                if (optics.ApertureMm is > 0)
                {
                    SettingsViewModel.TelescopeApertureMm = optics.ApertureMm.Value;
                }

                suppressTelescopeStateDispatch = true;
                TelescopeTracking = tracking;
                TelescopeParked = parked;
                suppressTelescopeStateDispatch = false;
            }
            catch (Exception ex)
            {
                if (IsCurrent()) mount.OperationError = true;
                logger.Error(ex, "Failed to select telescope mount");
            }
            finally
            {
                if (IsCurrent() && telescopeBusySelectionVersion == selectionVersion)
                {
                    telescopeBusySelectionVersion = null;
                    IsTelescopeBusy = false;
                }
            }
        }

        private async Task SetTrackingStateAsync(bool enabled)
        {
            var mount = SelectedTelescopeMount;
            await telescopeSettingsGate.WaitAsync();
            try
            {
                await StopTelescopeMotion();
                if (IsTelescopeMoving)
                {
                    suppressTelescopeStateDispatch = true;
                    TelescopeTracking = !enabled;
                    suppressTelescopeStateDispatch = false;
                    return;
                }
                IsTelescopeBusy = true;
                await telescopeControlService.SetTrackingAsync(enabled);

                // Show what the mount really does, as some drivers accept the request but do not apply it or apply it late.
                bool actual = !enabled;
                for (int attempt = 1; attempt <= TelescopeTrackingReadbackAttempts; attempt++)
                {
                    await Task.Delay(TelescopeTrackingReadbackDelay);
                    actual = await telescopeControlService.GetTrackingAsync();
                    logger.Info("Telescope tracking requested {0}, mount reports {1} (read {2}/{3}).", enabled, actual, attempt, TelescopeTrackingReadbackAttempts);
                    if (actual == enabled) break;
                }
                if (ReferenceEquals(mount, SelectedTelescopeMount) && actual != enabled)
                {
                    logger.Warn("Telescope tracking was set to {0} but the mount reports {1}.", enabled, actual);
                    suppressTelescopeStateDispatch = true;
                    TelescopeTracking = actual;
                    suppressTelescopeStateDispatch = false;
                }
            }
            catch (Exception ex)
            {
                logger.Error(ex, "Failed to change telescope tracking state");
                if (ReferenceEquals(mount, SelectedTelescopeMount))
                {
                    suppressTelescopeStateDispatch = true;
                    TelescopeTracking = !enabled;
                    suppressTelescopeStateDispatch = false;
                }
            }
            finally
            {
                IsTelescopeBusy = false;
                telescopeSettingsGate.Release();
            }
        }

        private async Task SetParkedStateAsync(bool parked)
        {
            var mount = SelectedTelescopeMount;
            await telescopeSettingsGate.WaitAsync();
            try
            {
                await StopTelescopeMotion();
                if (IsTelescopeMoving)
                {
                    suppressTelescopeStateDispatch = true;
                    TelescopeParked = !parked;
                    suppressTelescopeStateDispatch = false;
                    return;
                }
                IsTelescopeBusy = true;
                telescopeParkRequestedAt = DateTime.UtcNow;
                if (parked)
                {
                    await telescopeControlService.ParkAsync();
                    IsTelescopeMoving = false;
                }
                else
                {
                    await telescopeControlService.UnparkAsync();
                }
            }
            catch (Exception ex)
            {
                logger.Error(ex, "Failed to change telescope parked state");
                if (ReferenceEquals(mount, SelectedTelescopeMount))
                {
                    suppressTelescopeStateDispatch = true;
                    TelescopeParked = !parked;
                    suppressTelescopeStateDispatch = false;
                }
            }
            finally
            {
                IsTelescopeBusy = false;
                telescopeSettingsGate.Release();
            }
        }

        private async Task RefreshTelescopeMountsAsync(string address, int port)
        {
            try
            {
                var mounts = await Task.Run(() => telescopeControlService.DiscoverMountsAsync(address, port)).WaitAsync(TimeSpan.FromSeconds(10));
                foreach (var mount in mounts)
                {
                    StampServer(mount, address, port);
                }
                ReplaceServerMounts(address, port, mounts);
            }
            catch (TimeoutException ex)
            {
                logger.Warn(ex, $"Telescope mount discovery on Alpaca server {address}:{port} timed out");
                await ReleaseTelescopeServerAsync(address, port);
            }
            catch (Exception ex)
            {
                logger.Error(ex, "Failed to discover telescope mounts");
                await ReleaseTelescopeServerAsync(address, port);
            }
        }

        private void ReplaceServerMounts(string address, int port, IEnumerable<TelescopeMount> mounts)
        {
            foreach (var stale in TelescopeMounts.Where(mount => mount.IsOnServer(address, port)).ToArray())
            {
                if (ReferenceEquals(stale, SelectedTelescopeMount))
                {
                    SelectedTelescopeMount = null;
                }
                TelescopeMounts.Remove(stale);
            }
            foreach (var mount in mounts)
            {
                TelescopeMounts.Add(mount);
            }
        }

        // Drops one server's mounts and session; a selection on another server is left alone.
        private Task ReleaseTelescopeServerAsync(string address, int port) => ReleaseTelescopesCoreAsync(address, port, indi: false);

        private Task ReleaseIndiTelescopeServerAsync(string address, int port) => ReleaseTelescopesCoreAsync(address, port, indi: true);

        private async Task ReleaseTelescopesCoreAsync(string address, int port, bool indi)
        {
            bool OnServer(TelescopeMount mount) => indi ? mount.IsOnIndiServer(address, port) : mount.IsOnServer(address, port);
            try
            {
                await telescopeControlService.ReleaseServerAsync(address, port);
            }
            catch (Exception ex)
            {
                logger.Warn(ex, "Could not release the telescope session of Alpaca server {0}:{1}.", address, port);
                return;
            }
            suppressTelescopeStateDispatch = true;
            try
            {
                if (SelectedTelescopeMount is { } selected && OnServer(selected))
                {
                    SelectedTelescopeMount = null;
                    TelescopeTracking = false;
                    TelescopeParked = false;
                    IsTelescopeMoving = false;
                }
                foreach (var mount in TelescopeMounts.Where(OnServer).ToArray())
                {
                    TelescopeMounts.Remove(mount);
                }
            }
            finally
            {
                suppressTelescopeStateDispatch = false;
            }
        }

        private TelescopeDirection MapDirection(TelescopeDirection requestedDirection)
        {
            var mapped = requestedDirection;

            if (InvertTelescopeUpDown)
            {
                mapped = mapped switch
                {
                    TelescopeDirection.Up => TelescopeDirection.Down,
                    TelescopeDirection.UpLeft => TelescopeDirection.DownLeft,
                    TelescopeDirection.UpRight => TelescopeDirection.DownRight,
                    TelescopeDirection.Down => TelescopeDirection.Up,
                    TelescopeDirection.DownLeft => TelescopeDirection.UpLeft,
                    TelescopeDirection.DownRight => TelescopeDirection.UpRight,
                    _ => mapped
                };
            }

            if (InvertTelescopeLeftRight)
            {
                mapped = mapped switch
                {
                    TelescopeDirection.Left => TelescopeDirection.Right,
                    TelescopeDirection.UpLeft => TelescopeDirection.UpRight,
                    TelescopeDirection.DownLeft => TelescopeDirection.DownRight,
                    TelescopeDirection.Right => TelescopeDirection.Left,
                    TelescopeDirection.UpRight => TelescopeDirection.UpLeft,
                    TelescopeDirection.DownRight => TelescopeDirection.DownLeft,
                    _ => mapped
                };
            }

            return mapped;
        }

        // Raised whenever the video window closes, which happens on every camera stop; server monitoring belongs to the server connection and must keep running.
        public void OnClosed()
        {
        }

        partial void OnSelectedCameraChanged(Camera? oldValue, Camera? newValue)
        {
            if (oldValue is not null)
            {
                oldValue.PropertyChanged -= SelectedDevice_PropertyChanged;
            }
            if (newValue is not null)
            {
                newValue.PropertyChanged += SelectedDevice_PropertyChanged;
                FullAddress = cameraService.DefaultAddress(newValue);
                this.settingsViewModel.LastSelectedCamera = newValue.Name;
                newValue.IsPlaying = IsPlaying;
                logger.Info($"Selected camera changed to '{newValue.Name}'");
            }
            else
            {
                FullAddress = string.Empty;
            }
            OnPropertyChanged(nameof(CanControlCamera));
            BinningIncreaseCommand.NotifyCanExecuteChanged();
            BinningDecreaseCommand.NotifyCanExecuteChanged();
            ResetControlsCommand.NotifyCanExecuteChanged();
        }

        partial void OnFullAddressChanged(string? oldValue, string newValue)
        {
            FullAddress = newValue;
            cameraService.FullAddress = newValue;
        }

        [RelayCommand]
        private void Default()
        {
            SelectedCamera?.SetDefaultControls();
            logger.Info("Default camera controls command ececuted");
        }
    }
}
