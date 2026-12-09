using CollimationCircles.Models;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace CollimationCircles.Services;

// Transitional interface for the existing single-server selection and movement workflow.
internal interface IFocuserControlService
{
    Task<List<Focuser>> DiscoverFocusersAsync(string address, int port);
    Task<int?> SelectFocuserAsync(Focuser focuser);
    void ClearSelectedFocuser();
    Task<int?> MoveByAsync(int steps);
    // Completes only after the device reports that motion has stopped.
    Task HaltAsync();
}

internal sealed class FocuserMotionUnconfirmedException : Exception
{
    public FocuserMotionUnconfirmedException(string message) : base(message) { }
    public FocuserMotionUnconfirmedException(string message, Exception innerException) : base(message, innerException) { }
}
