namespace TankController.Tests;

internal sealed class FakeLed : ILedControl
{
    public int GpioPin { get; private set; }
    public bool IsOn { get; private set; }
    public int TurnOffCount { get; private set; }

    /// <summary>Makes TurnOn fail as a GPIO write can, leaving the LED as it was.</summary>
    public bool FailTurnOn { get; set; }

    public void InitializePin(int gpioPin) => GpioPin = gpioPin;

    public void TurnOn()
    {
        if (FailTurnOn)
            throw new IOException("GPIO write failed");
        IsOn = true;
    }

    public void TurnOff()
    {
        IsOn = false;
        TurnOffCount++;
    }
}
