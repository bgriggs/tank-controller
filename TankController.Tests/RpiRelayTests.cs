using System.Device.Gpio;

namespace TankController.Tests;

[TestClass]
public sealed class RpiRelayTests
{
    private readonly FakeGpioDriver driver = new();

    private RpiRelay CreateRelay() => new(new GpioController(driver));

    [TestMethod]
    public void InitializePin_OpensPinAsOutput()
    {
        var relay = CreateRelay();

        relay.InitializePin(26);

        Assert.AreEqual(26, relay.GpioPin);
        Assert.AreEqual(PinMode.Output, driver.ModeOf(26));
    }

    [TestMethod]
    public void TurnOn_DrivesPinLow_BecauseRelayIsActiveLow()
    {
        var relay = CreateRelay();
        relay.InitializePin(26);

        relay.TurnOn();

        Assert.AreEqual<PinValue?>(PinValue.Low, driver.ValueOf(26));
        Assert.IsTrue(relay.IsOn);
    }

    [TestMethod]
    public void TurnOff_DrivesPinHigh()
    {
        var relay = CreateRelay();
        relay.InitializePin(26);
        relay.TurnOn();

        relay.TurnOff();

        Assert.AreEqual<PinValue?>(PinValue.High, driver.ValueOf(26));
        Assert.IsFalse(relay.IsOn);
    }

    [TestMethod]
    public void InitializePin_WithNewPin_ReleasesPreviousPin()
    {
        var relay = CreateRelay();
        relay.InitializePin(26);

        relay.InitializePin(5);

        Assert.IsFalse(driver.IsOpen(26));
        Assert.AreEqual(PinMode.Output, driver.ModeOf(5));
        Assert.AreEqual(5, relay.GpioPin);
    }
}
