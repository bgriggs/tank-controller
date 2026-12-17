using Microsoft.Extensions.Time.Testing;

namespace TankController.Tests;

[TestClass]
public sealed class StatusLedTests
{
    private readonly FakeLed led = new();
    private readonly FakeTimeProvider time = new();

    [TestMethod]
    public void Flash_TogglesTheLedEachHalfPeriod()
    {
        using var statusLed = new StatusLed(led, time);

        statusLed.Flash();

        Assert.IsTrue(statusLed.IsFlashing);
        Assert.IsTrue(led.IsOn);
        time.Advance(StatusLed.FlashHalfPeriod);
        Assert.IsFalse(led.IsOn);
        time.Advance(StatusLed.FlashHalfPeriod);
        Assert.IsTrue(led.IsOn);
    }

    [TestMethod]
    public void Flash_WhileFlashing_KeepsTheRhythm()
    {
        using var statusLed = new StatusLed(led, time);
        statusLed.Flash();
        time.Advance(StatusLed.FlashHalfPeriod);

        statusLed.Flash();

        Assert.IsFalse(led.IsOn);
        time.Advance(StatusLed.FlashHalfPeriod);
        Assert.IsTrue(led.IsOn);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void SteadyState_StopsFlashing_AndHoldsTheLed(bool on)
    {
        using var statusLed = new StatusLed(led, time);
        statusLed.Flash();
        time.Advance(StatusLed.FlashHalfPeriod);

        if (on)
            statusLed.TurnOn();
        else
            statusLed.TurnOff();

        Assert.IsFalse(statusLed.IsFlashing);
        Assert.AreEqual(on, led.IsOn);
        time.Advance(StatusLed.FlashHalfPeriod * 5);
        Assert.AreEqual(on, led.IsOn);
    }

    [TestMethod]
    public void FailedToggle_DoesNotEscapeTheTimer()
    {
        using var statusLed = new StatusLed(led, time);
        statusLed.Flash();
        time.Advance(StatusLed.FlashHalfPeriod);
        led.FailTurnOn = true;

        time.Advance(StatusLed.FlashHalfPeriod);

        Assert.IsFalse(led.IsOn);
        led.FailTurnOn = false;
        time.Advance(StatusLed.FlashHalfPeriod);
        Assert.IsTrue(led.IsOn);
    }
}
