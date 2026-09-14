namespace TankController.Tests;

internal sealed class FakeLed : ILedControl
{
    public int GpioPin { get; private set; }
    public bool IsOn { get; private set; }
    public int TurnOffCount { get; private set; }

    public void InitializePin(int gpioPin) => GpioPin = gpioPin;

    public void TurnOn() => IsOn = true;

    public void TurnOff()
    {
        IsOn = false;
        TurnOffCount++;
    }
}
