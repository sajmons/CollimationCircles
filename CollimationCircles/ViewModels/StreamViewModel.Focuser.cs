using CollimationCircles.Devices;
using CollimationCircles.Models;
using CollimationCircles.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Linq;
using System.Threading.Tasks;

namespace CollimationCircles.ViewModels
{
    public partial class StreamViewModel
    {
        private readonly IFocuserControlService focuserControlService;
        private long focuserSelectionVersion;
        private long focuserMotionVersion;
        private int pendingFocuserHalts;
        private bool focuserMoveCallInProgress;
        private bool focuserHaltConfirmedWhileMoveInFlight;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(CanControlFocuser))]
        [NotifyPropertyChangedFor(nameof(CanMoveFocuser))]
        private ObservableCollection<Focuser> focusers = [];

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(CanControlFocuser))]
        [NotifyPropertyChangedFor(nameof(CanMoveFocuser))]
        private Focuser? selectedFocuser;

        [ObservableProperty]
        private ObservableCollection<int> focuserSteps = [1, 10, 100, 1000];

        [ObservableProperty]
        private int selectedFocuserStep = 10;

        [ObservableProperty]
        private bool invertFocuserDirection;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(FocuserPositionText))]
        private int? focuserPosition;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(CanControlFocuser))]
        [NotifyPropertyChangedFor(nameof(CanMoveFocuser))]
        private bool isFocuserBusy;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(CanMoveFocuser))]
        [NotifyPropertyChangedFor(nameof(CanHaltFocuser))]
        private bool isFocuserMoving;

        private event Action<FocuserDirection>? focuserMoveStarting;
        private event Action<FocuserDirection, bool>? focuserMoveFinished;

        event Action<FocuserDirection>? IFocuserMoveSource.MoveStarting
        {
            add => focuserMoveStarting += value;
            remove => focuserMoveStarting -= value;
        }

        event Action<FocuserDirection, bool>? IFocuserMoveSource.MoveFinished
        {
            add => focuserMoveFinished += value;
            remove => focuserMoveFinished -= value;
        }

        public string FocuserPositionText => FocuserPosition?.ToString() ?? "-";

        public bool HasFocusers => Focusers.Count > 0;

        public bool CanControlFocuser =>
            ViewModelCommandGuards.CanControlFocuser(ServerOf(SelectedFocuser)?.IsConnected is true, ServerOf(SelectedFocuser)?.IsBusy is true, IsFocuserBusy, SelectedFocuser, HasFocusers);

        public bool CanMoveFocuser => ViewModelCommandGuards.CanMoveFocuser(CanControlFocuser, IsFocuserMoving);
        public bool CanHaltFocuser => ViewModelCommandGuards.CanHaltFocuser(ServerOf(SelectedFocuser)?.IsConnected is true, SelectedFocuser, IsFocuserMoving);

        partial void OnFocusersChanged(ObservableCollection<Focuser>? oldValue, ObservableCollection<Focuser> newValue)
        {
            if (oldValue is not null)
            {
                oldValue.CollectionChanged -= Focusers_CollectionChanged;
            }

            newValue.CollectionChanged += Focusers_CollectionChanged;
            OnPropertyChanged(nameof(HasFocusers));
        }

        private void Focusers_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
        {
            OnPropertyChanged(nameof(HasFocusers));
            OnPropertyChanged(nameof(CanControlFocuser));
            OnPropertyChanged(nameof(CanMoveFocuser));
        }

        partial void OnSelectedFocuserChanged(Focuser? oldValue, Focuser? newValue)
        {
            focuserSelectionVersion++;
            if (oldValue is not null)
            {
                oldValue.PropertyChanged -= SelectedDevice_PropertyChanged;
                if (!IsFocuserMoving && !IsFocuserBusy)
                    oldValue.LocalOperationInProgress = false;
            }
            if (newValue is not null)
            {
                newValue.PropertyChanged += SelectedDevice_PropertyChanged;
                UpdateFocuserOperationStatus();
            }
            OnPropertyChanged(nameof(CanHaltFocuser));
            FocuserPosition = null;

            if (newValue is null)
            {
                IsFocuserBusy = false;
                return;
            }

            _ = SelectFocuserAsync(newValue);
        }

        partial void OnIsFocuserBusyChanged(bool value) => UpdateFocuserOperationStatus();

        partial void OnIsFocuserMovingChanged(bool value) => UpdateFocuserOperationStatus();

        private void UpdateFocuserOperationStatus()
        {
            if (SelectedFocuser is not null)
            {
                SelectedFocuser.LocalOperationInProgress = IsFocuserBusy || IsFocuserMoving;
            }
        }

        private async Task SelectFocuserAsync(Focuser focuser)
        {
            var selectionVersion = focuserSelectionVersion;
            var endpoint = focuser.CaptureEndpoint();
            focuser.OperationError = false;
            IsFocuserBusy = true;
            try
            {
                var position = await focuserControlService.SelectFocuserAsync(focuser);
                if (selectionVersion == focuserSelectionVersion && focuser.IsCurrentEndpoint(endpoint.Revision))
                    FocuserPosition = position;
            }
            catch (Exception ex)
            {
                focuser.OperationError = true;
                logger.Error(ex, "Failed to select focuser");
            }
            finally
            {
                if (selectionVersion == focuserSelectionVersion)
                    IsFocuserBusy = false;
                else if (!ReferenceEquals(focuser, SelectedFocuser) && !IsFocuserMoving)
                    focuser.LocalOperationInProgress = false;
            }
        }

        [RelayCommand]
        private Task MoveFocuserIn() => MoveFocuserAsync(-1);

        [RelayCommand]
        private Task MoveFocuserOut() => MoveFocuserAsync(1);

        private async Task MoveFocuserAsync(int direction)
        {
            if (!CanMoveFocuser)
            {
                return;
            }

            var focuser = SelectedFocuser;
            if (focuser is null)
                return;
            var steps = direction * SelectedFocuserStep * (InvertFocuserDirection ? -1 : 1);
            focuser.OperationError = false;
            var motionVersion = ++focuserMotionVersion;
            var endpoint = focuser.CaptureEndpoint();
            bool unconfirmed = false;
            focuserMoveCallInProgress = true;
            focuserHaltConfirmedWhileMoveInFlight = false;
            IsFocuserMoving = true;
            // The button decides the physical direction; the invert option only corrects the sign the device expects.
            var physicalDirection = direction < 0 ? FocuserDirection.Inward : FocuserDirection.Outward;
            focuserMoveStarting?.Invoke(physicalDirection);
            bool moveCompleted = false;
            try
            {
                var position = await focuserControlService.MoveByAsync(steps);
                if (motionVersion == focuserMotionVersion && ReferenceEquals(focuser, SelectedFocuser) && focuser.IsCurrentEndpoint(endpoint.Revision))
                    FocuserPosition = position;
                moveCompleted = motionVersion == focuserMotionVersion;
            }
            catch (FocuserMotionUnconfirmedException ex)
            {
                if (motionVersion == focuserMotionVersion)
                {
                    unconfirmed = true;
                    if (pendingFocuserHalts == 0)
                    {
                        focuser.OperationError = true;
                        logger.Error(ex, "Focuser movement could not be confirmed stopped.");
                        notificationService.ShowError(ResSvc.TryGetString("AlpacaServerNotificationTitle"), ResSvc.TryGetString("DeviceGroupConflict"));
                    }
                }
            }
            catch (FocuserMoveRefusedException ex)
            {
                if (motionVersion == focuserMotionVersion && pendingFocuserHalts == 0)
                {
                    logger.Warn(ex, $"Focuser move by {steps} steps was refused.");
                    notificationService.ShowError(ResSvc.TryGetString("AlpacaServerNotificationTitle"), ResSvc.TryGetString("FocuserMoveOutOfRange"));
                }
            }
            catch (Exception ex)
            {
                if (motionVersion == focuserMotionVersion && pendingFocuserHalts == 0)
                {
                    focuser.OperationError = true;
                    logger.Error(ex, $"Failed to move focuser by {steps} steps.");
                }
            }
            finally
            {
                focuserMoveCallInProgress = false;
                if (focuserHaltConfirmedWhileMoveInFlight || (motionVersion == focuserMotionVersion && !unconfirmed))
                {
                    focuserHaltConfirmedWhileMoveInFlight = false;
                    IsFocuserMoving = false;
                }
                focuserMoveFinished?.Invoke(physicalDirection, moveCompleted && !unconfirmed);
            }
        }

        [RelayCommand]
        private async Task HaltFocuser()
        {
            await TryHaltFocuserAsync();
        }

        private async Task<bool> TryHaltFocuserAsync()
        {
            pendingFocuserHalts++;
            try
            {
                await focuserControlService.HaltAsync();
                focuserMotionVersion++;
                if (focuserMoveCallInProgress)
                {
                    focuserHaltConfirmedWhileMoveInFlight = true;
                    logger.Info("Focuser stop confirmed; waiting for the outstanding move operation to finish.");
                    return false;
                }
                IsFocuserMoving = false;
                return true;
            }
            catch (Exception ex)
            {
                focuserHaltConfirmedWhileMoveInFlight = false;
                if (SelectedFocuser is not null)
                    SelectedFocuser.OperationError = true;
                logger.Error(ex, "Failed to halt focuser.");
                notificationService.ShowError(ResSvc.TryGetString("AlpacaServerNotificationTitle"), ResSvc.TryGetString("DeviceGroupConflict"));
                return false;
            }
            finally
            {
                pendingFocuserHalts--;
            }
        }

        private async Task RefreshFocusersAsync(string address, int port)
        {
            try
            {
                var found = await Task.Run(() => focuserControlService.DiscoverFocusersAsync(address, port)).WaitAsync(TimeSpan.FromSeconds(10));
                foreach (var focuser in found)
                {
                    StampServer(focuser, address, port);
                }
                foreach (var stale in Focusers.Where(focuser => focuser.IsOnServer(address, port)).ToArray())
                {
                    if (ReferenceEquals(stale, SelectedFocuser))
                    {
                        SelectedFocuser = null;
                    }
                    Focusers.Remove(stale);
                }
                foreach (var focuser in found)
                {
                    Focusers.Add(focuser);
                }
            }
            catch (TimeoutException ex)
            {
                logger.Warn(ex, $"Focuser discovery on Alpaca server {address}:{port} timed out");
                await ReleaseFocuserServerAsync(address, port);
            }
            catch (Exception ex)
            {
                logger.Error(ex, "Failed to discover focusers");
                await ReleaseFocuserServerAsync(address, port);
            }
        }

        // Drops one server's focusers and session; a selection on another server is left alone.
        // The view state is kept when the service refuses to release (for example an unconfirmed stop).
        private Task<bool> ReleaseFocuserServerAsync(string address, int port) => ReleaseFocusersCoreAsync(address, port, indi: false);

        private Task<bool> ReleaseIndiFocuserServerAsync(string address, int port) => ReleaseFocusersCoreAsync(address, port, indi: true);

        private async Task<bool> ReleaseFocusersCoreAsync(string address, int port, bool indi)
        {
            try
            {
                await focuserControlService.ReleaseServerAsync(address, port);
            }
            catch (Exception ex)
            {
                logger.Warn(ex, "Could not release the focuser session of server {0}:{1}.", address, port);
                return false;
            }
            bool OnServer(Focuser focuser) => indi ? focuser.IsOnIndiServer(address, port) : focuser.IsOnServer(address, port);
            if (SelectedFocuser is { } selected && OnServer(selected))
            {
                IsFocuserMoving = false;
                SelectedFocuser = null;
                FocuserPosition = null;
            }
            foreach (var focuser in Focusers.Where(OnServer).ToArray())
            {
                Focusers.Remove(focuser);
            }
            return true;
        }
    }
}
