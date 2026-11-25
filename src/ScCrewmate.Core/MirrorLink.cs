using System.Net;
using System.Net.Sockets;

namespace ScCrewmate.Core;

/// <summary>Sends mirror actions from the main PC to the agent as UDP datagrams.</summary>
public sealed class MirrorSender : IDisposable
{
    private readonly UdpClient _client;

    /// <param name="agent">The alt PC's name or address, optionally followed by <c>:port</c>.</param>
    public MirrorSender(string agent)
    {
        var (host, port) = ParseAddress(agent);
        _client = new UdpClient(host, port);
    }

    public void Send(RemoteCommand action) => _client.Send(MirrorProtocol.Encode(action));

    public void Dispose() => _client.Dispose();

    public static (string Host, int Port) ParseAddress(string agent)
    {
        var separator = agent.LastIndexOf(':');
        if (separator > 0 && int.TryParse(agent[(separator + 1)..], out var port))
        {
            return (agent[..separator], port);
        }

        return (agent, MirrorProtocol.DefaultPort);
    }
}

/// <summary>Receives mirror actions on the alt PC.</summary>
public sealed class MirrorListener : IDisposable
{
    private readonly UdpClient _client;
    private readonly CancellationTokenSource _stop = new();

    /// <param name="port">UDP port to listen on. Zero picks a free port.</param>
    public MirrorListener(int port = MirrorProtocol.DefaultPort)
    {
        _client = new UdpClient(new IPEndPoint(IPAddress.Any, port));
        Port = ((IPEndPoint)_client.Client.LocalEndPoint!).Port;
    }

    public int Port { get; }

    /// <summary>Raised on a background thread for each valid datagram.</summary>
    public event Action<RemoteCommand>? Received;

    public void Start() => _ = Task.Run(ReceiveLoopAsync);

    private async Task ReceiveLoopAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                var result = await _client.ReceiveAsync(_stop.Token).ConfigureAwait(false);
                if (MirrorProtocol.Decode(result.Buffer) is { } action)
                {
                    Received?.Invoke(action);
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (ObjectDisposedException)
            {
                return;
            }
            catch (SocketException)
            {
                // Windows reports an unreachable peer on the next receive. Keep listening.
            }
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        _client.Dispose();
        _stop.Dispose();
    }
}
