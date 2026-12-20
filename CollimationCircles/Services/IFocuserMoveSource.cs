using CollimationCircles.Devices;
using System;

namespace CollimationCircles.Services;

// Physical direction of focuser moves started by the user; both events are raised on the UI thread.
internal interface IFocuserMoveSource
{
    event Action<FocuserDirection>? MoveStarting;
    // Raised once per move; completed is false when the move failed, was halted or was not confirmed stopped.
    event Action<FocuserDirection, bool>? MoveFinished;
}
