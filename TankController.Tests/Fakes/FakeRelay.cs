namespace TankController.Tests;

internal sealed class FakeRelay : IRelayControl
{
    public int GpioPin { get; private set; }
    public bool IsOn { get; private set; }
    public List<int> InitializedPins { get; } = [];
    public int TurnOnCount { get; private set; }
    public int TurnOffCount { get; private set; }

    /// <summary>Makes TurnOn fail as a GPIO write can, leaving the relay as it was.</summary>
    public bool FailTurnOn { get; set; }

    /// <summary>Makes TurnOff fail as a GPIO write can, leaving the relay as it was.</summary>
    public bool FailTurnOff { get; set; }

    public void InitializePin(int gpioPin)
    {
        GpioPin = gpioPin;
        InitializedPins.Add(gpioPin);
    }

    public void TurnOn()
    {
        if (FailTurnOn)
            throw new IOException("GPIO write failed");
        IsOn = true;
        TurnOnCount++;
    }

    public void TurnOff()
    {
        if (FailTurnOff)
            throw new IOException("GPIO write failed");
        IsOn = false;
        TurnOffCount++;
    }
}
