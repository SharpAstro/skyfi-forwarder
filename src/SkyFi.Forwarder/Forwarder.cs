using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using SharpAstro.Serial;

namespace SkyFi.Forwarder;

/// <summary>
/// Hands each command that arrives on the network to the mount, one at a time, and its reply to whoever sent it.
/// </summary>
/// <remarks>
/// Two loops with a queue between them, so that neither waits for the other's trouble: datagrams are taken off the network
/// while the mount is silent or its cable is out, and commands that waited too long are dropped rather than sent. UDP
/// promises no delivery, so every client repeats a command that gets no reply. That is why nothing is repeated here, and
/// why a client's last command, sent again while still under way, is not a second command.
/// </remarks>
internal sealed class Forwarder
{
    /// <summary>
    /// How long a command may wait for its turn. Its client has given up by then, and a mount must not start to move
    /// because a cable was plugged back in.
    /// </summary>
    internal static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(2);

    internal static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(1);

    private const int MaxQueued = 64;
    private const int MaxReceiveFailures = 10;
    private const int SilencesBeforeWarning = 3;

    /// <summary>
    /// A port can die without a word: an adapter that was unplugged and is back has a new one, and on some systems writing to
    /// the old one goes on without an error. So a mount that stays silent has its port opened again.
    /// </summary>
    internal const int SilencesBeforeReopening = 10;

    private const int MaxRememberedClients = 64;

    private readonly IDatagramSocket _socket;
    private readonly MountConnector _connector;
    private readonly ForwarderOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;

    private readonly Channel<Request> _queue;
    private readonly Dictionary<IPEndPoint, Request> _lastUnderWay = [];
    private readonly HashSet<IPAddress> _clients = [];
    private int _silences;

