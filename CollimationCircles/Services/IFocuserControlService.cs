using CollimationCircles.Models;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace CollimationCircles.Services;

// Selection and movement workflow over any number of Alpaca servers; only one focuser is selected at a time.
internal interface IFocuserControlService
{
    // Keeps one discovery session per server; discovering a server replaces only that server's session.
    Task<List<Focuser>> DiscoverFocusersAsync(string address, int port);
    Task<int?> SelectFocuserAsync(Focuser focuser);
    // Clears the selection and releases the sessions of every server.
    void ClearSelectedFocuser();
    // Releases one server's session and clears the selection when it belongs to that server.
    Task ReleaseServerAsync(string address, int port);
    Task<int?> MoveByAsync(int steps);
    // Completes only after the device reports that motion has stopped.
    Task HaltAsync();
}

// The request was refused before anything was sent to the focuser, for example because it exceeds the focuser limits.
internal sealed class FocuserMoveRefusedException : Exception
{
    public FocuserMoveRefusedException(string message) : base(message) { }
}

internal sealed class FocuserMotionUnconfirmedException : Exception
{
    public FocuserMotionUnconfirmedException(string message) : base(message) { }
    public FocuserMotionUnconfirmedException(string message, Exception innerException) : base(message, innerException) { }
}
