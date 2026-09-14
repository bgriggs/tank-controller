using System.Device.Gpio;

namespace TankController.Tests;

[TestClass]
public sealed class RpiLedTests
{
    private readonly FakeGpioDriver driver = new();

    private RpiLed CreateLed() => new(new GpioController(driver));

    [TestMethod]
    public void InitializePin_OpensPinAsOutput_WithLedOff()
    {
        var led = CreateLed();

        led.InitializePin(24);

        Assert.AreEqual(24, led.GpioPin);
        Assert.AreEqual(PinMode.Output, driver.ModeOf(24));
        Assert.AreEqual<PinValue?>(PinValue.Low, driver.ValueOf(24));
    }

    [TestMethod]
    public void TurnOn_DrivesPinHigh()
    {
        var led = CreateLed();
        led.InitializePin(24);

        led.TurnOn();

        Assert.AreEqual<PinValue?>(PinValue.High, driver.ValueOf(24));
    }

    [TestMethod]
    public void TurnOff_DrivesPinLow()
    {
        var led = CreateLed();
        led.InitializePin(24);
        led.TurnOn();

        led.TurnOff();

        Assert.AreEqual<PinValue?>(PinValue.Low, driver.ValueOf(24));
    }

    [TestMethod]
    public void InitializePin_WithNewPin_ReleasesPreviousPin()
    {
        var led = CreateLed();
        led.InitializePin(24);

        led.InitializePin(16);

        Assert.IsFalse(driver.IsOpen(24));
        Assert.AreEqual(PinMode.Output, driver.ModeOf(16));
        Assert.AreEqual(16, led.GpioPin);
    }
}