    public Forwarder(IDatagramSocket socket, MountConnector connector, ForwarderOptions options, TimeProvider time, ILogger logger)
    {
        _socket = socket;
        _connector = connector;
        _options = options;
        _time = time;
        _logger = logger;
        _queue = Channel.CreateBounded<Request>(
            new BoundedChannelOptions(MaxQueued) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true, SingleWriter = true },
            Forget);
    }

    /// <summary>Runs until the token fires, or until the network side fails for good.</summary>
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task[] loops = [ReceiveLoopAsync(stop.Token), MountLoopAsync(stop.Token)];
        await Task.WhenAny(loops);
        await stop.CancelAsync();
        await Task.WhenAll(loops);
    }

    private async Task ReceiveLoopAsync(CancellationToken cancellationToken)
    {
        var failures = 0;
        while (true)
        {
            Datagram datagram;
            try
            {
                datagram = await _socket.ReceiveAsync(cancellationToken);
                failures = 0;
            }
            catch (SocketException ex) when (++failures < MaxReceiveFailures)
            {
                _logger.LogWarning("Could not receive: {Error}", ex.Message);
                await Task.Delay(RetryDelay, _time, cancellationToken);
                continue;
            }

            await HandleAsync(datagram, cancellationToken);
        }
    }

    private async ValueTask HandleAsync(Datagram datagram, CancellationToken cancellationToken)
    {
        if (MotorProtocol.TryGetCommand(datagram.Payload, out var command))
        {
            NoteClient(datagram.From);
            var request = new Request(datagram.From, command, _time.GetTimestamp());
            if (Remember(request))
            {
                _queue.Writer.TryWrite(request);
            }
            else
            {
                // Sent on, it would be answered twice, and the client would take the second reply for its next command's.
                Trace("==", datagram, "a repeat, the reply is still to come");
            }
        }
        else if (MotorProtocol.IsWifiModeQuery(datagram.Payload.Span))
        {
            Trace("==", datagram, "for the WiFi adapter, answered here");
            foreach (var answer in MotorProtocol.WifiModeAnswer)
            {
                await SendAsync(answer, datagram.From, cancellationToken);
            }
        }
        else
        {
            Trace("==", datagram, "not a mount command, dropped");
        }
    }

    private async Task MountLoopAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            await using (var mount = await _connector.ConnectAsync(cancellationToken))
            {
                // Opened again because of the silence, it is no news until the mount answers.
                _logger.Log(_silences == 0 ? LogLevel.Information : LogLevel.Debug,
                    "Forwarding to {Port} at {BaudRate} baud", mount.PortName, mount.BaudRate);
                try
                {
                    await ForwardAsync(mount, cancellationToken);
                }
                catch (SerialException ex)
                {
                    _logger.LogWarning("Lost the mount, opening the port again. {Error}", ex.Message);
                }
            }

            await Task.Delay(RetryDelay, _time, cancellationToken);
        }
    }

    /// <summary>Forwards until the mount has been silent for so long that its port is to be opened again.</summary>
    /// <exception cref="SerialException">The port is at fault.</exception>
    private async Task ForwardAsync(MountLink mount, CancellationToken cancellationToken)
    {
        await foreach (var request in _queue.Reader.ReadAllAsync(cancellationToken))
        {
            if (_time.GetElapsedTime(request.ReceivedAt) > MaxWait)
            {
                Forget(request);
                Trace("==", new Datagram(request.Command, request.From), "waited too long, dropped");
                continue;
            }

            Trace("<<", new Datagram(request.Command, request.From));
            byte[]? reply;
            try
            {
                reply = await mount.ExchangeAsync(request.Command, _options.ReplyTimeout, cancellationToken);
            }
            finally
            {
                // Before the reply is sent: the client may ask the same thing again the moment it has it.
                Forget(request);
            }

            if (reply is null)
            {
                NoteSilence(request);
                if (_silences % SilencesBeforeReopening == 0)
                {
                    return;
                }

                continue;
            }

            NoteReply();
            Trace(">>", new Datagram(reply, request.From));
            await SendAsync(reply, request.From, cancellationToken);
        }
    }

    private async ValueTask SendAsync(ReadOnlyMemory<byte> payload, IPEndPoint to, CancellationToken cancellationToken)
    {
        try
        {
            await _socket.SendAsync(payload, to, cancellationToken);
        }
        catch (SocketException ex)
        {
            // The client is gone or its network is. The others are not.
            _logger.LogWarning("Could not reply to {Client}: {Error}", to, ex.Message);
        }
    }

    /// <summary>
    /// Takes note of a client's last command. False when it is the one before it over again, and that one is still under
    /// way. Only the one before it: after stop, move and stop, the second stop is no repeat of the first.
    /// </summary>
    private bool Remember(Request request)
    {
        lock (_lastUnderWay)
        {
            if (_lastUnderWay.TryGetValue(request.From, out var last) && last.Command.Span.SequenceEqual(request.Command.Span))
            {
                return false;
            }

            _lastUnderWay[request.From] = request;
            return true;
        }
    }

    private void Forget(Request request)
    {
        lock (_lastUnderWay)
        {
            if (_lastUnderWay.TryGetValue(request.From, out var last) && ReferenceEquals(last, request))
            {
                _lastUnderWay.Remove(request.From);
            }
        }
    }

    private void NoteClient(IPEndPoint client)
    {
        // By address: many clients send from a new port each time they connect.
        if (_clients.Count >= MaxRememberedClients)
        {
            _clients.Clear();
        }

        if (_clients.Add(client.Address))
        {
            _logger.LogInformation("First command from {Client}", client.Address);
        }
    }

    private void NoteSilence(Request request)
    {
        _silences++;
        Trace(">>", new Datagram(request.Command, request.From), "no reply");
        if (_silences == SilencesBeforeWarning)
        {
            _logger.LogWarning("The mount does not answer ({Count} commands so far): is it powered on?", _silences);
        }
    }

    private void NoteReply()
    {
        if (_silences >= SilencesBeforeWarning)
        {
            _logger.LogInformation("The mount answers again");
        }

        _silences = 0;
    }

    private void Trace(string direction, Datagram datagram, string? note = null)
    {
        if (_logger.IsEnabled(LogLevel.Debug))
        {
            _logger.LogDebug("{Direction} {Client} {Bytes}{Note}", direction, datagram.From, MotorProtocol.Display(datagram.Payload.Span),
                note is null ? "" : $" ({note})");
        }
    }

    private sealed class Request(IPEndPoint from, ReadOnlyMemory<byte> command, long receivedAt)
    {
        public IPEndPoint From => from;

        public ReadOnlyMemory<byte> Command => command;

        public long ReceivedAt => receivedAt;
    }
}
