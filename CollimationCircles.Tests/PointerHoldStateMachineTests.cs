using CollimationCircles.Controls;

namespace CollimationCircles.Tests;

public class PointerHoldStateMachineTests
{
    [Fact]
    public void QuickPressAndRelease_BeginsAndEndsHoldOnce()
    {
        var state = new PointerHoldStateMachine();

        var begin = state.TryBeginHold();
        var end = state.TryEndHold();
        var duplicateEnd = state.TryEndHold();

        Assert.True(begin);
        Assert.True(end);
        Assert.False(duplicateEnd);
        Assert.False(state.IsHolding);
    }

    [Fact]
    public void CaptureOrFocusLoss_EndsHoldAndPreventsSecondRelease()
    {
        var state = new PointerHoldStateMachine();
        Assert.True(state.TryBeginHold());

        var lossEnd = state.TryEndHold();
        var laterPointerReleaseEnd = state.TryEndHold();

        Assert.True(lossEnd);
        Assert.False(laterPointerReleaseEnd);
        Assert.False(state.IsHolding);
    }

    [Fact]
    public void DuplicatePressWhileHolding_IsIgnored()
    {
        var state = new PointerHoldStateMachine();

        Assert.True(state.TryBeginHold());
        Assert.False(state.TryBeginHold());
        Assert.True(state.IsHolding);
    }
}
