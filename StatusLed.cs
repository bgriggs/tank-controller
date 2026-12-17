namespace TankController;

/// <summary>
/// The system running LED: off, steadily on, or flashing. A timer toggles it while it flashes; any other state stops the
/// timer first, so the LED is left where it was asked to be.
/// </summary>
internal sealed class StatusLed : IDisposable
{
    public static readonly TimeSpan FlashHalfPeriod = TimeSpan.FromMilliseconds(500);

    private readonly ILedControl led;
    private readonly ITimer flashTimer;
    private readonly object sync = new();
    private bool flashing;
    private bool lit;

    public StatusLed(ILedControl led, TimeProvider time)
    {
        this.led = led;
        // Created disarmed, and armed only while flashing
        flashTimer = time.CreateTimer(_ => Toggle(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    public bool IsFlashing
    {
        get
        {
            lock (sync)
                return flashing;
        }
    }

    public void TurnOn() => SetSteady(true);

    public void TurnOff() => SetSteady(false);

    /// <summary>Starts flashing, from on. Flashing already, it carries on without a break in the rhythm.</summary>
    public void Flash()
    {
        lock (sync)
        {
            if (flashing)
                return;
            led.TurnOn();
            lit = true;
            flashing = true;
            flashTimer.Change(FlashHalfPeriod, FlashHalfPeriod);
        }
    }

    public void Dispose() => flashTimer.Dispose();

    private void SetSteady(bool on)
    {
        lock (sync)
        {
            if (flashing)
            {
                flashing = false;
                flashTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            }
            if (on)
                led.TurnOn();
            else
                led.TurnOff();
            lit = on;
        }
    }

    private void Toggle()
    {
        try
        {
            lock (sync)
            {
                // A tick already queued when flashing stopped
                if (!flashing)
                    return;
                if (lit)
                    led.TurnOff();
                else
                    led.TurnOn();
                lit = !lit;
            }
        }
        catch
        {
            // An exception escaping a timer callback would stop the service; a missed toggle just shows on the next one
        }
    }
}
