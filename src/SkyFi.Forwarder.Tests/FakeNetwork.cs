using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Channels;

namespace SkyFi.Forwarder.Tests;

/// <summary>The network, without one: what clients send, and what comes back to them.</summary>
internal sealed class FakeNetwork : IDatagramSocket
{
    private readonly Channel<Func<Datagram>> _toForwarder = Channel.CreateUnbounded<Func<Datagram>>();
    private readonly Channel<(IPEndPoint To, string Text)> _toClients = Channel.CreateUnbounded<(IPEndPoint, string)>();
    private readonly Lock _gate = new();
    private TaskCompletionSource _allHandled = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Replies to this client fail, as when its network is gone.</summary>
    public IPEndPoint? Unreachable { get; set; }

    public void Send(IPEndPoint from, string text) => Enqueue(() => new Datagram(Encoding.Latin1.GetBytes(text), from));

    public void FailNextReceive() => Enqueue(() => throw new SocketException((int)SocketError.NetworkDown));

    /// <summary>Waits until the forwarder has dealt with everything sent so far and asks for more.</summary>
    public Task AllHandledAsync()
    {
        lock (_gate)
        {
            return _allHandled.Task.WaitAsync(TestContext.Current.CancellationToken);
        }
    }

    /// <summary>The next datagram to any client.</summary>
    public ValueTask<(IPEndPoint To, string Text)> NextReplyAsync() => _toClients.Reader.ReadAsync(TestContext.Current.CancellationToken);

    public bool HasReply => _toClients.Reader.TryPeek(out _);

    async ValueTask<Datagram> IDatagramSocket.ReceiveAsync(CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (!_toForwarder.Reader.TryPeek(out _))
            {
                _allHandled.TrySetResult();
            }
        }

        return (await _toForwarder.Reader.ReadAsync(cancellationToken))();
    }

    ValueTask IDatagramSocket.SendAsync(ReadOnlyMemory<byte> payload, IPEndPoint to, CancellationToken cancellationToken)
    {
        if (to.Equals(Unreachable))
        {
            throw new SocketException((int)SocketError.HostUnreachable);
        }

        _toClients.Writer.TryWrite((to, Encoding.Latin1.GetString(payload.Span)));
        return ValueTask.CompletedTask;
    }

    private void Enqueue(Func<Datagram> datagram)
    {
        lock (_gate)
        {
            if (_allHandled.Task.IsCompleted)
            {
                _allHandled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }

            _toForwarder.Writer.TryWrite(datagram);
        }
    }
}
