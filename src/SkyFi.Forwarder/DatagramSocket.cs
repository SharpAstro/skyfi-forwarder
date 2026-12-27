using System.Net;
using System.Net.Sockets;

namespace SkyFi.Forwarder;

internal readonly record struct Datagram(ReadOnlyMemory<byte> Payload, IPEndPoint From);

/// <summary>The network side, as the forwarder sees it. A seam: a unit test has no network.</summary>
internal interface IDatagramSocket
{
    ValueTask<Datagram> ReceiveAsync(CancellationToken cancellationToken);

    ValueTask SendAsync(ReadOnlyMemory<byte> payload, IPEndPoint to, CancellationToken cancellationToken);
}

/// <summary>The UDP port the clients send to.</summary>
internal sealed class UdpDatagramSocket : IDatagramSocket, IDisposable
{
    private readonly UdpClient _client;

    /// <exception cref="SocketException">The address cannot be listened on, most likely because another program does.</exception>
    public UdpDatagramSocket(IPEndPoint listen)
    {
        _client = new UdpClient(listen.AddressFamily);
        try
        {
            if (OperatingSystem.IsWindows())
            {
                // Windows reports a reply that reached a closed port (the client has quit) as an error of the NEXT receive,
                // WSAECONNRESET, although this socket is fine. SIO_UDP_CONNRESET turns that off.
                const int SioUdpConnReset = unchecked((int)0x9800000C);
                _client.Client.IOControl(SioUdpConnReset, [0, 0, 0, 0], null);
                // Nor may another program bind the same port and take the commands.
                _client.ExclusiveAddressUse = true;
            }

            _client.Client.Bind(listen);
        }
        catch
        {
            _client.Dispose();
            throw;
        }
    }

    public async ValueTask<Datagram> ReceiveAsync(CancellationToken cancellationToken)
    {
        var received = await _client.ReceiveAsync(cancellationToken);
        return new Datagram(received.Buffer, received.RemoteEndPoint);
    }

    public async ValueTask SendAsync(ReadOnlyMemory<byte> payload, IPEndPoint to, CancellationToken cancellationToken)
        => await _client.SendAsync(payload, to, cancellationToken);

    public void Dispose() => _client.Dispose();
}
