using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;

namespace PhoneRemote;

/// <summary>
/// Tracks the connected phones so the server can push state down to them.
///
/// Until now the protocol was strictly phone-to-PC and every connection was
/// independent. Server-push needs the opposite: a way to reach every client at
/// once, from a thread that is not handling any particular request.
/// </summary>
internal sealed class ClientRegistry
{
    private readonly ConcurrentDictionary<Guid, Client> _clients = new();

    /// <summary>A socket plus the lock that keeps its sends from overlapping.</summary>
    private sealed class Client(WebSocket socket)
    {
        public WebSocket Socket { get; } = socket;

        // WebSocket forbids concurrent SendAsync on the same instance. A media
        // event and a periodic resync can land simultaneously, so every send
        // goes through here.
        public SemaphoreSlim SendLock { get; } = new(1, 1);
    }

    /// <summary>Registers a socket; dispose the result to unregister it.</summary>
    public IDisposable Add(WebSocket socket)
    {
        var id = Guid.NewGuid();
        _clients[id] = new Client(socket);
        return new Registration(this, id);
    }

    public int Count => _clients.Count;

    public async Task BroadcastAsync(string payload, CancellationToken cancellationToken = default)
    {
        if (_clients.IsEmpty) return;

        var bytes = Encoding.UTF8.GetBytes(payload);
        foreach (var (id, client) in _clients)
        {
            if (client.Socket.State != WebSocketState.Open) continue;

            await client.SendLock.WaitAsync(cancellationToken);
            try
            {
                await client.Socket.SendAsync(
                    bytes, WebSocketMessageType.Text, endOfMessage: true, cancellationToken);
            }
            catch (Exception)
            {
                // The phone went away mid-send -- drop it and let the pump clean up.
                _clients.TryRemove(id, out _);
            }
            finally
            {
                client.SendLock.Release();
            }
        }
    }

    private sealed class Registration(ClientRegistry registry, Guid id) : IDisposable
    {
        public void Dispose() => registry._clients.TryRemove(id, out _);
    }
}
