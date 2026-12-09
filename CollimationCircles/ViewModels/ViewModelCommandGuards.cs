using CollimationCircles.Models;

namespace CollimationCircles.ViewModels
{
    internal static class ViewModelCommandGuards
    {
        public static bool CanToggleServer(bool isServerBusy, bool isPlaying, Camera? selectedCamera) =>
            !isServerBusy && (!isPlaying || selectedCamera?.APIType is APIType.ScreenCapture);

        public static bool CanStartTelescopeMotion(bool canControlTelescope, bool isTelescopeBusy, bool isTelescopeMoving, bool telescopeParked) =>
            canControlTelescope && !isTelescopeBusy && !isTelescopeMoving && !telescopeParked;

        public static bool CanStopTelescopeMotion(bool isMotionStartInProgress, bool isTelescopeMoving) =>
            isMotionStartInProgress || isTelescopeMoving;

        public static bool CanControlFocuser(bool isServerConnected, bool isServerBusy, bool isFocuserBusy, Focuser? selectedFocuser, bool hasFocusers) =>
            isServerConnected
            && !isServerBusy
            && !isFocuserBusy
            && selectedFocuser?.CanOperate is true
            && hasFocusers;

        public static bool CanMoveFocuser(bool canControlFocuser, bool isFocuserMoving) =>
            canControlFocuser && !isFocuserMoving;

        public static bool CanHaltFocuser(bool isServerConnected, Focuser? selectedFocuser, bool isFocuserMoving) =>
            isServerConnected && selectedFocuser is not null && isFocuserMoving;
    }
}
