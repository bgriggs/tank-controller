using System.Device.Gpio;

namespace TankController.Tests;

/// <summary>In-memory GPIO driver so the Raspberry Pi wrappers can run without hardware.</summary>
internal sealed class FakeGpioDriver : GpioDriver
{
    private readonly Dictionary<int, PinMode> modes = [];
    private readonly Dictionary<int, PinValue> values = [];

    public bool IsOpen(int pinNumber) => modes.ContainsKey(pinNumber);

    public PinMode ModeOf(int pinNumber) => modes[pinNumber];

    /// <summary>Last value written to the pin, or <c>null</c> if nothing has been written since it was opened.</summary>
    public PinValue? ValueOf(int pinNumber) => values.TryGetValue(pinNumber, out var value) ? value : null;

    protected override int PinCount => 28;

    protected override void OpenPin(int pinNumber) => modes[pinNumber] = PinMode.Input;

    protected override void ClosePin(int pinNumber)
    {
        modes.Remove(pinNumber);
        values.Remove(pinNumber);
    }

    protected override void SetPinMode(int pinNumber, PinMode mode) => modes[pinNumber] = mode;

    protected override PinMode GetPinMode(int pinNumber) => modes[pinNumber];

    protected override bool IsPinModeSupported(int pinNumber, PinMode mode) => true;

    protected override PinValue Read(int pinNumber) => values.GetValueOrDefault(pinNumber, PinValue.Low);

    protected override void Write(int pinNumber, PinValue value) => values[pinNumber] = value;

    protected override WaitForEventResult WaitForEvent(int pinNumber, PinEventTypes eventTypes, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    protected override void AddCallbackForPinValueChangedEvent(int pinNumber, PinEventTypes eventTypes, PinChangeEventHandler callback) =>
        throw new NotSupportedException();

    protected override void RemoveCallbackForPinValueChangedEvent(int pinNumber, PinChangeEventHandler callback) =>
        throw new NotSupportedException();
}
