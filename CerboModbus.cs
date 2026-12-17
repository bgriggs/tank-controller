using System.Net.Sockets;

namespace TankController;

/// <summary>Opens a Modbus TCP connection to the Cerbo for one read, giving up when it takes too long.</summary>
internal static class CerboModbus
{
    /// <summary>
    /// Connects to <paramref name="ip"/>:<paramref name="port"/> and runs <paramref name="read"/> on the connection. The
    /// Modbus client can't be canceled, so the connection is disposed to abort a connect or read that hangs, which then
    /// throws <see cref="TimeoutException"/> after <paramref name="timeout"/>, or the cancellation if that came first.
    /// </summary>
    public static async Task<T> ReadAsync<T>(string ip, int port, TimeSpan timeout, Func<TcpClient, Task<T>> read,
        CancellationToken cancellationToken)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);

        using var client = new TcpClient();
        using var abort = timeoutCts.Token.Register(client.Dispose);
        try
        {
            await client.ConnectAsync(ip, port, timeoutCts.Token);
            return await read(client);
        }
        catch (Exception ex) when (timeoutCts.IsCancellationRequested)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new TimeoutException($"No reading from {ip}:{port} within {timeout.TotalSeconds}s", ex);
        }
    }
}
