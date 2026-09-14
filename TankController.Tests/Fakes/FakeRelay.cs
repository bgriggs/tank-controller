namespace TankController.Tests;

internal sealed class FakeRelay : IRelayControl
{
    public int GpioPin { get; private set; }
    public bool IsOn { get; private set; }
    public List<int> InitializedPins { get; } = [];
    public int TurnOnCount { get; private set; }
    public int TurnOffCount { get; private set; }

    public void InitializePin(int gpioPin)
    {
        GpioPin = gpioPin;
        InitializedPins.Add(gpioPin);
    }

    public void TurnOn()
    {
        IsOn = true;
        TurnOnCount++;
    }

    public void TurnOff()
    {
        IsOn = false;
        TurnOffCount++;
    }
}
