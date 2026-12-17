using NModbus;

namespace TankController;

public interface IDcSystem
{
    /// <summary>The longest a reading can take before it gives up.</summary>
    TimeSpan ReadTimeout { get; }

    /// <summary>
    /// The current drawn by the DC system, the "DC system" on the Cerbo's overview, in amps: its power over the battery
    /// voltage. Null when the Cerbo reports no battery voltage to work it out from.
    /// </summary>
    Task<double?> GetDcSystemAmps(string ip, int port, CancellationToken cancellationToken);
}

/// <summary>Reads the DC system from the Cerbo's system service over Modbus TCP.</summary>
internal class VictronDcSystem : IDcSystem
{
    // com.victronenergy.system on the Cerbo's Modbus TCP register list
    public const byte SystemUnitId = 100;
    private const ushort BatteryVoltageRegister = 840; // uint16, V x 10
    private const ushort DcSystemPowerRegister = 860;  // int16, W

    public TimeSpan ReadTimeout { get; }

    public VictronDcSystem() : this(TimeSpan.FromSeconds(10)) { }

    internal VictronDcSystem(TimeSpan readTimeout)
    {
        ReadTimeout = readTimeout;
    }

    public Task<double?> GetDcSystemAmps(string ip, int port, CancellationToken cancellationToken) =>
        CerboModbus.ReadAsync(ip, port, ReadTimeout, async client =>
        {
            var master = new ModbusFactory().CreateMaster(client);
            // Read separately: the registers between them aren't all mapped, and an unmapped one fails the whole read
            var voltage = (await master.ReadInputRegistersAsync(SystemUnitId, BatteryVoltageRegister, 1))[0] / 10.0;
            var powerW = (short)(await master.ReadInputRegistersAsync(SystemUnitId, DcSystemPowerRegister, 1))[0];
            return ToAmps(powerW, voltage);
        }, cancellationToken);

    internal static double? ToAmps(double powerW, double voltage) => voltage > 0 ? powerW / voltage : null;
}
