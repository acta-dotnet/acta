using System.Net;
using System.Net.Sockets;

namespace Acta.Tests.AspNetCore;

/// <summary>
/// A loopback port that accepts each connection and closes it at once: the URL of a ledger that never answers. A port
/// nothing listens on fails the same way, but only after the two seconds Windows spends retrying a refused connection.
/// </summary>
internal sealed class DroppingListener : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);

    public DroppingListener()
    {
        _listener.Start();
        _ = AcceptAsync();
    }

    public string Url => $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/acta/api";

    private async Task AcceptAsync()
    {
        try
        {
            while (true)
            {
                (await _listener.AcceptTcpClientAsync()).Dispose();
            }
        }
        catch (Exception stopped) when (stopped is SocketException or ObjectDisposedException)
        {
            // Stopped.
        }
    }

    public void Dispose() => _listener.Stop();
}
