namespace TankController.Tests;

/// <summary>DC system driven by the test: answers at once with <see cref="Amps"/>, or fails when told to.</summary>
internal sealed class FakeDcSystem : IDcSystem
{
    private int requests;

    public TimeSpan ReadTimeout { get; } = TimeSpan.FromSeconds(10);

    /// <summary>What the DC system draws, or null for no reading.</summary>
    public double? Amps { get; set; }

    /// <summary>Makes a read fail, as a timed-out one does.</summary>
    public bool Fail { get; set; }

    /// <summary>How many times the service has read it.</summary>
    public int Requests => Volatile.Read(ref requests);

    public Task<double?> GetDcSystemAmps(string ip, int port, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref requests);
        if (Fail)
            throw new TimeoutException("No DC system reading");
        return Task.FromResult(Amps);
    }
}
