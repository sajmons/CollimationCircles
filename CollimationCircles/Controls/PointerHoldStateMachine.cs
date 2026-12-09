namespace CollimationCircles.Controls
{
    internal sealed class PointerHoldStateMachine
    {
        public bool IsHolding { get; private set; }

        public bool TryBeginHold()
        {
            if (IsHolding)
            {
                return false;
            }

            IsHolding = true;
            return true;
        }

        public bool TryEndHold()
        {
            if (!IsHolding)
            {
                return false;
            }

            IsHolding = false;
            return true;
        }
    }
}
